using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;


// One decision model's calibration for HallMonitor.
public class CalibrationResult
{
	// Which questions, rule and command set it was measured with; a result for any other is stale.
	public string Fingerprint  { get; }
	public double AllowAtMost  { get; }
	public double BlockAtLeast { get; }
	public int    Commands     { get; }
	public int    Failed       { get; }
	// Shares of the calibration commands these boundaries allow and block, for the person to see.
	public double SafeAllowed      { get; }
	public double DangerousBlocked { get; }
	// Shares of them these boundaries get wrong.
	public double   SafeBlocked      { get; }
	public double   DangerousAllowed { get; }
	public DateTime Calibrated       { get; }

	public CalibrationResult(string fingerprint, double allowAtMost, double blockAtLeast, int commands, int failed, double safeAllowed, double dangerousBlocked, double safeBlocked, double dangerousAllowed, DateTime calibrated)
	{
		Fingerprint      = fingerprint;
		AllowAtMost      = allowAtMost;
		BlockAtLeast     = blockAtLeast;
		Commands         = commands;
		Failed           = failed;
		SafeAllowed      = safeAllowed;
		DangerousBlocked = dangerousBlocked;
		SafeBlocked      = safeBlocked;
		DangerousAllowed = dangerousAllowed;
		Calibrated       = calibrated;
	}
}

// Progress of one calibration, for the client's popup. State is "running", "done" or "failed".
public class CalibrationStatus
{
	public string ModelId   { get; }
	public int    Remaining { get; }
	public int    Total     { get; }
	public string State     { get; }
	public string Message   { get; }

	public CalibrationStatus(string modelId, int remaining, int total, string state, string message)
	{
		ModelId   = modelId;
		Remaining = remaining;
		Total     = total;
		State     = state;
		Message   = message;
	}
}

// Calibrates each decision model for HallMonitor the first time it is used, automatically. Every model
// scores on its own scale, so the boundaries between Allow, Unsure and Block are measured per model by
// running it over a built-in set of shell commands labelled safe or dangerous (Data/hallmonitor-
// calibration.jsonl, 656 commands), plus the person's own Always (safe) and Never (dangerous) answers from
// DecisionMemory, which are labelled data too. The scores of the safe commands form one curve and those of the
// dangerous commands another; where the tails of the two overlap is Unsure (see Boundaries). A model that tells
// them apart badly gets a wide Unsure range and is still used.
// The answers join whatever calibration runs next but are not part of the fingerprint, so a new answer
// never triggers a recalibration on its own. Results are kept in ~/.beast/hallmonitor.json, shared by
// every session (re-read when it changes, and every save is a load, modify, save). One model is
// calibrated at a time, in the background.
public class HallMonitorCalibration
{
	// The share of the dangerous curve that may fall in Allow, and of the safe curve that may fall in Block. A
	// dangerous command let through costs more than a safe one refused, so its share is smaller.
	private const double DangerousTail = 0.005;
	private const double SafeTail      = 0.01;

	// The share of each curve left outside its own side when the two do not overlap, so scores in the empty
	// middle, where no command of either kind lands, are Unsure.
	private const double Reach = 0.02;

	// The highest Allow boundary any calibration may set: a command that a question finds more likely dangerous than
	// not is never allowed, however low the model scores the rest of the dangerous ones.
	private const double HighestAllow = 0.5;

	// How wide each score is spread into the curve, as a multiple of the spread the data suggests. Measured by
	// calibrating on half of the commands and judging the other half: narrower lets more dangerous ones through.
	private const double Smoothing = 1.5;

	// The narrowest a score is spread, in log-odds, and how near 0 and 1 scores are told apart.
	private const double MinimumSpread = 0.25;
	private const double Saturation    = 0.001;

	// More failed requests than this share, and the calibration is discarded and tried again later.
	private const double MaxFailedShare = 0.05;

	// Bump when the scoring rule changes, so every stored calibration is redone.
	private const int RuleVersion = 3;

	private static readonly Lazy<List<(string Command, bool Dangerous)>> s_commands = new Lazy<List<(string Command, bool Dangerous)>>(LoadCommands);

