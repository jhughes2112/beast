using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

// -- Google subscription through the Antigravity CLI ("agy acp") ----------------------------------
// A Google AI subscription is driven through the Antigravity CLI, so this protocol runs one
// long-lived `agy acp` process per conversation, speaking the Agent Client Protocol (JSON-RPC over
// stdio). Antigravity runs its own agent loop; Beast keeps control of it the way ProtocolClaudeDashP
// does: Beast's tools are the only tools that do anything, served through McpBridge, and when the
// model calls one the MCP request is held open. The turn so far returns to LlmService as an ordinary
// ProtocolResult, Beast dispatches the tool as it does for every protocol, and the committed result
// is what finally answers the held request. Antigravity then makes its next model call, which is the
// next ExecuteAsync. It runs a model call's tool calls one after another, so each turn carries one.
//
// The CLI takes neither a system prompt nor a tool list on its command line. Both come from a custom
// agent file in the process's private state folder: its body is Beast's system prompt, `tools: []`
// leaves out the built-in tools (three housekeeping ones remain, and are refused when asked for), and
// its mcpServers entry admits Beast's server, whose address and unlimited call time are in the
// folder's mcp_config.json — a server passed in session/new is cut off after three minutes.
//
// Antigravity owns the native conversation and cannot be handed one, so any break in step — a new
// conversation, a failed or interrupted turn — ends the process, and the next turn starts a fresh one
// seeded from canonical: the conversation itself when it is still only user text, otherwise a
// transcript of it. The CLI cuts a long prompt short and keeps its head, so a prompt past that size —
// a long transcript above all — goes over in parts, each acknowledged by the model before the next.
// That costs a model call per part, so a transcript is still the last resort.
//
// A process that ends while its conversation is still in step with canonical — a changed tool set,
// an idle process reaped while waiting on the user, a process that died between prompts — keeps its
// state folder, and the next turn's process resumes the same session (session/resume) with nothing
// replayed. The tool list is read from the agent file at start, so this is also how a session's tools
// change: the pending call is answered, the prompt cancelled, and the session resumed on new files.
// User text that arrives with a tool result is the same move without the restart: the call is
// answered, the prompt cancelled, and the text sent as the next prompt, so it reaches the model as
// the user's own turn rather than as tool output.
//
// Usage is the CLI's own: after each model call it reports that call's size (usage_update), with no
// split into fresh, cached and output, and a finished prompt reports the totals of all its calls with
// that split. So each turn measures the context from its call's size, and the prompt's last turn is
// charged the whole prompt's totals; the turns before it are charged nothing. Where no call reports its
// split, a turn's context follows the cache rule the live display uses: what the conversation held
// after the call before it is cached, the rest is fresh. A prompt ended by a cancel reports its totals
// too, and the next prompt's last turn is charged them.
public sealed class ProtocolAntigravity : IMcpToolHost
{
	private const string kServerName = "beast";
	private const string kAgentName  = "beast";
	private const string kToolPrefix = "mcp_beast_";

	// The event CallToolAsync adds to the connection's queue when the model calls a tool.
	private const string kToolCallEvent = "beastToolCall";

	// A process nobody has driven for this long is ended; the next turn reseeds a fresh one. This is
	// what reclaims the process of a finished subagent, whose last call is never answered.
	private static readonly TimeSpan kIdleLifetime = TimeSpan.FromHours(1);
	private static readonly TimeSpan kSetupTimeout = TimeSpan.FromSeconds(60);

	// The CLI keeps only the first 192,000 bytes or so of one prompt's text and drops the rest
	// (measured on agy 1.5.14, whether the text is one block or several). Anything longer is sent in
	// parts of this size, which leaves room for the line that introduces each part.
	private const int kMaxPromptBytes = 160000;

	private readonly object _lock   = new object();
	private          string _system = string.Empty;

	private AcpConnection?       _connection;
	private string               _sessionId     = string.Empty;
	private string               _stateDir      = string.Empty;
	private string               _routeUrl      = string.Empty;
	private string               _toolSignature = string.Empty;
	private List<ToolDefinition> _tools         = new List<ToolDefinition>();
	private Timer?               _idleTimer;
	private bool                 _executing;

	// The session an ended process left in the kept state folder for the next one to resume (empty =
	// none), and why the last process ended, for the session log.
	private string _resumeId    = string.Empty;
	private string _endedReason = string.Empty;

	// User content (text and image blocks) committed since the last thing sent to the process.
	private readonly List<JsonObject> _unsent = new List<JsonObject>();

	// The session/prompt request in flight (0 = none), how many of its turns were already returned, the
	// size of the model call not returned yet, and the conversation's size before that call.
	private int _promptId;
	private int _returned;
	private int _callUsed;
	private int _callBase;

	// The conversation's size after its last model call; 0 once the CLI's conversation starts over.
	private int _context;

	// The totals of prompts that ended in a cancel, not yet charged to a turn.
	private TokenUsageInfo _unbilled = new TokenUsageInfo { PromptTokens = 0, CompletionTokens = 0, CachedTokens = 0 };

	// The held MCP requests by call id, the call of the turn last returned, and the committed results.
	private readonly Dictionary<string, TaskCompletionSource<JsonObject>> _held    = new Dictionary<string, TaskCompletionSource<JsonObject>>(StringComparer.Ordinal);
	private readonly Dictionary<string, ToolResult>                       _results = new Dictionary<string, ToolResult>(StringComparer.Ordinal);
	private          string _outstandingId = string.Empty;

