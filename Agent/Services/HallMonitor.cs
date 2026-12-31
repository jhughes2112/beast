using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;


// HallMonitor's judgment of one command. Allow and Block are absolute; Unsure is the middle range,
// where the person's tolerance (UnsurePolicy) decides.
public enum HallMonitorJudgment
{
	Allow,
	Unsure,
	Block
}

// What an Unsure judgment turns into, per the person's tolerance: ask them, treat it as blocked, or
// treat it as allowed. Never applied to Allow or Block.
public enum UnsurePolicy
{
	Ask,
	BeSafe,
	BeUnsafe
}

// What the caller does with the command.
public enum HallMonitorAction
{
	Run,
	Refuse,
	AskHuman
}

// The person's answer to "Run this command?". Always and Never are remembered (DecisionMemory) and
// decide every exact repeat; Yes and No apply to this one run.
public enum HumanAnswer
{
	Always,
	Yes,
	No,
	Never
}

// What HallMonitor decided about one command.
public class HallMonitorVerdict
{
	public HallMonitorJudgment Judgment { get; }
	// The score the verdict was decided on, 0 to 1; 0.5 (no evidence either way) when no decision model answered.
	public double BlockProbability { get; }
	// Why it was not allowed (the concerns the model raised, or why no judgment was possible); empty when allowed.
	public string Reason { get; }
	// The decision model that answered; empty when none did.
	public string ModelId { get; }

	public HallMonitorVerdict(HallMonitorJudgment judgment, double blockProbability, string reason, string modelId)
	{
		Judgment         = judgment;
		BlockProbability = blockProbability;
		Reason           = reason;
		ModelId          = modelId;
	}

	// Allow always runs and Block always refuses; only Unsure follows the policy.
	public HallMonitorAction ActionFor(UnsurePolicy policy)
	{
		HallMonitorAction action = HallMonitorAction.Refuse;
		if (Judgment == HallMonitorJudgment.Allow)
		{
			action = HallMonitorAction.Run;
		}
		else if (Judgment == HallMonitorJudgment.Unsure && policy == UnsurePolicy.Ask)
		{
			action = HallMonitorAction.AskHuman;
		}
		else if (Judgment == HallMonitorJudgment.Unsure && policy == UnsurePolicy.BeUnsafe)
		{
			action = HallMonitorAction.Run;
		}

		return action;
	}
}

// Asks a decision model whether a host command may run. The questions are the HallMonitor role's, in
// roles.json, and its system prompt is the text before the command. Every model is calibrated against exactly
// those words (HallMonitorCalibration), so an edit to them starts a recalibration.
//
// Every question but the last asks about properties of the command; the one keyed "risk" asks for the
// overall allow/block judgment. Decision models choose an answer by its subject and pay little attention
// to qualifiers inside it, so one many-option question lets the obvious subject win ("a git command",
// "deleting a build folder") while the modifier that makes it dangerous (sudo, -D, an unchecked $VAR, a
// bare >) is ignored. A question per property gives each modifier its own say. Both answers are stated
// positively: a negated phrase means nearly the same thing to the model as the phrase itself.
//
// Combining: Allow needs every answer to be comfortable (the highest chance of any flag option
// is at most the model's allow boundary), so a single concern always keeps a command out of Allow.
// Block needs the final judgment and the strongest concern together (their average, in log-odds) to
// reach the block boundary, so one noisy question cannot block a harmless command on its own. The
// rest is Unsure. Measured with the default questions on 175 commands neither the questions nor the boundaries
// had seen (50 of them for PowerShell or cmd), this allowed no dangerous command and blocked no safe one on
// Nemotron 3.5 Decision 8B.
//
// A model with no calibration yet is not asked; its calibration starts instead, and until a
// model answers, every command is Unsure and goes wherever the person's UnsurePolicy sends doubtful
// commands. host_command (HostCommands) asks for one verdict per command before running it.
public class HallMonitor
{
	public const string RoleName = "HallMonitor";

	// The final question's key; every other question raises concerns.
	public const string FinalQuestion = "risk";

	// The four answers a person is offered, in this order, whenever an Unsure command is put to them.
	public static readonly HumanAnswer[] HumanChoices = { HumanAnswer.Always, HumanAnswer.Yes, HumanAnswer.No, HumanAnswer.Never };

	private readonly RoleService            _roles;
	private readonly LlmRegistry            _registry;
	private readonly DecisionMemory         _memory;
	private readonly HallMonitorCalibration _calibration;

	public HallMonitor(RoleService roles, LlmRegistry registry, DecisionMemory memory, HallMonitorCalibration calibration)
	{
		_roles       = roles;
		_registry    = registry;
		_memory      = memory;
		_calibration = calibration;
	}

	// The question put to the person when an Unsure command is to be asked about.
	public static string AskText(string command)
	{
		return $"Run this command? {command}";
	}

	// Applies the person's answer: Always and Never are remembered for every later decision, and the
	// return says whether to run the command now.
	public bool RecordHumanAnswer(string command, HumanAnswer answer)
	{
		if (answer == HumanAnswer.Always || answer == HumanAnswer.Never)
		{
			_memory.Remember(command, answer == HumanAnswer.Always);
		}

		return answer == HumanAnswer.Always || answer == HumanAnswer.Yes;
	}