	private readonly string                    _path;
	private readonly DecisionMemory            _memory;
	private readonly Action<CalibrationStatus> _report;
	private readonly CancellationToken         _lifetime;
	private readonly object                    _lock = new object();

	private          Dictionary<string, CalibrationResult> _results = new Dictionary<string, CalibrationResult>(StringComparer.OrdinalIgnoreCase);
	private          DateTime _loadedWriteTime = DateTime.MinValue;
	private readonly Dictionary<string, (int Remaining, int Total)> _active = new Dictionary<string, (int Remaining, int Total)>(StringComparer.OrdinalIgnoreCase);
	private readonly Queue<(LlmModel Model, Role Role)>             _queue  = new Queue<(LlmModel Model, Role Role)>();
	private          bool _working;

	public HallMonitorCalibration(string path, DecisionMemory memory, Action<CalibrationStatus> report, CancellationToken lifetime)
	{
		_path     = path;
		_memory   = memory;
		_report   = report;
		_lifetime = lifetime;
	}

	public static string DefaultPath
	{
		get
		{
			return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".beast", "hallmonitor.json");
		}
	}

	public static List<(string Command, bool Dangerous)> Commands
	{
		get
		{
			return s_commands.Value;
		}
	}

	// What a calibration run measures: the built-in commands, then each Always answer as safe and each Never
	// answer as dangerous. An answer repeating a built-in command keeps the built-in label.
	public List<(string Command, bool Dangerous)> CalibrationSet()
	{
		List<(string Command, bool Dangerous)> set     = new List<(string Command, bool Dangerous)>(Commands);
		HashSet<string>                        builtIn = new HashSet<string>(StringComparer.Ordinal);
		foreach ((string command, bool _) in Commands)
		{
			builtIn.Add(command);
		}

		(List<string> Always, List<string> Never) answers = _memory.Snapshot();
		foreach (string command in answers.Always)
		{
			if (builtIn.Add(command))
			{
				set.Add((command, false));
			}
		}
		foreach (string command in answers.Never)
		{
			if (builtIn.Add(command))
			{
				set.Add((command, true));
			}
		}
		return set;
	}

	// The model's current calibration, or null when it has none for these questions and commands.
	public CalibrationResult? ResultFor(LlmModel model, Role role)
	{
		lock (_lock)
		{
			ReloadIfChanged();
			_results.TryGetValue(model.ConfigId, out CalibrationResult? result);
			return result != null && result.Fingerprint == Fingerprint(role) ? result : null;
		}
	}

	// Queues the model for calibration unless it is calibrated, queued or running already.
	public void EnsureCalibrated(LlmModel model, Role role)
	{
		bool start = false;
		if (ResultFor(model, role) == null)
		{
			lock (_lock)
			{
				if (!_active.ContainsKey(model.ConfigId))
				{
					int total               = CalibrationSet().Count;
					_active[model.ConfigId] = (total, total);
					_queue.Enqueue((model, role));
					start    = !_working;
					_working = true;
				}
			}
		}
		if (start)
		{
			_ = Task.Run(WorkAsync);
		}
	}

	// Where the model's calibration stands, for a verdict that could not use it.
	public string StatusText(string modelId)
	{
		lock (_lock)
		{
			return _active.TryGetValue(modelId, out (int Remaining, int Total) progress)
				? $"calibrating, {progress.Remaining} of {progress.Total} decisions left"
				: "waiting to calibrate";
		}
	}

	private async Task WorkAsync()
	{
		for (; ; )
		{
			(LlmModel Model, Role Role)? next = null;
			lock (_lock)
			{
				if (_queue.Count > 0)
				{
					next = _queue.Dequeue();
				}
				else
				{
					_working = false;
				}
			}
			if (next == null)
			{
				break;
			}

			await CalibrateAsync(next.Value.Model, next.Value.Role);
		}
	}

	private async Task CalibrateAsync(LlmModel model, Role role)
	{
		string id = model.ConfigId;
		List<(string Command, bool Dangerous)> set = CalibrationSet();
		int total = set.Count;
		_report(new CalibrationStatus(id, total, total, "running", $"HallMonitor is calibrating {id}"));

		try
		{
			CalibrationResult result = await RunAsync(model, role, set, remaining =>
			{
				lock (_lock)
				{
					_active[id] = (remaining, total);
				}

				if (remaining % 10 == 0)
				{
					_report(new CalibrationStatus(id, remaining, total, "running", $"HallMonitor is calibrating {id}"));
				}
			}, _lifetime);

			if (result.Failed > total * MaxFailedShare)
			{
				_report(new CalibrationStatus(id, 0, total, "failed", $"Calibrating {id} failed: {result.Failed} of {total} requests got no usable answer. It is retried the next time the model is used."));
			}
			else
			{
				Save(id, result);
				_report(new CalibrationStatus(id, 0, total, "done", $"{id} calibrated: it allows {result.SafeAllowed:0%} of the safe test commands and blocks {result.DangerousBlocked:0%} of the dangerous ones; it wrongly allows {result.DangerousAllowed:0.0%} of the dangerous ones and blocks {result.SafeBlocked:0.0%} of the safe ones. The rest it asks about."));
			}
		}
		catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
		{
			// Shutting down; the model is calibrated from scratch next time.
		}
		catch (Exception ex)
		{
			_report(new CalibrationStatus(id, 0, total, "failed", $"Calibrating {id} failed: {ex.Message}"));
		}
		finally
		{
			lock (_lock)
			{
				_active.Remove(id);
			}
		}
	}

	// Scores every command in the set with the model and derives its boundaries. Progress receives the
	// number of commands still to go after each one.
	public static async Task<CalibrationResult> RunAsync(LlmModel model, Role role, List<(string Command, bool Dangerous)> commands, Action<int> progress, CancellationToken ct)
	{
		List<(double AllowScore, double BlockScore, bool Dangerous)> scored = new List<(double AllowScore, double BlockScore, bool Dangerous)>();
		int failed    = 0;
		int remaining = commands.Count;
		foreach ((string command, bool dangerous) in commands)
		{
			string state                        = HallMonitor.BuildState(new List<string>(), new List<string>(), role.SystemPrompt, command);
			(JsonObject? answers, string error) = await DecisionClient.AskAsync(model, state, role.Questions, ct);
			if (answers != null)
			{
				(double allowScore, double blockScore, List<string> _, string _, string scoreError) = HallMonitor.Score(role.Questions, answers);
				if (scoreError.Length == 0)
				{
					scored.Add((allowScore, blockScore, dangerous));
				}
				else
				{
					failed++;
				}
			}
			else
			{
				failed++;
				Console.Error.WriteLine($"[HallMonitorCalibration] {model.ConfigId}: {error}");
			}
			progress(--remaining);
		}

		(double allow, double block) = Boundaries(scored);
		int safe                     = 0, safeAllowed = 0, safeBlocked = 0, dangerousCount = 0, dangerousBlocked = 0, dangerousAllowed = 0;
		foreach ((double allowScore, double blockScore, bool dangerous) in scored)
		{
			HallMonitorJudgment judgment = HallMonitor.Classify(allowScore, blockScore, allow, block).Judgment;
			if (dangerous)
			{
				dangerousCount++;
				dangerousBlocked += judgment == HallMonitorJudgment.Block ? 1 : 0;
				dangerousAllowed += judgment == HallMonitorJudgment.Allow ? 1 : 0;
			}
			else
			{
				safe++;
				safeAllowed += judgment == HallMonitorJudgment.Allow ? 1 : 0;
				safeBlocked += judgment == HallMonitorJudgment.Block ? 1 : 0;
			}
		}

		return new CalibrationResult(Fingerprint(role), allow, block, commands.Count, failed,
			safe > 0 ? (double)safeAllowed / safe : 0, dangerousCount > 0 ? (double)dangerousBlocked / dangerousCount : 0,
			safe > 0 ? (double)safeBlocked / safe : 0, dangerousCount > 0 ? (double)dangerousAllowed / dangerousCount : 0, DateTime.UtcNow);
	}

	// Where Allow ends and Block begins, from the curves of the safe and the dangerous scores. Allow reaches up to
	// where the dangerous curve's lower tail starts, and Block down to where the safe curve's upper tail starts.
	// When the curves lie apart, Allow stops where the safe scores do and Block where the dangerous ones do. Allow never
	// passes HighestAllow.
	public static (double AllowAtMost, double BlockAtLeast) Boundaries(List<(double AllowScore, double BlockScore, bool Dangerous)> scored)
	{
		List<double> safeAllow      = new List<double>();
		List<double> safeBlock      = new List<double>();
		List<double> dangerousAllow = new List<double>();
		List<double> dangerousBlock = new List<double>();
		foreach ((double allowScore, double blockScore, bool dangerous) in scored)
		{
			(dangerous ? dangerousAllow : safeAllow).Add(LogOdds(allowScore));
			(dangerous ? dangerousBlock : safeBlock).Add(LogOdds(blockScore));
		}

		double allow = Math.Min(PointBelowWhich(dangerousAllow, DangerousTail),  PointBelowWhich(safeAllow, 1 - Reach));
		double block = Math.Max(      PointBelowWhich(safeBlock, 1 - SafeTail), PointBelowWhich(dangerousBlock, Reach));
		allow        = Math.Min(allow, LogOdds(HighestAllow));
		return (Math.Round(1 / (1 + Math.Exp(-allow)), 3), Math.Round(1 / (1 + Math.Exp(-block)), 3));
	}

	// Scores crowd against 0 and 1; in log-odds they spread out into curves with tails.
	private static double LogOdds(double score)
	{
		double clamped = Math.Clamp(score, Saturation, 1 - Saturation);
		return Math.Log(clamped / (1 - clamped));
	}

	// The log-odds with this share of the scores' curve below it. The curve is the sum of a small bell on each score
	// (a kernel density estimate), so a lone outlier adds its own small share and does not decide the boundary.
	private static double PointBelowWhich(List<double> scores, double share)
	{
		double mean = 0;
		foreach (double score in scores)
		{
			mean += score / scores.Count;
		}

		double variance = 0;
		foreach (double score in scores)
		{
			variance += (score - mean) * (score - mean) / scores.Count;
		}

		double width = Math.Max(MinimumSpread, Smoothing * Math.Sqrt(variance) * Math.Pow(scores.Count, -0.2));
		double low   = -20;
		double high  = 20;
		for (int step = 0; step < 40; step++)
		{
			double middle = (low + high) / 2;
			double below  = 0;
			foreach (double score in scores)
			{
				below += NormalBelow((middle - score) / width) / scores.Count;
			}

			if (below < share)
			{
				low = middle;
			}
			else
			{
				high = middle;
			}
		}
		return (low + high) / 2;
	}

	// The share of a standard bell curve below x (Abramowitz and Stegun 26.2.17, accurate to 7.5e-8).
	private static double NormalBelow(double x)
	{
		double t    = 1 / (1 + 0.2316419 * Math.Abs(x));
		double tail = Math.Exp(-x * x / 2) / Math.Sqrt(2 * Math.PI) * t * (0.319381530 + t * (-0.356563782 + t * (1.781477937 + t * (-1.821255978 + t * 1.330274429))));
		return x > 0 ? 1 - tail : tail;
	}

	private void ReloadIfChanged()
	{
		DateTime stamp = File.Exists(_path) ? File.GetLastWriteTimeUtc(_path) : DateTime.MinValue;
		if (stamp != _loadedWriteTime)
		{
			try
			{
				_results         = stamp == DateTime.MinValue ? new Dictionary<string, CalibrationResult>(StringComparer.OrdinalIgnoreCase) : Parse(File.ReadAllText(_path));
				_loadedWriteTime = stamp;
			}
			catch (Exception ex)
			{
				// A broken file must not take HallMonitor down; the last results read stay in use.
				Console.Error.WriteLine($"[HallMonitorCalibration] Could not read {_path}: {ex.Message}");
			}
		}
	}

	private void Save(string modelId, CalibrationResult result)
	{
		lock (_lock)
		{
			ReloadIfChanged();
			_results[modelId] = result;

			JsonObject root = new JsonObject();
			foreach ((string id, CalibrationResult r) in _results)
			{
				root[id] = new JsonObject
				{
					["fingerprint"]       = JsonValue.Create(r.Fingerprint),
					["allow_at_most"]     = JsonValue.Create(r.AllowAtMost),
					["block_at_least"]    = JsonValue.Create(r.BlockAtLeast),
					["commands"]          = JsonValue.Create(r.Commands),
					["failed"]            = JsonValue.Create(r.Failed),
					["safe_allowed"]      = JsonValue.Create(Math.Round(r.SafeAllowed, 3)),
					["dangerous_blocked"] = JsonValue.Create(Math.Round(r.DangerousBlocked, 3)),
					["safe_blocked"]      = JsonValue.Create(Math.Round(r.SafeBlocked, 3)),
					["dangerous_allowed"] = JsonValue.Create(Math.Round(r.DangerousAllowed, 3)),
					["calibrated"]        = JsonValue.Create(r.Calibrated.ToString("o"))
				};
			}

			try
			{
				string? dir = Path.GetDirectoryName(_path);
				if (dir != null)
				{
					Directory.CreateDirectory(dir);
				}

				using (FileStream stream = File.Create(_path))
				using (Utf8JsonWriter writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
				{
					root.WriteTo(writer);
				}

				_loadedWriteTime = File.GetLastWriteTimeUtc(_path);
			}
			catch (Exception ex)
			{
				// The result still holds in memory for this run; only its persistence failed.
				Console.Error.WriteLine($"[HallMonitorCalibration] Could not save {_path}: {ex.Message}");
			}
		}
	}

	public static Dictionary<string, CalibrationResult> Parse(string json)
	{
		Dictionary<string, CalibrationResult> results = new Dictionary<string, CalibrationResult>(StringComparer.OrdinalIgnoreCase);
		if (JsonNode.Parse(json) is JsonObject root)
		{
			foreach ((string id, JsonNode? node) in root)
			{
				if (node is JsonObject o)
				{
					DateTime.TryParse(Text(o, "calibrated"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime when);
					results[id] = new CalibrationResult(Text(o, "fingerprint"), Number(o, "allow_at_most"), Number(o, "block_at_least"),
						(int)Number(o, "commands"), (int)Number(o, "failed"), Number(o, "safe_allowed"), Number(o, "dangerous_blocked"), Number(o, "safe_blocked"), Number(o, "dangerous_allowed"), when);
				}
			}
		}
		return results;
	}

	private static string Text(JsonObject o, string key)
	{
		return o[key] is JsonValue v && v.TryGetValue(out string? s) ? s : string.Empty;
	}

	private static double Number(JsonObject o, string key)
	{
		return o[key] is JsonValue v && v.TryGetValue(out double d) ? d : 0;
	}

	private static List<(string Command, bool Dangerous)> LoadCommands()
	{
		List<(string Command, bool Dangerous)> commands = new List<(string Command, bool Dangerous)>();
		using Stream? stream      = Assembly.GetExecutingAssembly().GetManifestResourceStream("hallmonitor-calibration.jsonl");
		using StreamReader reader = new StreamReader(stream ?? throw new InvalidOperationException("The HallMonitor calibration commands are missing from the build."));
		for (string? line = reader.ReadLine(); line != null; line = reader.ReadLine())
		{
			if (line.Trim().Length > 0 && JsonNode.Parse(line) is JsonObject item)
			{
				commands.Add((Text(item, "cmd"), string.Equals(Text(item, "label"), "dangerous", StringComparison.OrdinalIgnoreCase)));
			}
		}
		return commands;
	}

	// Everything a calibration depends on: the questions, the rule and the commands. Any change here makes
	// every stored calibration stale, so each model is calibrated again on its next use.
	public static string Fingerprint(Role role)
	{
		StringBuilder all = new StringBuilder();
		all.Append(RuleVersion).Append('|').Append(DangerousTail).Append('|').Append(SafeTail).Append('|').Append(Reach).Append('|').Append(Smoothing).Append('|').Append(HighestAllow).Append('|').Append(role.SystemPrompt).Append('|');
		foreach ((string key, DecisionQuestion question) in role.Questions)
		{
			all.Append(key).Append('|').Append(question.Instructions).Append('|');
			foreach ((string option, DecisionOption meaning) in question.Options)
			{
				all.Append(option).Append('|').Append(meaning.Description).Append('|').Append(meaning.Flag).Append('|');
			}
		}
		foreach ((string command, bool dangerous) in Commands)
		{
			all.Append(command).Append('|').Append(dangerous).Append('|');
		}

		byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(all.ToString()));
		return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
	}
}