	public void Rehydrate(IReadOnlyList<CanonicalMessage> messages)
	{
		foreach (CanonicalMessage msg in messages)
		{
			if (msg is SystemMessage sm)
			{
				_system = sm.Text;
			}
		}
	}

	public void OnSystemMessage(string text)
	{
		_system = text;
	}

	public void OnUserMessage(string text)
	{
		lock (_lock)
		{
			AddUserContent(_unsent, text, null);
		}
	}

	public void OnUserMessage(string text, IReadOnlyList<MediaAttachment> attachments)
	{
		lock (_lock)
		{
			AddUserContent(_unsent, text, attachments);
		}
	}

	// Antigravity already holds the turn it produced; there is nothing to mirror.
	public void OnAssistantTurn(string text, string thinking, IReadOnlyList<SemanticToolCall> toolCalls)
	{
	}

	public void OnToolResult(ToolResult result)
	{
		lock (_lock)
		{
			_results[result.Id] = result;
		}
	}

	// Ends the process for good. Called when the proxy discards this protocol.
	public void Dispose()
	{
		lock (_lock)
		{
			StopLocked("protocol discarded", false);
		}
	}

	public async Task<ProtocolResult> ExecuteAsync(LlmModel model, ListenerBundle bundle, List<ToolDefinition> tools, LiveUsageProgress onProgress, SessionLogger logger, CancellationToken cancellationToken)
	{
		ProtocolResult result;
		lock (_lock)
		{
			_executing = true;
			_idleTimer?.Dispose();
			_idleTimer = null;
		}

		try
		{
			string         startError = string.Empty;
			int            startCode  = 0;
			AcpConnection? fresh      = null;
			string         signature  = ToolSignature(tools);
			bool           steering;
			bool           switching;
			bool           resuming = false;
			lock (_lock)
			{
				steering = _connection != null && !_connection.HasExited && _outstandingId.Length > 0 && _unsent.Count > 0;
			}

			// User text committed alongside a tool result goes over as a prompt of its own, never inside
			// the result: a model rightly distrusts instructions found in tool output. Antigravity takes
			// no message mid-prompt, so the prompt is brought to rest and the text starts the next one.
			// A prompt that will not end takes the process with it, and the next starts from canonical.
			if (steering && !await EndPromptAsync("the user sent a message", logger, cancellationToken))
			{
				lock (_lock)
				{
					StopLocked("the prompt would not end for the user's message", false);
				}
			}

			lock (_lock)
			{
				switching = _connection != null && !_connection.HasExited && signature != _toolSignature;
			}

			if (switching)
			{
				await EndForNewToolsAsync(logger, cancellationToken);
			}

			lock (_lock)
			{
				// A process that died between prompts took nothing with it; one that died mid-prompt did.
				if (_connection != null && _connection.HasExited)
				{
					StopLocked("process exited", _outstandingId.Length == 0 && _promptId == 0);
				}

				if (_connection == null)
				{
					resuming   = _resumeId.Length > 0;
					startError = StartLocked(model, tools, signature, bundle.Canonical.Messages, logger);
					fresh      = _connection;
				}
			}

			if (fresh != null)
			{
				(startError, startCode) = await OpenAsync(fresh, model, logger, cancellationToken);
			}

			// A session that will not reopen is given up: a fresh process, seeded from canonical.
			if (resuming && startError.Length > 0)
			{
				fresh = null;
				lock (_lock)
				{
					StopLocked($"session could not be resumed: {startError}", false);
					startError = StartLocked(model, tools, signature, bundle.Canonical.Messages, logger);
					fresh      = _connection;
				}

				if (fresh != null)
				{
					(startError, startCode) = await OpenAsync(fresh, model, logger, cancellationToken);
				}
			}

			if (startError.Length > 0)
			{
				lock (_lock)
				{
					StopLocked(startError, false);
				}

				result = Fail(startError, startCode, "StartFailed", model, logger, null);
			}
			else
			{
				string partsError = await SendLeadingPartsAsync(model, logger, cancellationToken);
				if (partsError.Length > 0)
				{
					lock (_lock)
					{
						StopLocked(partsError, false);
					}

					result = Fail(partsError, 0, "TurnFailed", model, logger, null);
				}
				else
				{
					lock (_lock)
					{
						DeliverLocked(model, logger);
					}

					result = await ReadTurnAsync(model, bundle, onProgress, logger, cancellationToken);
				}
			}
		}
		catch (OperationCanceledException)
		{
			// An interrupted turn leaves Antigravity mid-flight; the next turn starts over from canonical.
			lock (_lock)
			{
				StopLocked("turn interrupted", false);
			}

			throw;
		}
		finally
		{
			lock (_lock)
			{
				_executing = false;
				if (_connection != null)
				{
					_idleTimer = new Timer(_ => ReapIdle(), null, kIdleLifetime, Timeout.InfiniteTimeSpan);
				}
			}
		}
		return result;
	}

	// ---- MCP side (called from McpBridge) ----

	public JsonArray McpToolList()
	{
		JsonArray list = new JsonArray();
		lock (_lock)
		{
			foreach (ToolDefinition tool in _tools)
			{
				list.Add((JsonNode)new JsonObject
				{
					["name"]        = tool.Function.Name,
					["description"] = tool.Function.Description,
					["inputSchema"] = tool.Function.Parameters.DeepClone()
				});
			}
		}
		return list;
	}

