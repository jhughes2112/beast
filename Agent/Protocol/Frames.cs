// The frame vocabulary between the Agent and its clients (Beast, Beastmaster). Protocol only: nothing here may depend on
// the rest of the Agent, so a client can compile this folder on its own.

// Typed message categories — used only for outbound (Agent → Beast).
public enum FrameType : byte
{
	Output          = 0,
	Error           = 1,
	Status          = 2,
	Tool            = 3,
	ToolCall        = 11, // agent is about to call a tool: content is "toolName(args)"
	ToolResponse    = 12, // tool returned a result: content is the response text
	Thinking        = 4,
	Completions     = 5,  // JSON array of completion strings in response to /complete
	System          = 6,  // system prompt message
	StreamStart     = 7,  // begins a streaming response block; content is a type tag (see StreamTag)
	StreamChunk     = 8,  // one text delta belonging to the current open stream
	StreamEnd       = 9,  // closes the current stream block; content is the same type tag as StreamStart
	Debug           = 10, // diagnostic output; suppressed unless Beast is running in verbose mode
	User            = 14, // user message; used when replaying history to the client
	Stats           = 15, // JSON stats payload: model, promptTokens, completionTokens, totalCost
	Idle            = 16, // agent is waiting for user input (not processing anything)
	Busy            = 17, // agent is actively processing
	SessionAnnounce = 18, // agent announces a session; content is JSON {id, name, role}
	SessionActivate = 19, // agent asks the client to show this session; the client keeps every session it already knows
	SessionStatus   = 20, // agent reports a session's termination status; content is a SessionStatus enum name
	PendingQueue    = 21, // agent sends the current pending-input queue snapshot; content is newline-delimited lines
	Alert           = 22, // human-actionable failure (credits exhausted, bad API key). Rendered as a loud persistent banner in the chat, never collapsed or hidden.
	Config          = 23, // /config flow payload (JSON with a "kind" discriminator: endpoints, catalog, applied)
	Host            = 24, // a host_command's live block in the client; only ever streamed (StreamTag.Host), never sent as a frame
	Unqueued        = 25, // reply to /unqueue: the queued user text taken back for editing, or "" when it was already consumed
	Activity        = 26  // what a session is doing, for the client's indicators: "<kind> <processes>", kind one of SessionActivity's names
}

// What a session is doing right now, reported via Activity frames with how many processes it has running.
// Receiving: a model request is in flight. Working: none is, but a shell command, a background job or
// something one left behind is running. Waiting: busy otherwise (on a subagent, a retry backoff, an
// approval). Idle: nothing at all.
public static class SessionActivity
{
	public const string Receiving = "receiving";
	public const string Working   = "working";
	public const string Waiting   = "waiting";
	public const string Idle      = "idle";
}

// Session termination status reported via SessionStatus frames.
public enum SessionStatus
{
	Ongoing,    // Free-floating conversation: no caller is owed anything.
	Success,    // Session finished with a successful result (ok=true).
	Failure,    // Session finished with a failure (ok=false).
	Incomplete, // Session ended without delivering its reply (no tool call, or unloaded mid-work).
	Working     // Session still owes its caller a reply — work is pending or in progress.
}

// Single-character tags that identify the type of a streaming block.
// Sent in StreamStart and StreamEnd frames so the client knows how to render the block.
public static class StreamTag
{
	public const string Assistant = "A";
	public const string Tool      = "T";
	public const string Thinking  = "K";
	public const string System    = "S";
	// A host_command running on the user's own machine: the command, then each line of its output.
	public const string Host = "H";
}