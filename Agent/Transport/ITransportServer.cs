using System;
using System.Threading;
using System.Threading.Tasks;


// Framed communication between Agent and Beast.
// Every outbound method takes a sessionId (empty string for orchestrator-level frames).
// Frame routing and encoding are each transport's private concern; Send is not on this interface.
public interface ITransportServer
{
	void Output(string sessionId, string text);
	void Error (string sessionId, string text);

	// Human-actionable failure: something only the user can fix (add provider credits, correct an
	// API key, switch models). Persistently rendered as a loud banner in the chat transcript.
	void Alert      (string sessionId, string text);
	void Status     (string sessionId, string text);
	void Thinking   (string sessionId, string text);
	void System     (string sessionId, string text);
	void User       (string sessionId, string text);
	void Debug      (string sessionId, string text);
	void Stats      (string sessionId, string model, string role, int promptTokens, int completionTokens, decimal totalCost, int maxContext, int contextTokens, int cachedTokens, long workedMs);
	void Completions(string sessionId, string json);
	// subagent distinguishes sub-session completion from main-agent completion so the client
	// can react differently (e.g. play a different notification sound).
	void Idle(string sessionId, bool subagent);
	void Busy(string sessionId);
	// kind is one of SessionActivity's names; processes is how many it has running. Sent only on a change.
	void Activity(string sessionId, string kind, int processes);
	// Frame content is "callId\x01text" so Beast can pair by identity.
	void ToolCallWithId(string sessionId, string callId, string text);
	// Frame content is "callId\x01exitCode\x01stdout\x01stderr" so Beast can display results richly.
	void ToolResponseWithId(string sessionId, ToolResult result);
	// Announces the session's ID and display name so Beast can show a human-readable label.
	void SessionAnnounce(string sessionId, string json);
	// Asks the client to make this session the one on screen. Sent when the agent stands up a session
	// the user should be looking at: a compaction successor, or a fresh root after the active one was
	// deleted. The client keeps everything else it knows — the agent never tells it to forget.
	//
	// This used to be SessionReset, which cleared the client's entire session list. That made sense
	// when a session could be rewritten in place, but compaction appends a successor now and nothing
	// is ever replaced, so there is nothing to invalidate. The client owns its own list: it removes
	// sessions when the USER deletes them, which it already does locally before the agent is told.
	void SessionActivate(string sessionId);
	// Sends the current pending-input queue snapshot so the client can rebuild the ghost region exactly.
	// Content is a newline-delimited list of the queued lines (empty string = queue is empty).
	void PendingQueue(string sessionId, string[] lines);
	// Hands back the queued user text /unqueue took out of the pending queue ("" when nothing was left to take).
	void Unqueued(string sessionId, string text);
	// Reports a session's termination status (Success / Failure / Incomplete) so the F10 overlay can color it.
	void SessionStatus(string sessionId, string status);
	// Sends a /config flow payload (endpoint list, catalog, or apply acknowledgment) as JSON.
	void Config(string sessionId, string json);
	// Streaming: bracket a sequence of incremental chunks with start/end frames.
	// Use StreamTag constants for the tag argument.
	void StreamStart(string sessionId,   string tag);
	void StreamChunk(string sessionId, string chunk);
	void StreamEnd  (string sessionId,   string tag);

	// Inbound: read one frame. Returns the content string, or null on EOF.
	Task<string?> ReadAsync(CancellationToken cancellationToken);

	// Non-blocking read: returns content if a frame arrived within timeoutMs, empty string on timeout, null on EOF.
	async Task<string?> TryReadAsync(int timeoutMs, CancellationToken cancellationToken)
	{
		using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		cts.CancelAfter(timeoutMs);
		try
		{
			return await ReadAsync(cts.Token);
		}
		catch (OperationCanceledException)
		{
			if (cancellationToken.IsCancellationRequested)
			{
				return null;
			}

			return string.Empty;
		}
	}
}