using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;


// Signature for handing a small job to the Summarizer and awaiting its reply. The caller says what the job
// is: name labels the session, systemPrompt is added to the Summarizer's own, userPrompt is the first message,
// tools lists what it may use besides replying, and maxTurns bounds it. It runs on the Summarizer's models.
public delegate Task<(bool ok, string text, int responseTokens)> SpawnSummarizer(string name, string? displayName, string systemPrompt, string userPrompt, List<string> tools, int maxTurns, CancellationToken ct);

// Interface that AgentOrchestrator implements and SessionHandlers depend on.
// Decouples session handlers from the concrete orchestrator so they can spawn
// child sessions and route messages without knowing the full orchestrator type.
public interface ISessionOrchestrator
{
	// Starts long-running work in a child session under parent and returns at once: parent's mailbox
	// waits on it, its terminator fills the mailbox, and parent is told to collect the report. ok false
	// with the reason when it could not start; otherwise text is the child's display name.
	(bool ok, string text) StartDelegate(Session parent, string roleName, string name, string prompt, int maxWorkTurns);

	// Sets the delegate parent's mailbox waits on working again, after a pause, a cancel or a restart,
	// handing it message first when there is one. ok false with the reason when there is none to continue.
	(bool ok, string text) ContinueDelegate(Session parent, string message);

	// Starts a task under parent and returns at once: a child of the task role with a task slot of its own, which any number
	// can have open. model names the model it runs on, "" for the role's choice. ok false with the reason when it could not
	// start; otherwise text is the task's name.
	(bool ok, string text) StartTask(Session parent, string name, string prompt, string model);

	// list_models and model_details: every model the endpoints offer, on or off, and everything known about one (ModelDirectory).
	string ListModels  (string filter);
	string ModelDetails(string model);

	// request_model: asks the user to turn a model on, and turns it on at a yes. The text is what the tool answers.
	Task<string> RequestModelAsync(Session session, string model, string reason, string estimate, CancellationToken ct);

	// set_role_models: puts models first in a role's order. The text is what the tool answers.
	string SetRoleModels(Session session, string roleName, List<string> models);

	// Runs one job on the Summarizer as a child session under parent. See the SpawnSummarizer delegate.
	Task<(bool ok, string text, int responseTokens)> RunSummarizerAsync(Session parent, string name, string? displayName, string systemPrompt, string userPrompt, List<string> tools, int maxTurns, CancellationToken ct);

	// Names a root after its conversation, beside the work, the first time it does work. A no-op for subagents, for roots
	// already named or being named, and for unattended runs.
	void NameRoot(Session root, string work);

	// Routes a message to the session identified by sessionId. Non-blocking; the message
	// is queued in the target session and processed at the next turn boundary.
	void Deliver(string sessionId, string content);

	// Registers a session so it can be tracked, routed to, and managed by the orchestrator.
	void RegisterSession(Session session);

	// Removes a session from the orchestrator's tracking. Called when a session is
	// compacted, deleted, or replaced.
	void UnregisterSession(string sessionId);

	// Starts the servicing handler for a session when none is attached; a no-op while one is
	// already driving it. Every session that exists gets a handler — this is how sessions without
	// their own configured handler (restored from disk, compaction predecessors) get serviced, and
	// Deliver uses it as a self-healing backstop after a handler failure.
	void EnsureHandler(Session session);

	// Resolves the registered parent of a child session ("parentId_N") for cost rollup and
	// child-id allocation. Null for roots and for parents no longer registered.
	Session? FindParent(Session session);

	// Moves the live completion callback (a caller awaiting the session's reply) from a compacted
	// session to its successor, which inherited the reply obligation.
	void TransferCompletion(string fromSessionId, string toSessionId);

	// Resolves and clears the completion callback waiting on this session, if any. Loaded-from-disk
	// sessions never have one — a callback is a live caller in this process, not persistable state.
	void CompleteSession(string sessionId, bool ok, string text, int responseTokens);

	// Runs host_command on the user's machine through the client; null where there is no client to run
	// it, and then the tool is not offered.
	HostCommands? HostCommands { get; }
}