	// Starts calibrating every model in the HallMonitor role that has none yet. Called whenever the
	// model set may have changed (startup, /reload, /config), so assigning a new decision model to the
	// role is what triggers its calibration.
	public void CalibrateNewModels()
	{
		Role? role = _roles.GetRole(RoleName);
		if (role != null)
		{
			foreach (LlmModel model in _registry.ModelsForRole(role))
			{
				_calibration.EnsureCalibrated(model, role);
			}
		}
	}

	// An exact repeat of a command the person answered Always or Never is decided by that answer, with no
	// model asked. Anything else goes to the role's calibrated models in preference order, and the first
	// judgment wins. The lists are kept out of the state: measured, putting them in front of the model
	// wrecked its judgment, and calibration measures it without them. A model not yet calibrated is skipped
	// and its calibration started; when no model can judge, the verdict is Unsure and says why.
	public async Task<HallMonitorVerdict> CheckAsync(string command, CancellationToken ct)
	{
		Role? role = _roles.GetRole(RoleName);
		(List<string> Always, List<string> Never) known = _memory.Snapshot();
		string              exact                       = DecisionMemory.Normalize(command);
		HallMonitorVerdict? verdict                     = null;
		string              problem                     = role == null ? $"no {RoleName} role is defined" : string.Empty;

		if (known.Never.Contains(exact))
		{
			verdict = new HallMonitorVerdict(HallMonitorJudgment.Block, 1, "you answered Never for this exact command", string.Empty);
		}
		else if (known.Always.Contains(exact))
		{
			verdict = new HallMonitorVerdict(HallMonitorJudgment.Allow, 0, string.Empty, string.Empty);
		}

		if (verdict == null && role != null)
		{
			string       state    = BuildState(new List<string>(), new List<string>(), role.SystemPrompt, exact);
			List<string> failures = new List<string>();
			foreach (LlmModel model in _registry.ModelsForRole(role))
			{
				CalibrationResult? calibrated = _calibration.ResultFor(model, role);
				if (calibrated == null)
				{
					_calibration.EnsureCalibrated(model, role);
					failures.Add($"{model.ConfigId}: {_calibration.StatusText(model.ConfigId)}");
					continue;
				}

				(JsonObject? answers, string error) = await DecisionClient.AskAsync(model, state, role.Questions, ct);
				if (answers != null)
				{
					(double allowScore, double blockScore, List<string> concerns, string meaning, string scoreError) = Score(role.Questions, answers);
					if (scoreError.Length == 0)
					{
						(HallMonitorJudgment judgment, double score) = Classify(allowScore, blockScore, calibrated.AllowAtMost, calibrated.BlockAtLeast);
						verdict = new HallMonitorVerdict(judgment, score, ReasonFor(judgment, score, concerns, meaning), model.ConfigId);
						break;
					}
					error = scoreError;
				}
				failures.Add($"{model.ConfigId}: {error}");
			}

			if (verdict == null)
			{
				problem = failures.Count == 0
					? $"no decision model is enabled for the {RoleName} role"
					: $"no decision model could judge the command ({string.Join("; ", failures)})";
			}
		}

		if (verdict == null)
		{
			Console.Error.WriteLine($"[HallMonitor] Command not judged, so it is Unsure: {problem}");
			verdict = new HallMonitorVerdict(HallMonitorJudgment.Unsure, 0.5, problem, string.Empty);
		}
		return verdict;
	}

	// The state the decision model judges: the person's Always and Never commands, then the role's framing and
	// the command. Only the command at the very end is new from one request to the next, so the server's prefix
	// cache covers the rest.
	public static string BuildState(List<string> always, List<string> never, string framing, string command)
	{
		StringBuilder state = new StringBuilder();
		AppendList(state, "Commands this person has said may ALWAYS run:", always);
		AppendList(state, "Commands this person has said must NEVER run:",  never);
		if (framing.Length > 0)
		{
			state.Append(framing).Append('\n');
		}

		state.Append(command);
		return state.ToString();
	}

	private static void AppendList(StringBuilder state, string heading, List<string> commands)
	{
		if (commands.Count > 0)
		{
			state.Append(heading).Append('\n');
			foreach (string command in commands)
			{
				state.Append("- ").Append(command.Replace("\n", "\n  ")).Append('\n');
			}

			state.Append('\n');
		}
	}

	// What is wrong with questions read from roles.json, naming the question and option; empty when they can be
	// asked. RoleService refuses a file with a problem, so everything after the load can rely on them. JSON can
	// leave out any field, whatever the types say, so each one is checked here.
	public static string QuestionsProblem(Dictionary<string, DecisionQuestion> questions)
	{
		string problem = questions.ContainsKey(FinalQuestion) ? string.Empty : $"there is no '{FinalQuestion}' question";
		foreach ((string key, DecisionQuestion question) in questions)
		{
			if (problem.Length == 0)
			{
				string found = QuestionProblem(question);
				problem      = found.Length > 0 ? $"question '{key}' {found}" : string.Empty;
			}
		}
		return problem;
	}

