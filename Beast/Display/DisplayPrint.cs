using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;


// The display of a beast -p run: draws no screen, reads no keys and plays no sounds. Stdout gets only the answer:
// the last Output of the followed conversation after the prompt, written when the run ends. Errors and alerts go
// to stderr as they arrive, and with --verbose every message does. A question takes its default answer, and a
// host command HallMonitor was unsure about is refused. The run ends once the prompt is answered and no session
// shows busy (a turn, a process or a delegate's work out). A failure of Beast itself exits with 1.
public class DisplayPrint : IDisplay
{
	// Exit codes: the model failed with no other model to take over, and the model ended its turn without a text.
	public const int ExitModelFailed = 2;
	public const int ExitNoAnswer    = 3;

	private readonly ClientLog           _log;
	private          Action?             _frameDrain;
	private          Func<string, Task>? _sendAsync;
	private          Action?             _requestExit;

	// The conversation the prompt went to (or its compaction successor), and its first slot that belongs to this
	// run: the first user message from there on is the prompt's echo.
	private string _followId   = string.Empty;
	private int    _followFrom = int.MaxValue;

	// The prompt's slot once echoed (-1 before), whether a message in a later slot has answered it, and the last
	// Output after it. Until it is answered an Idle ends earlier work (a restored session finishing what it had
	// out, or the turn the prompt arrived behind), not this run.
	private int     _promptSlot = -1;
	private bool    _answered;
	private string? _answer;

	// The alert that stopped the followed conversation: its models all failed. An Output after it means another model went on.
	private string? _modelFailure;

	public DisplayPrint(ClientLog log)
	{
		_log = log;
	}

	public void FollowConversation(string sessionId, int fromSlot)
	{
		_followId   = sessionId;
		_followFrom = fromSlot;
		_promptSlot = -1;
	}

	public void OnCommitted(string sessionId, string sessionName, int slot, FrameType type, string content)
	{
		Report(sessionName, type, content);
		if (sessionId == _followId)
		{
			if (type == FrameType.User && _promptSlot < 0 && slot >= _followFrom)
			{
				_promptSlot = slot;
			}
			else if (_promptSlot >= 0 && slot > _promptSlot)
			{
				_answered = true;
				if (type == FrameType.Output && content.Length > 0)
				{
					_answer       = content;
					_modelFailure = null;
				}
				else if (type == FrameType.Thinking || type == FrameType.ToolCall)
				{
					// The model went on after that text, so it was no answer.
					_answer = null;
				}
				else if (type == FrameType.Alert)
				{
					_modelFailure = content;
				}
			}
		}
	}

	public void OnIdle(List<string> sounds, bool allIdle)
	{
		if (allIdle && _answered)
		{
			_requestExit?.Invoke();
		}
	}

	public void SetStatus(string text)
	{
		_log.Verbose($"[status] {text}");
	}

	public void AskChoice(string title, List<string> lines, List<string> labels, int defaultIndex, int escapeIndex, Action<int> onChoice)
	{
		onChoice(defaultIndex);
	}

	// Nobody to ask about a host command: No, which the model sees as a refusal and works around.
	public void OnConfigFrame(string json)
	{
		if (json.Contains("\"host-ask\"", StringComparison.Ordinal) && _sendAsync != null)
		{
			System.Text.Json.Nodes.JsonNode? root = System.Text.Json.Nodes.JsonNode.Parse(json);
			string id = root?["id"]?.GetValue<string>() ?? string.Empty;
			if (id.Length > 0)
			{
				_log.Verbose($"[host-ask refused] {root?["command"]?.GetValue<string>()}");
				_ = _sendAsync($"/host-answer {id} no");
			}
		}
	}

	public void OnConfigError(string text)
	{
		_log.Error($"[error] {text}");
	}

	public void SetSendAsync  (Func<string, Task> sendAsync) { _sendAsync = sendAsync; }
	public void SetFrameDrain (Action drain)                 { _frameDrain = drain; }
	public void SetRequestExit(Action requestExit)           { _requestExit = requestExit; }

	public void Attach                  (ConversationModel model) { }
	public void SetTitleName            (string name)             { }
	public void SetStatsInfo            (string model, string role, int promptTokens, int completionTokens, decimal totalCost, int maxContext, int contextTokens, int cachedTokens) { }
	public void SetActiveTime           (long activeMs)                     { }
	public void SetCompletions          (IReadOnlyList<string> completions) { }
	public void OnStreamStart           (int streamIndex, FrameType type)   { }
	public void OnStreamChunk           (string chunk)                      { }
	public void OnStreamEnd             ()                                  { }
	public void SetAgentBusy            (bool busy, long startTick)         { }
	public void SetProcessCount         (int processes)                     { }
	public void SetSessionCounts        (int active, int total)             { }
	public void SetSessionList          (IReadOnlyList<SessionDisplayInfo> sessions, string activeId) { }
	public void SetSessionSwitchCallback(Action<string> switchTo)                                     { }
	public void SetSessionDeleteCallback(Action<string> deleteSession)                                { }
	public void ClearPendingGhost       (string sessionId)                       { }
	public void SetPendingGhost         (string sessionId, string[] lines)       { }
	public void OnUnqueued              (string text)                            { }
	public void SetAgentStateDir        (string stateDir)                        { }
	public void SetSendToAsync          (Func<string, string, Task> sendToAsync) { }
	public bool IsAutoTrackSuppressed   ()                                       { return false; }
	public void RestoreTerminal         ()                                       { }

	public async Task<int> RunAsync(CancellationToken cancellationToken)
	{
		try
		{
			while (!cancellationToken.IsCancellationRequested)
			{
				_frameDrain?.Invoke();
				await Task.Delay(16, cancellationToken);
			}
		}
		catch (OperationCanceledException)
		{
		}

		// What the model wrote before it failed is no answer, so stdout stays empty.
		int exitCode = ExitNoAnswer;
		if (_modelFailure != null)
		{
			_log.Error($"[beast] The model failed: {_modelFailure}");
			exitCode = ExitModelFailed;
		}
		else if (_answer != null)
		{
			Console.Out.WriteLine(_answer);
			Console.Out.Flush();
			exitCode = 0;
		}
		else
		{
			_log.Error("[beast] The run ended without an answer.");
		}

		return exitCode;
	}

	// A whole message to stderr, tagged with its conversation: errors and alerts always, the rest only with
	// --verbose. A tool call's id prefix and a tool response's exit code framing are dropped.
	private void Report(string sessionName, FrameType type, string content)
	{
		string text = content;
		if (type == FrameType.ToolCall && content.IndexOf('\x01') >= 0)
		{
			text = content.Substring(content.IndexOf('\x01') + 1);
		}
		else if (type == FrameType.ToolResponse)
		{
			string[] parts = content.Split('\x01');
			text           = parts.Length >= 4 ? $"exit {parts[1]}\n{parts[2]}{parts[3]}" : content;
		}

		if (type == FrameType.Error || type == FrameType.Alert)
		{
			_log.Error($"[{sessionName} {type}] {text}");
		}
		else if (text.Length > 0)
		{
			_log.Verbose($"[{sessionName} {type}] {text}");
		}
	}
}