	// Held until Beast has committed this call's result and asked for the next turn. The call reaches
	// the turn being read as an event on the connection's own queue, in step with the model's output.
	public async Task<JsonObject> CallToolAsync(string name, JsonObject arguments)
	{
		TaskCompletionSource<JsonObject> reply = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
		lock (_lock)
		{
			if (_connection == null)
			{
				reply.TrySetResult(McpBridge.TextReply($"[the {kServerName} session ended before this call was answered]", true));
			}
			else
			{
				string id = $"call_{Guid.NewGuid():N}";
				_held[id] = reply;
				_connection.Inject(new JsonObject
				{
					[kToolCallEvent] = new JsonObject { ["id"] = id, ["name"] = name, ["arguments"] = arguments.DeepClone() }
				});
			}
		}
		return await reply.Task;
	}

	// ---- Process lifecycle ----

	// Builds the process's private state folder and starts it. Returns the reason when it cannot start.
	private string StartLocked(LlmModel model, List<ToolDefinition> tools, string signature, IReadOnlyList<CanonicalMessage> canonical, SessionLogger logger)
	{
		string error    = string.Empty;
		bool   resuming = _resumeId.Length > 0;

		ResetPromptLocked();
		foreach (CanonicalMessage msg in canonical)
		{
			if (msg is SystemMessage sm)
			{
				_system = sm.Text;
			}
		}

		// A fresh process knows nothing, so everything it needs comes from canonical: the system
		// prompt, and the conversation as the first user message. One that resumes a kept session
		// already holds the conversation and is owed only what was committed since.
		if (!resuming)
		{
			_unsent.Clear();
			SeedFromCanonical(canonical, _unsent);
			_stateDir = Antigravity.CreateStateDir(model.ApiKey);
		}

		_tools         = new List<ToolDefinition>(tools);
		_toolSignature = signature;
		_routeUrl      = McpBridge.Shared().Register(this);

		string configDir = Path.Combine(_stateDir, "config");
		string agentsDir = Path.Combine(configDir, "agents");
		Antigravity.CreatePrivateDirectory(configDir);
		Antigravity.CreatePrivateDirectory(agentsDir);
		Antigravity.WritePrivateFile( Path.Combine(configDir, "mcp_config.json"), McpConfig(tools, _routeUrl));
		Antigravity.WritePrivateFile(Path.Combine(agentsDir, $"{kAgentName}.md"),   AgentFile(tools, _system));

		List<string> args = new List<string> { "--agent", kAgentName };
		(AcpConnection? connection, string startError) = AcpConnection.Start(Antigravity.StartInfo(_stateDir, args));
		if (connection != null)
		{
			_connection = connection;

			string after = _endedReason.Length > 0 ? $" (the last process ended: {_endedReason})" : string.Empty;
			string how   = resuming ? $", resuming session {_resumeId}" : (_endedReason.Length > 0 ? ", starting over from the saved conversation" : string.Empty);
			_endedReason = string.Empty;
			logger.Write(model.Config.Name, model.Endpoint, $"[antigravity] started pid {connection.Pid}: agy acp --agent {kAgentName}{how}{after}");
		}
		else
		{
			error = $"The Antigravity CLI (agy) could not be started: {startError}";
		}
		return error;
	}

	// Opens the session on a fresh process and puts it on the configured model. A thinking level is
	// part of the model id the CLI takes; without one the model is picked by its family name.
	private async Task<(string Error, int Code)> OpenAsync(AcpConnection connection, LlmModel model, SessionLogger logger, CancellationToken ct)
	{
		string stateDir;
		string resumeId;
		lock (_lock)
		{
			stateDir  = _stateDir;
			resumeId  = _resumeId;
			_resumeId = string.Empty;
		}

		(JsonObject? session, int code, string error) = await Antigravity.OpenSessionAsync(connection, stateDir, resumeId, ct);
		if (session != null)
		{
			string sessionId = resumeId.Length > 0 ? resumeId : session["sessionId"]?.ToString() ?? string.Empty;
			lock (_lock)
			{
				_sessionId = sessionId;
			}

			string      cliModel = Antigravity.CliModel(model.ConfigId);
			string?     effort   = ReasoningEffort.Sent(model.Config.ReasoningEffort);
			JsonObject? chosen;
			if (effort != null)
			{
				(chosen, code, error) = await connection.RequestAsync("session/set_model", new JsonObject { ["sessionId"] = sessionId, ["modelId"] = $"{cliModel}-{effort}" }, kSetupTimeout, ct);
			}
			else
			{
				(chosen, code, error) = await connection.RequestAsync("session/set_config_option", new JsonObject { ["sessionId"] = sessionId, ["configId"] = "model", ["value"] = cliModel }, kSetupTimeout, ct);
			}

			if (chosen != null)
			{
				logger.Note($"[antigravity] session {sessionId}{(resumeId.Length > 0 ? " resumed" : string.Empty)} on {cliModel}{ReasoningEffort.DisplaySuffix(model.Config.ReasoningEffort)}");
			}
			else
			{
				error = $"Antigravity does not offer {cliModel}{ReasoningEffort.DisplaySuffix(model.Config.ReasoningEffort)}: {error}";
			}
		}
		return (error, code);
	}

	// The tool set changed under a live process. Its conversation is kept by bringing it to rest first,
	// so the model never acts on the old tools. A prompt that will not end is given up.
	private async Task EndForNewToolsAsync(SessionLogger logger, CancellationToken ct)
	{
		bool atRest = await EndPromptAsync("the tool set changed", logger, ct);
		lock (_lock)
		{
			StopLocked("tool set changed", atRest);
		}
	}

