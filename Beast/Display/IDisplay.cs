using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;


// Abstraction for all output rendering. Attach subscribes to the model; RunAsync blocks until the session ends.
// SetSendAsync wires up the user input path (no-op for non-interactive displays).
public interface IDisplay
{
	void Attach      (ConversationModel model);
	void SetStatus   (string text);
	void SetStatsInfo(string model, string role, int promptTokens, int completionTokens, decimal totalCost, int maxContext, int contextTokens, int cachedTokens);
	// Working time banked by the viewed session across its finished turns; the turn in flight is
	// added by the display itself so the shown duration ticks live.
	void SetActiveTime (long activeMs);
	void SetCompletions(IReadOnlyList<string> completions);
	void OnStreamStart (int streamIndex, FrameType type);
	void OnStreamChunk (string chunk);
	void OnStreamEnd   ();
	// startTick is the tick when the busy session's current turn began (ignored when busy is false),
	// so the separator shows the session's own working duration rather than time-since-view-switch.
	void SetAgentBusy(bool busy, long startTick);
	// How many processes the viewed session has running, shown beside the busy animation when above zero.
	void SetProcessCount(int processes);
	void SetSendAsync   (Func<string, Task> sendAsync);
	void SetRequestExit (Action requestExit);
	// Puts a question to the user with a row of answers and calls onChoice with the index they pick
	// (escapeIndex on Esc). A display that cannot ask answers defaultIndex at once.
	void AskChoice    (string title, List<string> lines, List<string> labels, int defaultIndex, int escapeIndex, Action<int> onChoice);
	void SetFrameDrain(Action drain);
	// Sets the session counts shown in the status bar (active = busy, total = all known).
	void SetSessionCounts(int active, int total);
	// Updates the session list shown in the F10 overlay. activeId is the currently displayed session.
	void SetSessionList(IReadOnlyList<SessionDisplayInfo> sessions, string activeId);
	// Wires up the callback invoked when the user selects a session in the overlay.
	void SetSessionSwitchCallback(Action<string> switchTo);
	// Wires up the callback invoked when the user deletes a subagent session in the overlay.
	void SetSessionDeleteCallback(Action<string> deleteSession);
	// Clears the given session's pending-input ghost shown above the input separator. Called when that
	// session echoes a user message back, meaning its queued steering text was consumed.
	void ClearPendingGhost(string sessionId);
	// Replaces the given session's pending-input ghost with the provided lines. Called whenever the
	// agent sends a PendingQueue snapshot so the ghost reflects exactly what is still queued.
	void SetPendingGhost(string sessionId, string[] lines);

	// The agent's reply to /unqueue: the queued text it took back, to put in the input line for editing ("" = already consumed).
	void OnUnqueued(string text);

	// Feeds a /config flow payload (endpoint list, catalog, apply ack) to the picker overlay.
	void OnConfigFrame(string json);

	// The host folder holding the session's agent state; dropped files are staged in its attachments.
	void SetAgentStateDir(string stateDir);

	// Session-pinned send used by multi-part submissions (attachments + text), so a session switch
	// mid-sequence cannot split the parts across two sessions.
	void SetSendToAsync(Func<string, string, Task> sendToAsync);

	// Surfaces an agent error inside the /config overlay while it is open (no-op otherwise), so
	// a failure that means "no reply is coming" is visible in the modal, not hidden behind it.
	void OnConfigError(string text);
	// True when auto-tracking of incoming messages should be suppressed: the session overlay
	// is open or the user has scrolled away from the bottom of the conversation.
	bool IsAutoTrackSuppressed();

	// The name (worktree, session or agent) the console title shows for this Beast.
	void SetTitleName(string name);

	// The conversation the command line's messages went to, and the first of its slots after what it already held;
	// called again with slot 0 when a compacted root's successor carries the conversation on.
	void FollowConversation(string sessionId, int fromSlot);

	// A whole message committed to a conversation's slot (streamed text arrives here once, complete).
	void OnCommitted(string sessionId, string sessionName, int slot, FrameType type, string content);

	// A session went idle: sounds are the notification for it, allIdle is true when no session is busy.
	void OnIdle(List<string> sounds, bool allIdle);

	// Returns the process exit code once the session ends.
	Task<int> RunAsync(CancellationToken cancellationToken);
	// Restores the terminal (leaves the alt screen, re-enables wrap, shows the cursor). Used when the
	// session ends before RunAsync ever took over the screen — e.g. the sandbox fails to launch after the
	// worktree chooser left its alt screen up. No-op for displays that do not own the alt screen.
	void RestoreTerminal();
}