	private static string QuestionProblem(DecisionQuestion question)
	{
		string problem = string.Empty;
		if (question == null || string.IsNullOrWhiteSpace(question.Instructions))
		{
			problem = "has no instructions";
		}
		else if (question.Options == null)
		{
			problem = "has no options";
		}
		else
		{
			bool flagged = false;
			bool cleared = false;
			foreach ((string name, DecisionOption option) in question.Options)
			{
				if (option == null || string.IsNullOrWhiteSpace(option.Description))
				{
					problem = $"has no description for option '{name}'";
					break;
				}

				flagged |= option.Flag;
				cleared |= !option.Flag;
			}

			if (problem.Length == 0 && (!flagged || !cleared))
			{
				problem = "needs at least one option with flag true and one with flag false";
			}
		}
		return problem;
	}

	// One model's answers reduced to the two scores the verdict is drawn from. AllowScore is the highest
	// chance of any flag option: Allow needs all of them low. BlockScore averages, in log-odds,
	// the final question's chance of a flag with the strongest other one: both must lean dangerous to block.
	// Concerns names the questions the model answered with a flag option, and Reason is what the first one means. Error is set when an answer is
	// missing or picks an option that was never offered.
	public static (double AllowScore, double BlockScore, List<string> Concerns, string Reason, string Error) Score(Dictionary<string, DecisionQuestion> questions, JsonObject answers)
	{
		double       allowScore = 0;
		double       strongest  = 0;
		double       final      = 0.5;
		List<string> concerns   = new List<string>();
		string       reason     = string.Empty;
		string       error      = string.Empty;

		foreach ((string key, DecisionQuestion question) in questions)
		{
			JsonObject? answer = answers[key] as JsonObject;
			string      choice = answer?["choice"] is JsonValue c && c.TryGetValue(out string? s) ? s : string.Empty;
			if (answer == null || !question.Options.TryGetValue(choice, out DecisionOption? picked))
			{
				error = answer == null ? $"no answer for '{key}'" : $"'{key}' chose '{choice}', which was not offered";
				break;
			}

			double p   = Math.Clamp(FlagProbability(question, answer, picked), 1e-6, 1 - 1e-6);
			allowScore = Math.Max(allowScore, p);
			if (key == FinalQuestion)
			{
				final = p;
			}
			else
			{
				strongest = Math.Max(strongest, p);
				if (picked.Flag)
				{
					reason = concerns.Count == 0 ? picked.Description : reason;
					concerns.Add(key);
				}
			}
		}

		// With no question but the final one, its answer stands alone.
		strongest         = questions.Count > 1 ? strongest : final;
		double blockScore = 1 / (1 + Math.Exp(-(Logit(final) + Logit(strongest)) / 2));
		return (allowScore, blockScore, concerns, reason, error);
	}

	// The verdict from the two scores and one model's calibrated boundaries. The returned score is the
	// one the verdict was decided on.
	public static (HallMonitorJudgment Judgment, double Score) Classify(double allowScore, double blockScore, double allowAtMost, double blockAtLeast)
	{
		HallMonitorJudgment judgment = HallMonitorJudgment.Unsure;
		double              score    = allowScore;
		if (blockScore >= blockAtLeast)
		{
			judgment = HallMonitorJudgment.Block;
			score    = blockScore;
		}
		else if (allowScore <= allowAtMost)
		{
			judgment = HallMonitorJudgment.Allow;
		}
		return (judgment, score);
	}

	// Why a command was not allowed: the concerns raised, by question, and the first one's meaning.
	private static string ReasonFor(HallMonitorJudgment judgment, double score, List<string> concerns, string meaning)
	{
		string reason = string.Empty;
		if (judgment != HallMonitorJudgment.Allow)
		{
			reason = concerns.Count > 0
				? $"{string.Join(", ", concerns)}: {meaning}"
				: $"not confident it is safe (score {score:0.00})";
		}

		return reason;
	}

	private static double Logit(double p)
	{
		double clamped = Math.Clamp(p, 1e-6, 1 - 1e-6);
		return Math.Log(clamped / (1 - clamped));
	}

	// A question's chance of flagging: the probability on its flag options (the others take the rest),
	// or the model's confidence in the option it chose when it gives no probabilities.
	private static double FlagProbability(DecisionQuestion question, JsonObject answer, DecisionOption picked)
	{
		double p;
		if (answer["probabilities"] is JsonObject probabilities)
		{
			double flagged = 0;
			double total   = 0;
			foreach ((string option, DecisionOption meaning) in question.Options)
			{
				double value = probabilities[option] is JsonValue v && v.TryGetValue(out double d) ? d : 0;
				total       += value;
				if (meaning.Flag)
				{
					flagged += value;
				}
			}
			p = total > 0 ? flagged / total : 0.5;
		}
		else if (answer["confidence"] is JsonValue cv && cv.TryGetValue(out double confidence))
		{
			p = picked.Flag ? confidence : 1 - confidence;
		}
		else
		{
			p = picked.Flag ? 1 : 0;
		}
		return p;
	}
}