	// Brings the prompt in flight to rest without losing what it did: the pending call gets its result,
	// and the prompt is cancelled before the model can act on it — the CLI records the result and ends
	// the prompt. Answering first matters: a call cancelled while held is recorded as cancelled. Returns
	// false when the prompt would not end.
	private async Task<bool> EndPromptAsync(string why, SessionLogger logger, CancellationToken ct)
	{
		AcpConnection connection;
		int           promptId;
		bool          midPrompt;
		lock (_lock)
		{
			connection = _connection!;
			promptId   = _promptId;
			midPrompt  = _outstandingId.Length > 0;
			if (midPrompt)
			{
				AnswerOutstandingLocked();
				connection.Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "session/cancel", ["params"] = new JsonObject { ["sessionId"] = _sessionId } });
			}
		}

		bool atRest = true;
		int  tokens = 0;
		if (midPrompt)
		{
			atRest = false;
			using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
			limit.CancelAfter(kSetupTimeout);
			try
			{
				while (!atRest && await connection.Events.WaitToReadAsync(limit.Token))
				{
					if (connection.Events.TryRead(out JsonObject? evt))
					{
						if (evt["method"]?.ToString() == "session/request_permission")
						{
							AnswerPermission(connection, evt);
						}

						// A call the model made before the cancel landed is never run.
						if (evt[kToolCallEvent] is JsonObject stray)
						{
							lock (_lock)
							{
								if (_held.Remove(stray["id"]?.ToString() ?? string.Empty, out TaskCompletionSource<JsonObject>? reply))
								{
									reply.TrySetResult(McpBridge.TextReply("[the call was not run]", true));
								}
							}
						}

						// A model call made before the cancel landed still grew the conversation.
						if (evt["params"]?["update"] is JsonObject update && update["sessionUpdate"]?.ToString() == "usage_update"
							&& update["used"] is JsonValue used && used.TryGetValue(out int size) && size > 0)
						{
							lock (_lock)
							{
								_context = size;
							}
						}

						// The cancelled prompt's totals are charged to the next prompt's last turn.
						atRest = AcpConnection.IsResponseTo(evt, promptId);
						if (atRest && evt["result"]?["usage"] is JsonObject usage)
						{
							tokens = ReadInt(usage, "totalTokens");
							lock (_lock)
							{
								int cached = ReadInt(usage, "cachedReadTokens");
								RunTotals.AddOutputTokens(ReadInt(usage, "outputTokens"));
								_unbilled = new TokenUsageInfo
								{
									PromptTokens     = _unbilled.PromptTokens + ReadInt(usage, "inputTokens") + cached,
									CompletionTokens = _unbilled.CompletionTokens + ReadInt(usage, "outputTokens"),
									CachedTokens     = _unbilled.CachedTokens + cached
								};
							}
						}
					}
				}
			}
			catch (OperationCanceledException) when (!ct.IsCancellationRequested)
			{
			}

			logger.Note(atRest
				? $"[antigravity] prompt cancelled after its tool result because {why} ({tokens} tokens over the whole prompt)"
				: $"[antigravity] prompt did not end within {kSetupTimeout.TotalSeconds:0}s of being cancelled because {why}");
		}

		lock (_lock)
		{
			if (atRest)
			{
				ResetPromptLocked();
			}
		}
		return atRest;
	}

	// Kills the process (if any) and releases everything tied to it. Held MCP requests are answered
	// so no bridge request outlives the process it belonged to. keepSession leaves the state folder
	// for the next process to resume the session from; otherwise the conversation there is discarded.
	private void StopLocked(string reason, bool keepSession)
	{
		_endedReason = reason;
		if (_connection != null)
		{
			Console.Error.WriteLine($"[Antigravity] Ending the CLI process: {reason}.");
			_connection.Kill();
			_connection = null;
		}

		if (_routeUrl.Length > 0)
		{
			McpBridge.Shared().Unregister(_routeUrl);
			_routeUrl = string.Empty;
		}

		if (keepSession && _sessionId.Length > 0)
		{
			_resumeId = _sessionId;
		}
		else
		{
			Antigravity.DeleteStateDir(_stateDir);
			_stateDir = string.Empty;
			_resumeId = string.Empty;
			_context  = 0;
		}

		_sessionId = string.Empty;

		foreach ((string _, TaskCompletionSource<JsonObject> reply) in _held)
		{
			reply.TrySetResult(McpBridge.TextReply($"[the {kServerName} session ended before this call was answered]", true));
		}

		_held.Clear();
		_results.Clear();
		_outstandingId = string.Empty;
		ResetPromptLocked();
		_idleTimer?.Dispose();
		_idleTimer = null;
	}

	private void ReapIdle()
	{
		lock (_lock)
		{
			// A process waiting on the user is resumed when they return; a finished subagent's, whose
			// last call is still held, is never driven again.
			if (!_executing && _connection != null)
			{
				StopLocked($"idle for {kIdleLifetime.TotalMinutes:0} minutes", _outstandingId.Length == 0 && _promptId == 0);
			}
		}
	}

	private void ResetPromptLocked()
	{
		_promptId = 0;
		_returned = 0;
		_callUsed = 0;
		_callBase = 0;
	}

	// ---- Sending ----

	// Hands the process what the next turn needs: the result of the last turn's tool call (through
	// the held MCP request), or a new prompt when the model is waiting on the user.
	private void DeliverLocked(LlmModel model, SessionLogger logger)
	{
		if (_outstandingId.Length > 0)
		{
			AnswerOutstandingLocked();
		}
		else
		{
			// Nothing new would leave the model with no turn to take; only a retry lands here.
			if (_unsent.Count == 0)
			{
				AddUserContent(_unsent, "Continue.", null);
			}

			JsonArray prompt = new JsonArray();
			foreach (JsonObject block in _unsent)
			{
				prompt.Add((JsonNode)block.DeepClone());
			}

			_unsent.Clear();

			JsonObject parameters = new JsonObject { ["sessionId"] = _sessionId, ["prompt"] = prompt };
			logger.Write(model.Config.Name, model.Endpoint, parameters.ToJsonString());
			ResetPromptLocked();
			_promptId = _connection!.SendRequest("session/prompt", parameters);
		}
	}

	// A prompt too long for the CLI goes over in parts: every part but the last is a prompt of its own
	// that the model only acknowledges, and the last is left as the unsent prompt of the turn itself.
	// Returns the reason when a part was not taken. The acknowledgements are not turns of Beast's, so
	// their tokens are noted in the session log and charged to no turn.
	private async Task<string> SendLeadingPartsAsync(LlmModel model, SessionLogger logger, CancellationToken ct)
	{
		string        error = string.Empty;
		List<string>  parts = new List<string>();
		AcpConnection connection;
		string        sessionId;
		lock (_lock)
		{
			connection = _connection!;
			sessionId  = _sessionId;
			if (_outstandingId.Length == 0)
			{
				parts = TakeLeadingPartsLocked();
			}
		}

		TimeSpan timeout = TimeSpan.FromSeconds(ProtocolHelpers.RequestTimeoutSeconds(model));
		for (int i = 0; i < parts.Count && error.Length == 0; i++)
		{
			string     text       = $"[Part {i + 1} of {parts.Count + 1} of a message too long to arrive at once. Reply with only the word OK and wait for the rest.]\n\n{parts[i]}";
			JsonObject parameters = new JsonObject
			{
				["sessionId"] = sessionId,
				["prompt"]    = new JsonArray((JsonNode)new JsonObject { ["type"] = "text", ["text"] = text })
			};

			logger.Write(model.Config.Name, model.Endpoint, parameters.ToJsonString());
			(JsonObject? answer, int _, string failure) = await connection.RequestAsync("session/prompt", parameters, timeout, ct);
			if (answer != null)
			{
				int tokens = answer["usage"] is JsonObject usage ? ReadInt(usage, "totalTokens") : 0;
				logger.Note($"[antigravity] part {i + 1} of {parts.Count + 1} of a long prompt delivered ({Encoding.UTF8.GetByteCount(text)} bytes, {tokens} tokens)");
			}
			else
			{
				error = $"Antigravity did not take part {i + 1} of {parts.Count + 1} of a long prompt: {failure}";
			}
		}
		return error;
	}

	// When the unsent text is more than one prompt can carry, returns all of it but the last part and
	// leaves that last part (with any images) as the unsent prompt. Returns nothing when it fits.
	private List<string> TakeLeadingPartsLocked()
	{
		List<string>     leading = new List<string>();
		StringBuilder    text    = new StringBuilder();
		List<JsonObject> other   = new List<JsonObject>();
		foreach (JsonObject block in _unsent)
		{
			if (block["type"]?.ToString() == "text")
			{
				if (text.Length > 0)
				{
					text.Append("\n\n");
				}

				text.Append(block["text"]?.ToString() ?? string.Empty);
			}
			else
			{
				other.Add(block);
			}
		}

		string whole = text.ToString();
		if (Encoding.UTF8.GetByteCount(whole) > kMaxPromptBytes)
		{
			leading     = SplitByBytes(whole, kMaxPromptBytes);
			string last = leading[leading.Count - 1];
			leading.RemoveAt(leading.Count - 1);

			_unsent.Clear();
			_unsent.Add(new JsonObject { ["type"] = "text", ["text"] = $"[Part {leading.Count + 1} of {leading.Count + 1}, the last. The message is now complete; act on all of it.]\n\n{last}" });
			_unsent.AddRange(other);
		}
		return leading;
	}

	// Cuts text into pieces of at most maxBytes of UTF-8, at a line end when one falls in a piece's
	// second half, and never inside a surrogate pair.
	private static List<string> SplitByBytes(string text, int maxBytes)
	{
		List<string> pieces = new List<string>();
		int          start  = 0;
		while (start < text.Length)
		{
			int  end     = start;
			int  bytes   = 0;
			int  lineEnd = -1;
			bool full    = false;
			while (end < text.Length && !full)
			{
				int width = char.IsHighSurrogate(text[end]) && end + 1 < text.Length ? 2 : 1;
				int size  = Encoding.UTF8.GetByteCount(text.AsSpan(end, width));
				if (bytes + size > maxBytes)
				{
					full = true;
				}
				else
				{
					bytes += size;
					end   += width;
					if (text[end - 1] == '\n')
					{
						lineEnd = end;
					}
				}
			}

			if (full && lineEnd > start + (end - start) / 2)
			{
				end = lineEnd;
			}

			pieces.Add(text.Substring(start, end - start));
			start = end;
		}
		return pieces;
	}

	// Answers the held MCP request of the last turn's tool call with its committed result.
	private void AnswerOutstandingLocked()
	{
		JsonObject answer = _results.TryGetValue(_outstandingId, out ToolResult? result)
			? McpBridge.ToolReply(result)
			: McpBridge.TextReply("[the call was not run]", true);

		if (_held.Remove(_outstandingId, out TaskCompletionSource<JsonObject>? reply))
		{
			reply.TrySetResult(answer);
		}

		_outstandingId = string.Empty;
		_results.Clear();
	}

	// ---- Reading a turn ----

	// Reads events until the model calls a tool (its result is delivered on the next ExecuteAsync) or
	// the prompt finishes.
	private async Task<ProtocolResult> ReadTurnAsync(LlmModel model, ListenerBundle bundle, LiveUsageProgress onProgress, SessionLogger logger, CancellationToken cancellationToken)
	{
		AcpConnection connection;
		int           promptId;
		lock (_lock)
		{
			connection = _connection!;
			promptId   = _promptId;
		}

		TimeSpan        idleTimeout   = TimeSpan.FromSeconds(ProtocolHelpers.RequestTimeoutSeconds(model));
		StringBuilder   text          = new StringBuilder();
		StringBuilder   thinking      = new StringBuilder();
		string?         openTag       = null;
		int             streamedChars = 0;
		ProtocolResult? result        = null;
		WorkMeter?      meter         = WorkMeter.Current;
		long            meterMark     = 0;

		using CancellationTokenSource idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		try
		{
			while (result == null)
			{
				idle.CancelAfter(idleTimeout);
				JsonObject? evt = null;
				try
				{
					if (await connection.Events.WaitToReadAsync(idle.Token))
					{
						connection.Events.TryRead(out evt);
					}
				}
				catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
				{
					lock (_lock)
					{
						StopLocked("no output within the request timeout", false);
					}

					result = logger.ProtocolFailure(ProtocolResult.Transient($"Antigravity produced nothing for {idleTimeout.TotalSeconds:0}s", null),
						model, DetectedProtocol.Antigravity, "Timeout", null, "idle timeout", null, null);
					break;
				}

				if (evt == null)
				{
					string tail = connection.StderrTail();
					lock (_lock)
					{
						StopLocked("process exited", false);
					}

					result = logger.ProtocolFailure(ProtocolResult.Transient($"Antigravity exited mid-turn: {tail}", null),
						model, DetectedProtocol.Antigravity, "ProcessExited", null, tail, null, null);
					break;
				}

				meter?.Received(ref meterMark);

				string method = evt["method"]?.ToString() ?? string.Empty;
				if (evt[kToolCallEvent] is JsonObject call)
				{
					result = CompleteToolCall(call, text, thinking, model);
				}
				else if (method == "session/update" && evt["params"]?["update"] is JsonObject update)
				{
					string kind = update["sessionUpdate"]?.ToString() ?? string.Empty;
					// Message and thought chunks carry one content block; tool-call updates carry an array.
					string chunk = update["content"] is JsonObject block ? block["text"]?.ToString() ?? string.Empty : string.Empty;
					if (kind == "agent_message_chunk")
					{
						text.Append(chunk);
						streamedChars += chunk.Length;
						if (openTag == StreamTag.Assistant || !string.IsNullOrWhiteSpace(chunk))
						{
							openTag = StreamChunk(bundle, openTag, StreamTag.Assistant, chunk);
						}
					}
					else if (kind == "agent_thought_chunk")
					{
						thinking.Append(chunk);
						streamedChars += chunk.Length;
						openTag        = StreamChunk(bundle, openTag, StreamTag.Thinking, chunk);
					}
					else if (kind == "usage_update" && update["used"] is JsonValue used && used.TryGetValue(out int tokens) && tokens > 0)
					{
						lock (_lock)
						{
							_callBase = _context;
							_callUsed = tokens;
							_context  = tokens;
						}
					}

					// Nothing is charged until the prompt ends.
					int prompt;
					int cached;
					lock (_lock)
					{
						prompt = _callUsed;
						cached = Math.Min(_callBase, _callUsed);
					}

					onProgress(prompt, streamedChars / 4, 0m, cached);
				}
				else if (method == "session/request_permission")
				{
					AnswerPermission(connection, evt);
				}
				else if (method.Length > 0 && evt["id"] != null)
				{
					// Beast offers the CLI no file or terminal services of its own.
					connection.Send(new JsonObject
					{
						["jsonrpc"] = "2.0",
						["id"]      = evt["id"]!.DeepClone(),
						["error"]   = new JsonObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" }
					});
				}
				else if (AcpConnection.IsResponseTo(evt, promptId))
				{
					result = CompletePrompt(evt, text, thinking, model, logger);
				}
			}
		}
		finally
		{
			if (openTag != null)
			{
				bundle.Transport?.OnStreamEnd(openTag);
			}
		}

		// The loop only ends once a result is set.
		return result!;
	}

	// Opens (or switches to) the stream block for tag and sends one chunk; returns the open tag.
	private static string StreamChunk(ListenerBundle bundle, string? openTag, string tag, string chunk)
	{
		if (openTag != tag)
		{
			if (openTag != null)
			{
				bundle.Transport?.OnStreamEnd(openTag);
			}

			bundle.Transport?.OnStreamStart(tag);
		}
		bundle.Transport?.OnStreamChunk(tag, chunk);
		return tag;
	}

	// The model called one of Beast's tools: the turn so far, with that call, goes back to Beast. The
	// size of the model call that made it is known already; a second call from the same model call
	// has none of its own. The prompt's last turn is charged for all of them.
	private ProtocolResult CompleteToolCall(JsonObject call, StringBuilder text, StringBuilder thinking, LlmModel model)
	{
		SemanticToolCall toolCall = new SemanticToolCall
		{
			Id            = call["id"]?.ToString() ?? string.Empty,
			Name          = call["name"]?.ToString() ?? string.Empty,
			ArgumentsJson = call["arguments"]?.ToJsonString() ?? "{}"
		};

		int prompt;
		int cached;
		lock (_lock)
		{
			_outstandingId = toolCall.Id;
			prompt         = _callUsed;
			cached         = Math.Min(_callBase, _callUsed);
			_returned++;
			_callUsed = 0;
		}

		TokenUsageInfo      usage   = new TokenUsageInfo { PromptTokens = prompt, CompletionTokens = 0, CachedTokens = cached };
		TokenUsageInfo      none    = new TokenUsageInfo { PromptTokens = 0, CompletionTokens = 0, CachedTokens = 0 };
		ProtocolCallPayload payload = new ProtocolCallPayload(text.ToString(), thinking.ToString(), new List<SemanticToolCall> { toolCall }, new List<ToolResult>(), "tool_calls", usage, 0m).BilledAs(none, 0m);

		// No model call was reported since the last tool call, so this one came from the same model call.
		if (prompt == 0)
		{
			payload = payload.ContinuingModelCall();
		}

		return ProtocolResult.Succeeded(payload);
	}

	// The prompt's own response: the turn is over. Its usage totals every model call of the prompt, and
	// this turn is charged all of it. A response with no usage made no model call at all — the CLI
	// reports its own failures as message text — and is a failed turn.
	private ProtocolResult CompletePrompt(JsonObject response, StringBuilder text, StringBuilder thinking, LlmModel model, SessionLogger logger)
	{
		ProtocolResult result;
		int            returned;
		int            callUsed;
		int            callBase;
		lock (_lock)
		{
			returned = _returned;
			callUsed = _callUsed;
			callBase = _callBase;
			ResetPromptLocked();
		}

		JsonObject? usage = response["result"] is JsonObject done ? done["usage"] as JsonObject : null;
		if (response["error"] is JsonObject failure)
		{
			int    code    = failure["code"] is JsonValue value && value.TryGetValue(out int number) ? number : 0;
			string message = failure["message"]?.ToString() ?? "the prompt failed";
			lock (_lock)
			{
				StopLocked($"prompt failed: {message}", false);
			}

			result = Fail(message, code, "TurnFailed", model, logger, response.ToJsonString());
		}
		else if (usage == null)
		{
			string message = text.ToString().Trim();
			if (message.Length == 0)
			{
				message = "Antigravity ended the turn without calling the model.";
			}

			lock (_lock)
			{
				StopLocked($"turn ended without a model call: {message}", false);
			}

			result = Fail(message, 0, "TurnFailed", model, logger, response.ToJsonString());
		}
		else
		{
			int            output  = ReadInt(usage, "outputTokens");
			int            cached  = ReadInt(usage, "cachedReadTokens");
			int            prompt  = ReadInt(usage, "inputTokens") + cached;
			string         stopped = response["result"]?["stopReason"]?.ToString() ?? "end_turn";
			TokenUsageInfo billed  = TakeBilling(prompt, cached, output);

			// A prompt of one model call measured its context with the split; otherwise the last call's
			// size is the context, and it holds every call's output.
			TokenUsageInfo context = new TokenUsageInfo { PromptTokens = prompt, CompletionTokens = output, CachedTokens = cached };
			if (returned > 0 && callUsed > 0)
			{
				int read = Math.Max(0, callUsed - output);
				context  = new TokenUsageInfo { PromptTokens = read, CompletionTokens = callUsed - read, CachedTokens = Math.Min(callBase, read) };
			}

			ProtocolCallPayload payload = new ProtocolCallPayload(text.ToString(), thinking.ToString(), new List<SemanticToolCall>(), new List<ToolResult>(),
				ProtocolHelpers.TurnFinishReason(stopped, false), context, 0m);
			result = ProtocolResult.Succeeded(payload.BilledAs(billed, Cost(model, billed.PromptTokens - billed.CachedTokens, billed.CachedTokens, billed.CompletionTokens)));
		}
		return result;
	}

	// This prompt's totals plus those of the prompts a cancel ended since the last charge.
	private TokenUsageInfo TakeBilling(int prompt, int cached, int output)
	{
		TokenUsageInfo billed;
		lock (_lock)
		{
			billed = new TokenUsageInfo { PromptTokens = prompt + _unbilled.PromptTokens, CompletionTokens = output + _unbilled.CompletionTokens, CachedTokens = cached + _unbilled.CachedTokens };

			// RunTotals counted the cancelled prompts as they ended, and counts everything billed here.
			RunTotals.AddOutputTokens(-_unbilled.CompletionTokens);
			_unbilled = new TokenUsageInfo { PromptTokens = 0, CompletionTokens = 0, CachedTokens = 0 };
		}
		return billed;
	}

	// Only Beast's own tools may run. What is left of Antigravity's built-ins is refused, which the
	// model sees as a denied call.
	private static void AnswerPermission(AcpConnection connection, JsonObject request)
	{
		string name   = request["params"]?["toolCall"]?["name"]?.ToString() ?? string.Empty;
		string wanted = name.StartsWith(kToolPrefix, StringComparison.Ordinal) ? "allow" : "reject";
		string option = wanted == "allow" ? "allow" : "deny";
		if (request["params"]?["options"] is JsonArray options)
		{
			foreach (JsonNode? offered in options)
			{
				if ((offered?["kind"]?.ToString() ?? string.Empty).StartsWith(wanted, StringComparison.Ordinal))
				{
					option = offered?["optionId"]?.ToString() ?? option;
					break;
				}
			}
		}

		connection.Send(new JsonObject
		{
			["jsonrpc"] = "2.0",
			["id"]      = request["id"]?.DeepClone(),
			["result"]  = new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = option } }
		});
	}

	// Sorts a failure the CLI reported in words. A lapsed sign-in needs a person; a usage limit is
	// fallen back from; anything else is worth another try on a fresh process.
	private static ProtocolResult Fail(string message, int code, string kind, LlmModel model, SessionLogger logger, string? body)
	{
		ProtocolResult failure;
		string         lower = message.ToLowerInvariant();
		if (lower.Contains("authentication required") || lower.Contains("sign in") || lower.Contains("unauthenticated"))
		{
			failure = ProtocolResult.FailedHttp($"{message} Open /config and choose Google Subscription to sign in again.", 401);
			kind    = "ClientError";
		}
		else if (lower.Contains("quota") || lower.Contains("rate limit") || lower.Contains("resource_exhausted") || lower.Contains("resource exhausted") || lower.Contains("429"))
		{
			failure = ProtocolResult.RateLimited(null, $"Google subscription usage limit reached: {message}");
			kind    = "RateLimited";
		}
		else if (ProtocolHelpers.IsContextOverflow(message))
		{
			failure = ProtocolResult.ContextFull(message);
			kind    = "ContextOverflow";
		}
		else if (kind == "StartFailed")
		{
			failure = ProtocolResult.Failed(message);
		}
		else
		{
			failure = ProtocolResult.Transient(message, null);
		}
		return logger.ProtocolFailure(failure, model, DetectedProtocol.Antigravity, kind, code != 0 ? code : null, message, body, null);
	}

	// ---- Files the CLI reads ----

	// Beast's tool server for this conversation: no time limit on a call (a subagent can run for
	// hours), and every tool declared to the model directly rather than behind the CLI's lookup tool.
	private static string McpConfig(List<ToolDefinition> tools, string routeUrl)
	{
		JsonObject eager = new JsonObject();
		foreach (ToolDefinition tool in tools)
		{
			eager[tool.Function.Name] = new JsonObject { ["eager"] = true };
		}

		JsonObject server = new JsonObject { ["serverUrl"] = routeUrl, ["timeoutSeconds"] = -1, ["tools"] = eager };
		return new JsonObject { ["mcpServers"] = new JsonObject { [kServerName] = server } }.ToJsonString();
	}

	// The custom agent this conversation runs as: no built-in tools, Beast's server admitted, and
	// Beast's system prompt as its instructions.
	private static string AgentFile(List<ToolDefinition> tools, string system)
	{
		StringBuilder file = new StringBuilder();
		file.Append("---\n");
		file.Append($"name: {kAgentName}\n");
		file.Append("description: Beast conversation\n");
		file.Append("tools: []\n");
		file.Append("commandExecutionPolicy: off\n");
		file.Append("mcpServers:\n");
		file.Append($"  - name: {kServerName}\n");
		if (tools.Count > 0)
		{
			file.Append("    tools:\n");
			foreach (ToolDefinition tool in tools)
			{
				file.Append($"      {tool.Function.Name}:\n        eager: true\n");
			}
		}
		file.Append("---\n");
		file.Append(system);
		file.Append('\n');
		return file.ToString();
	}

	// ---- Content shapes ----

	// The first prompt of a fresh process. A conversation that is still only user turns goes over as
	// itself; anything further along goes as a transcript, since Antigravity cannot be handed
	// assistant turns or tool results it did not produce.
	private static void SeedFromCanonical(IReadOnlyList<CanonicalMessage> canonical, List<JsonObject> into)
	{
		bool onlyUser = true;
		foreach (CanonicalMessage msg in canonical)
		{
			if (msg is AssistantMessage || msg is ToolResultMessage)
			{
				onlyUser = false;
			}
		}

		if (onlyUser)
		{
			foreach (CanonicalMessage msg in canonical)
			{
				if (msg is UserMessage um)
				{
					AddUserContent(into, um.Text, um.Attachments);
				}
			}
		}
		else
		{
			string transcript = string.Concat(Summarizer.RenderTranscript(canonical));
			AddUserContent(into, $"[This conversation continues in a new session. Everything so far follows as a transcript; carry on from where it ends.]\n\n{transcript}", null);
		}
	}

	// ACP content blocks: text, and images as base64 data with their mime type.
	private static void AddUserContent(List<JsonObject> into, string text, IReadOnlyList<MediaAttachment>? attachments)
	{
		if (!string.IsNullOrWhiteSpace(text))
		{
			into.Add(new JsonObject { ["type"] = "text", ["text"] = text });
		}

		if (attachments != null)
		{
			foreach (MediaAttachment att in attachments)
			{
				if (att.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
				{
					into.Add(new JsonObject { ["type"] = "image", ["mimeType"] = att.MimeType, ["data"] = att.Base64Data });
				}
				else
				{
					into.Add(new JsonObject { ["type"] = "text", ["text"] = $"[A {att.MimeType} attachment was supplied, but this provider does not accept that input type.]" });
				}
			}
		}
	}

	// ---- Helpers ----

	private static string ToolSignature(List<ToolDefinition> tools)
	{
		StringBuilder sb = new StringBuilder();
		foreach (ToolDefinition tool in tools)
		{
			sb.Append(tool.Function.Name).Append('\n');
		}

		return sb.ToString();
	}

	private static decimal Cost(LlmModel model, int freshInput, int cacheRead, int output)
	{
		return (freshInput / 1_000_000m) * model.Config.Cost.Input
			 + (cacheRead / 1_000_000m) * model.Config.Cost.CacheRead
			 + (output / 1_000_000m) * model.Config.Cost.Output;
	}

	private static int ReadInt(JsonObject node, string key)
	{
		return node[key] is JsonValue value && value.TryGetValue(out int number) ? number : 0;
	}
}