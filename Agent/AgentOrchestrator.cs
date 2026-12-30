using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;


// Drives a set of SessionHandlers concurrently, one per root conversation.
// Routes inbound messages to any active session in the tree; spawns child sessions on behalf of
// SessionHandlers. Global commands (/quit, /finish, /reload, /help) are handled here; all
// per-session commands are delivered to the target session's queue via Deliver.
public class AgentOrchestrator : ISessionOrchestrator
{
	private readonly ITransportServer        _transport;
	private readonly CancellationTokenSource _cancellationTokenSource;
	private readonly LlmRegistry             _registry;
	private readonly RoleService             _roleService;
	private readonly SettingsService         _settings;
	private readonly SemaphoreSlim           _reloadGate = new SemaphoreSlim(1, 1);
	// True when there is nowhere to save sessions (a native debugger run with no /workspace): the root session is
	// ephemeral and nothing is resumed. A current-folder launch in Docker still saves and resumes.
	private readonly bool _ephemeral;

	// All live sessions tracked by the orchestrator, keyed by session ID.
	private readonly object                      _sessionLock = new object();
	private readonly Dictionary<string, Session> _allSessions = new Dictionary<string, Session>(StringComparer.Ordinal);

	// Live completion callbacks, keyed by the session that owes the reply: each is a caller in this
	// process awaiting SpawnChildAsync's result. Deliberately not persisted — a session loaded from
	// disk can have no waiting caller, so it reconstitutes with no callback and just chats.
	// Compaction re-keys an entry to the successor that inherited the obligation. Guarded by _sessionLock.
	private readonly Dictionary<string, Action<bool, string, int>> _completions = new Dictionary<string, Action<bool, string, int>>(StringComparer.Ordinal);

	// The in-flight /test run, if any. Single-flight: overlapping suite runs would share the
	// registry and live sessions and interleave their output.
	private Task? _testTask;

	// Global commands that can take long (/reload, the config applies, /finish, delete-session), with the session that sent
	// each. One worker runs them in the order they came, off the input loop, so /cancel, /pause and /quit are always read.
	private readonly Channel<(string SessionId, string Text)> _slowCommands = Channel.CreateUnbounded<(string SessionId, string Text)>();

	// Judges bash commands with the HallMonitor role's decision models, and calibrates each new one the
	// first time it is assigned. Created in RunAsync once the models are loaded.
	private HallMonitor? _hallMonitor;

	// Runs host_command on the user's machine through the client, after HallMonitor's judgment.
	private HostCommands? _hostCommands;

	// request_model's questions to the user, and their answers.
	private ModelRequests? _modelRequests;

	// Set by the client's /unattended (beast -p): nobody watches the session list, so roots are not named.
	private volatile bool _unattended;

	// Roots whose naming has started, so a root is named once however many tool rounds run before the name lands.
	private readonly HashSet<string> _naming = new HashSet<string>(StringComparer.Ordinal);

	// Completed by the client's /client-ready, which follows the setup it sends on connecting (/host-shells,
	// /force-model, /unattended). No handler starts before it: a session restored with work still out would
	// otherwise run its first turn without that setup, on a model --model ruled out.
	private readonly TaskCompletionSource _clientReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

	public HostCommands? HostCommands
	{
		get
		{
			return _hostCommands;
		}
	}

	// The session the client is showing, for agent-wide notices such as calibration progress: the first
	// session, then whichever one last changed the configuration.
	private string _noticeSessionId = string.Empty;

	public AgentOrchestrator(
		LlmRegistry             registry,
		RoleService             roleService,
		SettingsService         settings,
		ITransportServer        transport,
		CancellationTokenSource cancellationTokenSource,
		bool                    ephemeral)
	{
		_registry                = registry;
		_roleService             = roleService;
		_settings                = settings;
		_transport               = transport;
		_cancellationTokenSource = cancellationTokenSource;
		_ephemeral               = ephemeral;
	}

	public async Task RunAsync()
	{
		CancellationToken ct = _cancellationTokenSource.Token;

		// Each startup phase's time goes to the container log, so a slow start says where it went.
		Stopwatch startup = Stopwatch.StartNew();

		_roleService.Reload();
		_settings.LoadSettings();
		_registry.UseCatalogStore(CatalogStore.DefaultPath);
		_registry.LoadFromConfigs(_settings, _roleService);
		await _registry.LoadAutoProvidersAsync(_settings, ct);
		Console.Error.WriteLine($"[Startup] model catalogs: {startup.ElapsedMilliseconds} ms");
		_registry.ExpandRoleWildcards(_roleService);
		await _registry.ProbeEndpointsAsync(ct);
		Console.Error.WriteLine($"[Startup] endpoint probes: {startup.ElapsedMilliseconds} ms");

		// Both exist before any session does, so the first toolset built already has host_command.
		// One memory for both: exact repeats are decided from it, and calibration measures with its answers.
		DecisionMemory memory = new DecisionMemory(DecisionMemory.DefaultPath);
		_hallMonitor          = new HallMonitor(_roleService, _registry, memory,
			new HallMonitorCalibration(HallMonitorCalibration.DefaultPath, memory, SendCalibrationStatus, ct));
		_hostCommands  = new HostCommands(_hallMonitor, _settings, _transport);
		_modelRequests = new ModelRequests(_transport);

		Session initial = LoadOrCreateSession();
		RegisterSession(initial);

		// HallMonitor calibrates any decision model it has not seen before, starting now; progress shows
		// in the client's calibration popup.
		_noticeSessionId = initial.Id;
		_hallMonitor.CalibrateNewModels();

		// Nothing configured at all: proactively open the client's /config picker — a fresh
		// install can do nothing until at least one model is enabled, so don't make the user
		// discover the command on their own.
		if (!_registry.HasModels)
		{
			_transport.Config(initial.Id, "{\"kind\":\"no-models\"}");
		}

		// Restore all saved sessions to the client before the first handler starts so the F10 session
		// tree shows the complete worktree history, then the resumed root, which is then activated. That marks
		// the end of the restore: Beast now knows every conversation, and shows the one it last had on screen
		// (it keeps that itself), or this root.
		Console.Error.WriteLine($"[Startup] resumed session loaded: {startup.ElapsedMilliseconds} ms");
		if (!_ephemeral)
		{
			RestoreAllSessions(initial);
		}

		initial.ReplayToTransport();
		_transport.SessionActivate(initial.Id);
		Console.Error.WriteLine($"[Startup] {_allSessions.Count} sessions restored and replayed: {startup.ElapsedMilliseconds} ms");

		// The slow-command worker is not awaited at exit: a command stuck in it must not hold the agent up.
		Task rootHandlerTask = RunRootHandlerAsync(initial, ct);
		_                    = RunSlowCommandsAsync(ct);
		await ReadInputAsync(ct);
		Watchdog.Log("[AgentOrchestrator] input stopped; waiting for the root handler");
		await rootHandlerTask;
	}

	// ---- ISessionOrchestrator ----

	public void RegisterSession(Session session)
	{
		// Both refusal checks live UNDER the lock so they cannot race the quiesce snapshot or a
		// subtree deletion sweep (which mark and remove their sets under this same lock): a
		// /finish teardown must not gain new sessions after its snapshot, and a child must not
		// slip in after its parent's tree was swept — its handler would resurrect deleted files.
		bool refused = false;
		lock (_sessionLock)
		{
			string? parentId   = GetParentId(session.Id);
			bool    parentGone = parentId != null && (!_allSessions.TryGetValue(parentId, out Session? parent) || parent.Deleted);
			if (_quiescing || parentGone)
			{
				refused = true;
			}
			else
			{
				_allSessions[session.Id] = session;
			}
		}
		if (refused)
		{
			session.MarkDeleted();
		}
		else
		{
			ClaimUndelivered(session);
		}
	}

	// Registration for the restore pass only: bypasses the parent-alive rule so an orphaned child
	// file (its parent deleted out-of-band) still restores as a standalone session.
	private void RegisterRestoredSession(Session session)
	{
		lock (_sessionLock)
		{
			_allSessions[session.Id] = session;
		}
	}

	public void UnregisterSession(string sessionId)
	{
		lock (_sessionLock)
		{
			_allSessions.Remove(sessionId);
		}
	}

	public async Task<(bool ok, string text, int responseTokens)> RunSummarizerAsync(
		Session           parent,
		string            name,
		string?           displayName,
		string            systemPrompt,
		string            userPrompt,
		List<string>      tools,
		int               maxTurns,
		CancellationToken ct)
	{
		Role? summarizer = _roleService.GetRole(ReasoningSummarizer.RoleName);
		if (summarizer == null)
		{
			return (false, $"No {ReasoningSummarizer.RoleName} role is configured.", 0);
		}

		return await StartChildAsync(parent, summarizer.ForCall(name, systemPrompt, tools, maxTurns), displayName, userPrompt, maxTurns, true, ct);
	}

	// callRole says this role was made for this one call, so no later lookup by name can stand in for it.
	private async Task<(bool ok, string text, int responseTokens)> StartChildAsync(
		Session           parent,
		Role              role,
		string?           displayName,
		string            prompt,
		int               maxWorkTurns,
		bool              callRole,
		CancellationToken ct)
	{
		string roleName = role.Name;

		(Session? subSession, string error) = CreateChild(parent, role, displayName, prompt, maxWorkTurns, callRole, string.Empty);
		if (subSession == null)
		{
			return (false, error, 0);
		}

		TaskCompletionSource<(bool ok, string text, int responseTokens)> tcs =
			new TaskCompletionSource<(bool, string, int)>(TaskCreationOptions.RunContinuationsAsynchronously);

		// The live callback that resolves this caller is registered against the session id (and follows
		// the obligation to a compaction successor via TransferCompletion).
		lock (_sessionLock)
		{
			_completions[subSession.Id] = (ok, text, tokens) =>
			{
				// TrySetResult failing means the caller was interrupted and moved on — its tool-call
				// slot was answered with "[interrupted by user]" long ago. This callback is the only
				// channel the surviving child's real completion still arrives on (the caller-facing
				// task is terminal and can never observe it), so a successful late result is handed
				// to the parent as ordinary input rather than dropped on the floor.
				if (!tcs.TrySetResult((ok, text, tokens)) && ok)
				{
					parent.DeliverLateToolResult($"{roleName} subagent", text);
				}
			};
		}

		SessionHandler handler = new SessionHandler(subSession);

		// The handler runs on the orchestrator's lifetime token, not the caller's turn scope: the
		// session must outlive the parent's turn so the user can keep talking to it after it answers.
		// The caller's ct instead governs the wait below — a parent /cancel unblocks the caller
		// immediately and interrupts the child's current work, but the child session itself survives
		// (dormant if its handler winds down) and is revived by EnsureHandler on the next message.
		using CancellationTokenRegistration cancelReg = ct.Register(() =>
		{
			subSession.Interrupt();
			tcs.TrySetCanceled(ct);
		});

		// Fire-and-forget: the handler keeps servicing the session after the terminator fires so the
		// user can continue interacting with it. The TCS resolves at the first OnComplete callback;
		// the fallback result is a no-op if OnComplete already resolved it.
		// The child keeps its own time and hands its total to the parent when it replies. While it runs, the
		// call that started it is waiting, and the child must not inherit that call's clock.
		ToolClock? callerClock = ToolClock.Current;
		ToolClock.Current      = null;
		_                      = RunChildAndCleanUpAsync();
		ToolClock.Current      = callerClock;
		using (ToolClock.Wait())
		{
			return await tcs.Task;
		}

		async Task RunChildAndCleanUpAsync()
		{
			try
			{
				await handler.RunAsync(_registry, _roleService, _settings, _transport, this, replayOnStart: false, _cancellationTokenSource.Token);
			}
			catch (OperationCanceledException)
			{
				tcs.TrySetCanceled(_cancellationTokenSource.Token);
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"[Orchestrator] Child session {subSession.Id} handler failed: {ex}");
				tcs.TrySetResult((false, ex.Message, 0));
			}
			finally
			{
				tcs.TrySetResult((false, "The subagent finished without returning a result.", 0));
			}
		}
	}

	// Builds, registers and seeds a child session under parent, ready for a handler. Null with the reason
	// when it cannot start.
	private (Session? child, string error) CreateChild(Session parent, Role role, string? displayName, string prompt, int maxWorkTurns, bool callRole, string model)
	{
		string roleName = role.Name;

		// A deleted/quiesced parent must not spawn: /finish is tearing the worktree down, or the
		// user deleted this tree — either way new work would race the teardown.
		if (parent.Deleted || _quiescing)
		{
			return (null, "The calling session is shutting down; no new subagents may start.");
		}

		if (role.Kind != RoleKind.Subagent)
		{
			return (null, $"Role '{roleName}' is not a subagent role.");
		}

		// A subagent is a conversation; a role whose models answer decisions (HallMonitor) cannot hold one.
		if (!string.Equals(role.Produces, OutputModality.Text, StringComparison.OrdinalIgnoreCase))
		{
			return (null, $"Role '{roleName}' produces {role.Produces}, not text, so it cannot run as a subagent.");
		}

		// A named model must be the one that runs: a quiet fallback to another would spend what the user did not agree to.
		long?       seed    = _registry.SeedOf(parent);
		LlmService? service = _registry.CreateService(role, model, 0, false, seed);
		if (service == null)
		{
			return (null, $"No model available for role '{roleName}'.");
		}

		if (model.Length > 0 && !string.Equals(service.Model.ConfigId, model, StringComparison.OrdinalIgnoreCase))
		{
			return (null, $"Model '{model}' cannot run this: it is off, unreachable, or not one the {roleName} role takes. Call list_models, and request_model for one that is off.");
		}

		// Its protocol has no seed to pass on, so this part of the run can differ.
		if (seed.HasValue && !service.Seeded)
		{
			string unseeded = $"This run is seeded, but {roleName} is using {service.Model.Config.Name}, whose protocol has no seed. Runs can differ from here.";
			_transport.Status(parent.Id, unseeded);
			parent.QueryLog.Note(unseeded);
		}

		// No caller-supplied name: build one from the first line of the prompt.
		if (displayName == null)
		{
			int    nl   = prompt.IndexOf('\n');
			string head = (nl >= 0 ? prompt.Substring(0, nl) : prompt).Trim();
			if (head.Length > 60)
			{
				head = head.Substring(0, 60);
			}

			displayName = head.Length > 0 ? $"{role.Name} {head}" : role.Name;
		}

		// Allocate child ID and persist the parent counter so it survives a reload.
		string childId = parent.AllocateChildId();
		if (!parent.Ephemeral)
		{
			SessionService.Save(parent.Data);
		}

		string seededPrompt = prompt;

		// The caller may pick the budget (assign_work effort); otherwise the role's own max_turns applies.
		// A budgeted child is told its limit up front so it can pace itself before the warnings arrive.
		int turnBudget = maxWorkTurns > 0 ? maxWorkTurns : role.MaxTurns;
		if (turnBudget > 0)
		{
			seededPrompt = $"{seededPrompt}\n\n{Nudges.BudgetNotice(turnBudget)}";
		}

		// The reply obligation is written onto the session itself so it survives save/load and can
		// travel to a compaction successor: the child knows which tool answers the caller. It carries
		// no output budget — the child answers at whatever size the work warrants, and the caller
		// compacts if that no longer fits.
		BeastSession subData = new BeastSession(childId, displayName, service.Model.ConfigId, role.Name,
			role.TerminatorName, new List<CanonicalMessage>(), null, 0m, 0, 0, 0, parent.Ephemeral);
		subData.ConferredSeed = seed;
		Session subSession    = new Session(subData, role.SystemPrompt, _transport, true);
		if (callRole)
		{
			subSession.SetCallRole(role);
		}
		// Claim the session before registering it so no Deliver can slip in and start a second,
		// generic handler ahead of the configured one below.
		subSession.TryAttachHandler();
		subSession.UpdateModel(service.Model);
		subSession.AnnounceToClient();
		parent.AddChild(subSession);
		RegisterSession(subSession);
		subSession.AddUserMessage(seededPrompt);

		// The work-turn budget rides on the session with the rest of the reply obligation.
		subSession.SetMaxWorkTurns(turnBudget);
		return (subSession, string.Empty);
	}

	// ---- Delegated work (mailboxes) ----

	// Reports that finished while no session was holding the mailbox waiting on them: the moment between a
	// compacting session letting go of its mailbox and its successor registering. Keyed by the delegate.
	// Guarded by _sessionLock.
	private readonly Dictionary<string, (bool Ok, string Text, int Tokens)> _undelivered = new Dictionary<string, (bool Ok, string Text, int Tokens)>(StringComparer.Ordinal);

	public (bool ok, string text) StartDelegate(Session parent, string roleName, string name, string prompt, int maxWorkTurns)
	{
		(bool ok, string text) started;
		Mailbox? open = parent.Mailbox;
		Role?    role = _roleService.GetRole(roleName);
		if (open != null)
		{
			started = (false, open.Delivered
				? $"{open.Name}'s report is waiting for you: call collect_report before handing out more work."
				: $"{open.Name} is still working on what you gave it, and only one piece of work can be out at a time. End your turn and wait for its report, or call continue_work if it has stopped.");
		}
		else if (role == null)
		{
			started = (false, $"Unknown role '{roleName}'.");
		}
		else
		{
			(Session? child, string error) = CreateChild(parent, role, $"{role.Name} {name}", prompt, maxWorkTurns, false, string.Empty);
			if (child == null)
			{
				started = (false, error);
			}
			else
			{
				// Opened before the child runs, so its report always finds the mailbox waiting.
				parent.OpenMailbox(child.Id, child.DisplayName);
				if (!parent.Ephemeral)
				{
					SessionService.Save(parent.Data);
				}

				RunDelegate(child);
				NameRoot(parent, prompt);

				started = (true, child.DisplayName);
			}
		}
		return started;
	}

	// Starts a task under parent: a child of the client's task role in the same folder, which reports into a task slot of its
	// own. Any number can be out at once, beside the mailbox. ok false with the reason when it could not start; otherwise text
	// is the task's name.
	public (bool ok, string text) StartTask(Session parent, string name, string prompt, string model)
	{
		(bool ok, string text) started;
		Role? role = _roleService.TaskRole.Length > 0 ? _roleService.GetRole(_roleService.TaskRole) : null;
		if (role == null)
		{
			started = (false, $"No task role '{_roleService.TaskRole}' is configured, so tasks cannot start.");
		}
		else
		{
			(Session? child, string error) = CreateChild(parent, role, name, prompt, 0, false, model);
			if (child == null)
			{
				started = (false, error);
			}
			else
			{
				// Opened before the child runs, so its report always finds the slot waiting.
				parent.OpenTask(child.Id, child.DisplayName);
				if (!parent.Ephemeral)
				{
					SessionService.Save(parent.Data);
				}

				RunDelegate(child);
				started = (true, child.DisplayName);
			}
		}
		return started;
	}

	// ---- Models the assistant may look up and ask for ----

	public string ListModels(string filter)
	{
		return ModelDirectory.List(ModelDirectory.Entries(_settings.Settings, _registry), filter.Trim());
	}

	public string ModelDetails(string model)
	{
		(ModelEntry? entry, string error) = ModelDirectory.Find(ModelDirectory.Entries(_settings.Settings, _registry), model.Trim());
		string details                    = error;
		if (entry != null)
		{
			List<string> roles = new List<string>();
			foreach (Role role in _roleService.Roles.Values)
			{
				if (ContainsIgnoreCase(role.Models, entry.Id))
				{
					roles.Add(role.Name);
				}
			}

			details = ModelDirectory.Details(entry, roles);
		}

		return details;
	}

	// Asks the user to turn a model on, and on a yes queues the settings change like the models page's: the model joins the
	// roles that take every model, after the ones they use first, from the reload on.
	public async Task<string> RequestModelAsync(Session session, string model, string reason, string estimate, CancellationToken ct)
	{
		(ModelEntry? entry, string error) = ModelDirectory.Find(ModelDirectory.Entries(_settings.Settings, _registry), model.Trim());
		AutoProviderConfig? endpoint      = entry != null ? FindAutoEndpoint(entry.BaseUrl) : null;
		string              result        = error;
		if (entry != null && entry.Enabled)
		{
			result = $"{entry.Id} is already on.";
		}
		else if (entry != null && (entry.Manual || endpoint == null))
		{
			result = $"{entry.Id} is in a hand-written provider: ask the user to turn it on in settings.json.";
		}
		else if (entry != null && (_modelRequests == null || !await _modelRequests.AskAsync(session.Id, entry, reason.Trim(), estimate.Trim(), ct)))
		{
			result = $"The user said no to {entry.Id}. Do not ask for it again for this job.";
		}
		else if (entry != null && endpoint != null)
		{
			// A copy of the endpoint's settings, so the live ones change only through the apply.
			ConfigApplyPayload apply = JsonSerializer.Deserialize(JsonSerializer.Serialize(new ConfigApplyPayload { BaseUrl = endpoint.BaseUrl, ApiKey = endpoint.ApiKey, Models = endpoint.Models },
				BeastJson.Compact.ConfigApplyPayload), BeastJson.Compact.ConfigApplyPayload)!;
			AutoModelConfig? configured = null;
			foreach (AutoModelConfig candidate in apply.Models)
			{
				configured = string.Equals(candidate.Id, entry.Id, StringComparison.OrdinalIgnoreCase) ? candidate : configured;
			}

			if (configured != null)
			{
				configured.Enabled = true;
			}
			else
			{
				apply.Models.Add(new AutoModelConfig { Id = entry.Id, Enabled = true });
			}

			apply.AddLast = true;
			_slowCommands.Writer.TryWrite((session.Id, $"/config-apply {JsonSerializer.Serialize(apply, BeastJson.Compact.ConfigApplyPayload)}"));
			result = $"The user turned {entry.Id} on. It is ready in a few seconds, after the settings reload. To run a job on it, give start_task model \"{entry.Id}\".";
		}

		return result;
	}

	// The set_role_models tool: puts these models first in a role's order, in the order given, and keeps the rest of its list
	// after them as fallbacks. Each must be on and make what the role makes. The role a chat runs as is the user's to choose,
	// so it is refused.
	public string SetRoleModels(Session session, string roleName, List<string> models)
	{
		Session root = session;
		for (Session? up = FindParent(root); up != null; up = FindParent(up))
		{
			root = up;
		}

		Role?            role    = _roleService.GetRole(roleName.Trim());
		List<ModelEntry> entries = ModelDirectory.Entries(_settings.Settings, _registry);
		List<string>     first   = new List<string>();
		string           error   = string.Empty;
		if (role == null || !RoleService.IsListed(role))
		{
			List<string> names = new List<string>();
			foreach (Role listed in _roleService.Roles.Values)
			{
				if (RoleService.IsListed(listed) && !string.Equals(listed.Name, root.Role, StringComparison.OrdinalIgnoreCase))
				{
					names.Add(listed.Name);
				}
			}

			error = $"Error: no role \"{roleName}\" to set. The roles: {string.Join(", ", names)}.";
		}
		else if (string.Equals(role.Name, root.Role, StringComparison.OrdinalIgnoreCase))
		{
			error = $"Error: {role.Name} is the role this chat runs as, and the user picks its model.";
		}
		else if (models.Count == 0)
		{
			error = "Error: name at least one model.";
		}

		for (int i = 0; i < models.Count && error.Length == 0; i++)
		{
			(ModelEntry? entry, string notFound) = ModelDirectory.Find(entries, models[i].Trim());
			error = entry == null ? notFound
				: !entry.Enabled ? $"Error: {entry.Id} is off. Ask for it with request_model first."
				: !OutputModality.Produces(entry.Outputs, role!.Produces) ? $"Error: {entry.Id} does not make {role.Produces}, which {role.Name} makes."
				: string.Empty;
			if (entry != null && !ContainsIgnoreCase(first, entry.Id))
			{
				first.Add(entry.Id);
			}
		}

		string result = error;
		if (error.Length == 0)
		{
			ConfigRoleApplyPayload apply = new ConfigRoleApplyPayload { Role = role!.Name, Models = new List<string>(first) };
			foreach (string kept in role.Models)
			{
				if (!ContainsIgnoreCase(apply.Models, kept))
				{
					apply.Models.Add(kept);
				}
			}

			_slowCommands.Writer.TryWrite((session.Id, $"/config-role-apply {JsonSerializer.Serialize(apply, BeastJson.Compact.ConfigRoleApplyPayload)}"));
			result = $"{role.Name} now tries {string.Join(", then ", apply.Models)}, from the settings reload in a few seconds on.";
		}

		return result;
	}

	// A task the client starts, not a chat: a child of the task role under the newest root, which no chat waits on. Its end
	// reaches only the client, as a task-report frame; the root's conversation is not told. Not resumed after a restart.
	public (bool ok, string text) StartClientTask(string name, string prompt)
	{
		(bool ok, string text) started;
		Session? root = CurrentRoot(LiveSessions());
		Role?    role = _roleService.TaskRole.Length > 0 ? _roleService.GetRole(_roleService.TaskRole) : null;
		if (role == null || root == null || name.Length == 0 || prompt.Length == 0)
		{
			started = (false, role == null ? $"No task role '{_roleService.TaskRole}' is configured, so tasks cannot start."
				: root == null ? "There is no conversation to start the task under."
				: "A client task needs a name and a request: /client-task <name>, then the request on the next lines.");
		}
		else
		{
			(Session? child, string error) = CreateChild(root, role, name, prompt, 0, false, string.Empty);
			if (child == null)
			{
				started = (false, error);
			}
			else
			{
				string childId = child.Id;
				lock (_sessionLock)
				{
					_completions[childId] = (success, report, tokens) => SendTaskReport(root, childId, success, report);
				}

				RunDelegate(child);
				started = (true, child.DisplayName);
			}
		}
		return started;
	}

	// Runs a delegate's handler for the life of the agent. Its terminator reaches the parent through
	// CompleteSession and the mailbox, never through this call.
	private void RunDelegate(Session child)
	{
		SessionHandler handler = new SessionHandler(child);

		// The delegate keeps its own time; it must not inherit the clock of the call that started it.
		ToolClock? callerClock = ToolClock.Current;
		ToolClock.Current      = null;
		_                      = RunDelegateAsync();
		ToolClock.Current      = callerClock;

		async Task RunDelegateAsync()
		{
			try
			{
				await handler.RunAsync(_registry, _roleService, _settings, _transport, this, replayOnStart: false, _cancellationTokenSource.Token);
			}
			catch (OperationCanceledException)
			{
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"[Orchestrator] Delegate session {child.Id} handler failed: {ex}");
			}
		}
	}

	public (bool ok, string text) ContinueDelegate(Session parent, string message)
	{
		(bool ok, string text) result;
		Mailbox? mailbox = parent.Mailbox;
		Session? child   = mailbox != null ? Registered(mailbox.ChildId) : null;
		if (mailbox == null)
		{
			result = (false, "No work is out, so there is nothing to continue.");
		}
		else if (mailbox.Delivered)
		{
			result = (false, $"{mailbox.Name} has already reported: call collect_report to read it.");
		}
		else if (child == null || child.Deleted)
		{
			// Nothing will ever report, so the mailbox gets a failure the parent can read and move past.
			DeliverMail(mailbox.ChildId, false, $"{mailbox.Name} no longer exists, so its work did not finish.", 0);
			result = (false, $"{mailbox.Name} no longer exists. Its mailbox now says so: call collect_report.");
		}
		else
		{
			WakeDelegate(child, parent, message);
			result = (true, message.Length > 0 ? $"Your message was given to {mailbox.Name}, which is working again." : $"{mailbox.Name} is working again.");
		}
		return result;
	}

	// Gets a delegate moving again, whatever stopped it: a pause, a /cancel, a failure it was parked on, or a
	// restart. One already working, or waiting on work of its own, is only unpaused.
	private void WakeDelegate(Session child, Session parent, string message)
	{
		child.UnpauseSelf();
		if (message.Length > 0)
		{
			child.AddUserMessage($"[Beast: message from {parent.DisplayName}]\n{message}");
		}
		else if (child.IsBusy || child.HasPending || child.MailboxWaiting || SessionProcesses.HasRunningJobs(child.Id))
		{
		}
		else if (child.CanSend)
		{
			child.Resume();
		}
		else
		{
			child.AddUserMessage(Nudges.ContinueTask(child.TerminatorName));
		}

		EnsureHandler(child);
	}

	private Session? Registered(string sessionId)
	{
		Session? session;
		lock (_sessionLock)
		{
			_allSessions.TryGetValue(sessionId, out session);
		}
		return session;
	}

	// Files a delegate's or a task's report with the session waiting on it and wakes that session to collect it.
	private void DeliverMail(string childId, bool ok, string text, int tokens)
	{
		Session? holder = null;
		lock (_sessionLock)
		{
			foreach (Session s in _allSessions.Values)
			{
				Mailbox? mailbox = s.Mailbox;
				if ((mailbox != null && !mailbox.Delivered && mailbox.ChildId == childId) || WaitsOnTask(s, childId))
				{
					holder = s;
					break;
				}
			}

			if (holder == null)
			{
				_undelivered[childId] = (ok, text, tokens);
			}
		}

		if (holder != null)
		{
			FillAndNotify(holder, childId, ok, text, tokens);
		}
	}

	private void FillAndNotify(Session holder, string childId, bool ok, string text, int tokens)
	{
		string? task = WaitsOnTask(holder, childId) ? holder.FillTask(childId, ok, text, tokens) : null;
		if (task != null || holder.FillMailbox(childId, ok, text, tokens))
		{
			string name = task ?? holder.Mailbox?.Name ?? childId;
			holder.QueryLog.Note($"[mailbox] report from {name} delivered");
			holder.AddUserMessage(task != null ? Session.TaskNotice(name) : Session.MailNotice(name));
			if (!holder.Ephemeral && !holder.Deleted)
			{
				SessionService.Save(holder.Data);
			}

			if (task != null)
			{
				SendTaskReport(holder, childId, ok, text);
			}

			EnsureHandler(holder);
		}
	}

	// The client's "<taskId>|/stop-task": ends a task for good. The task and every session under it stop, their processes are
	// killed, and the task's parent gets a failed report saying the user stopped it. A session that is not an open task is
	// told so and left alone.
	private void StopTask(string taskId)
	{
		Session?      task    = Registered(taskId);
		List<Session> tree    = new List<Session>();
		bool          waiting = false;
		lock (_sessionLock)
		{
			foreach (Session s in _allSessions.Values)
			{
				waiting = waiting || WaitsOnTask(s, taskId);
				if (s.Id == taskId || s.Id.StartsWith($"{taskId}_", StringComparison.Ordinal))
				{
					tree.Add(s);
				}
			}
		}

		if (task != null && waiting)
		{
			foreach (Session s in tree)
			{
				s.Interrupt();
				SessionProcesses.KillAll(s.Id);
			}

			task.ClearReplyObligation();
			task.SetTerminationStatus(SessionStatus.Failure);
			if (!task.Ephemeral)
			{
				SessionService.Save(task.Data);
			}

			DeliverMail(taskId, false, $"The user stopped the task {task.DisplayName} before it finished.", 0);
		}
		else
		{
			_transport.Error(taskId, "This is not a task that is still working, so there is nothing to stop.");
		}
	}

	private static bool WaitsOnTask(Session holder, string childId)
	{
		bool waits = false;
		foreach (Mailbox task in holder.Tasks)
		{
			waits = waits || (!task.Delivered && task.ChildId == childId);
		}
		return waits;
	}

	// Tells the client a task finished, with the one line it shows for it: the report's summary line, else its first line.
	private void SendTaskReport(Session holder, string childId, bool ok, string text)
	{
		string line      = text.TrimStart();
		line             = line.StartsWith(MechanicalCompaction.SummaryPrefix, StringComparison.Ordinal) ? line.Substring(MechanicalCompaction.SummaryPrefix.Length) : line;
		int newline      = line.IndexOf('\n');
		line             = (newline >= 0 ? line.Substring(0, newline) : line).Trim();
		JsonObject frame = new JsonObject
		{
			["kind"]      = "task-report",
			["sessionId"] = childId,
			["parentId"]  = holder.Id,
			["success"]   = ok,
			["attention"] = ToolFactory.ReportAttention(text),
			["headline"]  = line.Length > MechanicalCompaction.kMaxSummaryChars ? line.Substring(0, MechanicalCompaction.kMaxSummaryChars) : line
		};
		_transport.Config(holder.Id, frame.ToJsonString());
	}

	// A report that finished while nobody held its mailbox or task slot goes to the session that just took it on.
	private void ClaimUndelivered(Session session)
	{
		List<string> waiting = new List<string>();
		Mailbox?     mailbox = session.Mailbox;
		if (mailbox != null && !mailbox.Delivered)
		{
			waiting.Add(mailbox.ChildId);
		}

		foreach (Mailbox task in session.Tasks)
		{
			if (!task.Delivered)
			{
				waiting.Add(task.ChildId);
			}
		}

		foreach (string childId in waiting)
		{
			bool found;
			(bool Ok, string Text, int Tokens) report;
			lock (_sessionLock)
			{
				found = _undelivered.TryGetValue(childId, out report);
				_undelivered.Remove(childId);
			}

			if (found)
			{
				FillAndNotify(session, childId, report.Ok, report.Text, report.Tokens);
			}
		}
	}

	// Names a root from its conversation at its first piece of work (its first tool calls, or the first work it hands
	// out); until then it is just its role. Runs beside the work, once per root, and not for unattended runs.
	public void NameRoot(Session root, string work)
	{
		bool start = false;
		lock (_naming)
		{
			start = !root.IsSubagent && root.AwaitsName && !_unattended && _naming.Add(root.Id);
		}

		if (start)
		{
			_ = NameRootAsync(root, work);
		}
	}

	// A failure leaves the role name in place.
	private async Task NameRootAsync(Session root, string task)
	{
		try
		{
			string system                 = "You name conversations. Reply with only a short snake_case name of two to four words for what this conversation is working toward, such as gpu_kernel_latency. No other text.";
			string user                   = $"The conversation's first message:\n{Clip(root.FirstUserText(), 2000)}\n\nIts first piece of work:\n{Clip(task, 2000)}";
			(bool ok, string text, int _) = await RunSummarizerAsync(root, "Namer", "Summarizer naming", system, user, new List<string>(), 1, _cancellationTokenSource.Token);
			string name                   = SnakeName(text);
			if (ok && name.Length > 0 && root.AwaitsName)
			{
				root.Rename($"{root.Role} {name}");
				if (!root.Ephemeral)
				{
					SessionService.Save(root.Data);
				}
			}
		}
		catch (OperationCanceledException)
		{
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine($"[Orchestrator] Naming session {root.Id} failed: {ex.Message}");
		}
	}

	private static string Clip(string text, int max)
	{
		return text.Length > max ? text.Substring(0, max) : text;
	}

	// A short snake_case name: lower-case letters and digits joined by single underscores, at most 40
	// characters. Empty when the text has none.
	public static string SnakeName(string text)
	{
		System.Text.StringBuilder name = new System.Text.StringBuilder();
		bool                      gap  = false;
		foreach (char c in text.Trim())
		{
			if (char.IsAsciiLetterOrDigit(c))
			{
				if (gap && name.Length > 0)
				{
					name.Append('_');
				}

				name.Append(char.ToLowerInvariant(c));
				gap = false;
			}
			else
			{
				gap = true;
			}

			if (name.Length >= 40)
			{
				break;
			}
		}
		return name.ToString().TrimEnd('_');
	}

	// Routes a message to the session identified by sessionId. Every registered session normally
	// has a servicing handler already; EnsureHandler here is a self-healing backstop for the one
	// way a handler can die early (an unhandled failure) — the next message restarts it instead of
	// queuing forever.
	public void Deliver(string sessionId, string content)
	{
		Session? session;
		lock (_sessionLock)
		{
			_allSessions.TryGetValue(sessionId, out session);
		}

		if (session != null)
		{
			session.Deliver(sessionId, content);
			EnsureHandler(session);
		}
	}

	// Starts the servicing handler for a session when none is attached; a no-op otherwise. Called
	// eagerly wherever a session comes into existence without its own configured handler (restored
	// from disk, compaction predecessor) and as a backstop from Deliver. Runs on the orchestrator's
	// lifetime token. Everything the handler needs is reconstituted from the session itself: the
	// budgets ride on BeastSession, the parent resolves from the session id, and a completion
	// callback exists only if a live caller registered one.
	public void EnsureHandler(Session session)
	{
		if (!session.TryAttachHandler())
		{
			return;
		}

		SessionHandler handler = new SessionHandler(session);
		_                      = RunRevivedAsync();

		async Task RunRevivedAsync()
		{
			try
			{
				await _clientReady.Task.WaitAsync(_cancellationTokenSource.Token);
				await handler.RunAsync(_registry, _roleService, _settings, _transport, this, replayOnStart: false, _cancellationTokenSource.Token);
			}
			catch (OperationCanceledException)
			{
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"[Orchestrator] Revived session {session.Id} handler failed: {ex}");
			}
		}
	}

	// Set while /finish is quiescing so no new session can register underneath the teardown; a
	// registration attempted during the window is refused and marked deleted immediately.
	private volatile bool _quiescing;

	// Marks every registered session deleted (stopping its handler and blocking further saves),
	// unregisters it, fails any caller still waiting on one, and then WAITS for the handlers to
	// actually unwind — signalling alone is not quiescence: a handler mid-tool could still write
	// after a premature cleanliness check. Returns false when a handler failed to stop in time.
	private async Task<bool> QuiesceAllSessionsAsync(string reason, CancellationToken ct)
	{
		// Flag and snapshot under one lock hold: a concurrent registration either lands before
		// the snapshot (and is quiesced with the rest) or sees the flag and is refused.
		List<Session> live;
		lock (_sessionLock)
		{
			_quiescing = true;
			live       = new List<Session>(_allSessions.Values);
		}
		foreach (Session s in live)
		{
			s.MarkDeleted();
			UnregisterSession(s.Id);
			CompleteSession(s.Id, false, reason, 0);
		}

		// Handlers detach in their finally; tool kills are prompt, so a healthy handler unwinds in
		// well under this bound. A stuck one fails the quiesce rather than being written off.
		DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(10);
		for (; ; )
		{
			bool anyAttached = false;
			foreach (Session s in live)
			{
				if (s.HasAttachedHandler)
				{
					anyAttached = true;
					break;
				}
			}
			if (!anyAttached)
			{
				return true;
			}

			if (DateTimeOffset.UtcNow >= deadline)
			{
				return false;
			}

			await Task.Delay(100, ct);
		}
	}

	// Starts a fresh root session when the last one was deleted: the client's contract is that the
	// agent supplies the replacement and names it. Announce it, then ask for it to be shown —
	// whatever else the client still holds (the user's other sessions, orphaned children the restore
	// pass revived) is the client's own business and is left alone.
	private void StartReplacementRoot()
	{
		Session replacement = CreateFreshRootSession(string.Empty, _ephemeral);
		RegisterSession(replacement);
		replacement.AnnounceToClient();
		_transport.SessionActivate(replacement.Id);
		EnsureHandler(replacement);
	}

	// True when any registered session is a root (no parent suffix in its id).
	private bool AnyRootRegistered()
	{
		lock (_sessionLock)
		{
			foreach (string id in _allSessions.Keys)
			{
				if (!id.Contains('_'))
				{
					return true;
				}
			}
		}
		return false;
	}

	// Resolves the registered parent Session for a child id ("parentId_N"), or null for roots and
	// parents that are no longer registered.
	public Session? FindParent(Session session)
	{
		string?  parentId = GetParentId(session.Id);
		Session? parent   = null;
		if (parentId != null)
		{
			lock (_sessionLock)
			{
				_allSessions.TryGetValue(parentId, out parent);
			}
		}
		return parent;
	}

	// Moves a waiting caller's callback to the compaction successor that inherited the obligation, and
	// points the mailbox waiting on the compacted delegate at its successor.
	public void TransferCompletion(string fromSessionId, string toSessionId)
	{
		List<Session> holders = new List<Session>();
		lock (_sessionLock)
		{
			if (_completions.TryGetValue(fromSessionId, out Action<bool, string, int>? callback))
			{
				_completions.Remove(fromSessionId);
				_completions[toSessionId] = callback;
			}

			foreach (Session s in _allSessions.Values)
			{
				bool mailbox = s.RetargetMailbox(fromSessionId, toSessionId);
				if (s.RetargetTask(fromSessionId, toSessionId) || mailbox)
				{
					holders.Add(s);
				}
			}
		}

		foreach (Session holder in holders)
		{
			if (!holder.Ephemeral && !holder.Deleted)
			{
				SessionService.Save(holder.Data);
			}
		}
	}

	// Fires and clears the callback waiting on this session, if any; otherwise files its reply in the
	// mailbox waiting on it, if any. A no-op for sessions nobody is waiting on (roots, sessions that
	// already answered).
	public void CompleteSession(string sessionId, bool ok, string text, int responseTokens)
	{
		Action<bool, string, int>? callback;
		lock (_sessionLock)
		{
			if (_completions.TryGetValue(sessionId, out callback))
			{
				_completions.Remove(sessionId);
			}
		}

		if (callback != null)
		{
			callback.Invoke(ok, text, responseTokens);
		}
		else
		{
			DeliverMail(sessionId, ok, text, responseTokens);
		}
	}

	// ---- Root session loop ----

	// Drives one root session chain until cancelled. Compaction successors are created and
	// registered by the SessionHandler itself; the handler simply advances along the chain.
	private async Task RunRootHandlerAsync(Session initial, CancellationToken ct)
	{
		// A report delivered during the restore may already have started its handler (EnsureHandler); one
		// session never gets two.
		SessionHandler handler = new SessionHandler(initial);
		if (initial.TryAttachHandler())
		{
			await _clientReady.Task.WaitAsync(ct);
			await handler.RunAsync(_registry, _roleService, _settings, _transport, this, replayOnStart: false, ct);
		}
	}

	// ---- Session initialization ----

	private Session LoadOrCreateSession()
	{
		if (!_ephemeral)
		{
			BeastSession? last = FindLastRootSession();
			if (last != null)
			{
				_transport.Status(last.Id, "Resumed session: " + last.DisplayName);
				return new Session(last, string.Empty, _transport, false);
			}
		}

		return CreateFreshRootSession(string.Empty, _ephemeral);
	}

	private Session CreateFreshRootSession(string roleName, bool ephemeral)
	{
		if (string.IsNullOrEmpty(roleName))
		{
			foreach (Role r in _roleService.Roles.Values)
			{
				roleName = r.Name;
				break;
			}
		}
		Role?        role         = _roleService.GetRole(roleName);
		string       systemPrompt = role?.SystemPrompt ?? string.Empty;
		LlmModel?    model        = role != null ? _registry.GetModelForRole(role, string.Empty, 0) : null;
		string       modelId      = model?.ConfigId ?? string.Empty;
		BeastSession fresh        = new BeastSession(SessionService.AllocateRootId(), string.Empty, modelId, roleName,
			string.Empty, new List<CanonicalMessage>(), null, 0m, 0, 0, 0, ephemeral);
		return new Session(fresh, systemPrompt, _transport, false);
	}

	// Returns the most recently created root session from disk, or null if none exists.
	private static BeastSession? FindLastRootSession()
	{
		List<SessionService.SessionFileInfo> all  = SessionService.LoadAll();
		BeastSession?                        best = null;
		long bestOrder = -1;

		foreach (SessionService.SessionFileInfo info in all)
		{
			if (info.Session.Id.Contains('_'))
			{
				continue;
			}

			if (info.CreationOrder > bestOrder)
			{
				bestOrder = info.CreationOrder;
				best      = info.Session;
			}
		}

		return best;
	}

	// Restores all saved sessions in the worktree to the client. Called once at startup, before
	// the first handler starts. The resumed root is announced last (DFS, root replayed last) so
	// SessionHandler.RunAsync's own replay makes it the client's active view.
	private void RestoreAllSessions(Session root)
	{
		List<SessionService.SessionFileInfo> allSessions = SessionService.LoadAll();
		if (allSessions.Count == 0)
		{
			return;
		}

		Dictionary<string, List<SessionService.SessionFileInfo>> childrenMap =
			new Dictionary<string, List<SessionService.SessionFileInfo>>(StringComparer.Ordinal);
		HashSet<string> hasParent = new HashSet<string>(StringComparer.Ordinal);

		foreach (SessionService.SessionFileInfo info in allSessions)
		{
			string? parentId = GetParentId(info.Session.Id);
			if (parentId != null)
			{
				bool parentExists = false;
				foreach (SessionService.SessionFileInfo s in allSessions)
				{
					if (string.Equals(s.Session.Id, parentId, StringComparison.Ordinal))
					{
						parentExists = true;
						break;
					}
				}
				if (parentExists)
				{
					if (!childrenMap.TryGetValue(parentId, out List<SessionService.SessionFileInfo>? kids))
					{
						kids                  = new List<SessionService.SessionFileInfo>();
						childrenMap[parentId] = kids;
					}
					kids.Add(info);
					hasParent.Add(info.Session.Id);
				}
			}
		}

		foreach (KeyValuePair<string, List<SessionService.SessionFileInfo>> kvp in childrenMap)
		{
			kvp.Value.Sort((a, b) => b.CreationOrder.CompareTo(a.CreationOrder));
		}

		List<SessionService.SessionFileInfo> roots = new List<SessionService.SessionFileInfo>();
		foreach (SessionService.SessionFileInfo s in allSessions)
		{
			if (!hasParent.Contains(s.Session.Id))
			{
				roots.Add(s);
			}
		}
		roots.Sort((a, b) => b.CreationOrder.CompareTo(a.CreationOrder));

		SessionService.SessionFileInfo? resumedRoot = null;
		foreach (SessionService.SessionFileInfo r in roots)
		{
			if (string.Equals(r.Session.Id, root.Id, StringComparison.Ordinal))
			{
				resumedRoot = r;
				break;
			}
		}
		if (resumedRoot != null)
		{
			roots.Remove(resumedRoot);
		}

		List<SessionService.SessionFileInfo> ordered = new List<SessionService.SessionFileInfo>();
		foreach (SessionService.SessionFileInfo rootInfo in roots)
		{
			DfsAddToOrdered(rootInfo, childrenMap, ordered);
		}

		if (resumedRoot != null)
		{
			DfsAddToOrdered(resumedRoot, childrenMap, ordered);
		}

		// The delegates a saved mailbox is still waiting on: their parent is, across the restart.
		HashSet<string> delegated = new HashSet<string>(StringComparer.Ordinal);
		foreach (SessionService.SessionFileInfo info in allSessions)
		{
			Mailbox? mailbox = info.Session.Mailbox;
			if (mailbox != null && !mailbox.Delivered)
			{
				delegated.Add(mailbox.ChildId);
			}

			foreach (Mailbox task in info.Session.Tasks ?? new List<Mailbox>())
			{
				if (!task.Delivered)
				{
					delegated.Add(task.ChildId);
				}
			}
		}

		foreach (SessionService.SessionFileInfo info in ordered)
		{
			// The resumed root already has a live, registered Session; its handler replays it.
			// Building a second wrapper for it here would shadow the live one in the registry.
			if (string.Equals(info.Session.Id, root.Id, StringComparison.Ordinal))
			{
				continue;
			}

			Session session   = new Session(info.Session, string.Empty, _transport, info.Session.Id.Contains('_'));
			bool    continues = delegated.Contains(session.Id) && session.OwesReply;

			// A caller started with assign_work or review_work waits through its mailbox, which survives
			// the restart, so that delegate keeps its obligation and carries on below. Any other caller
			// cannot be waiting across a process restart; without a caller the reply obligation is
			// meaningless and would only steer a revived session toward answering into the void. A
			// session unloaded before it delivered its reply is marked Incomplete first, so the tree
			// shows its work was cut short rather than blending it in with ordinary conversations.
			if (!continues)
			{
				if (session.OwesReply && session.Status == SessionStatus.Ongoing)
				{
					session.SetTerminationStatus(SessionStatus.Incomplete);
				}

				session.ClearReplyObligation();
			}

			session.AnnounceToClient();
			session.SendStats();
			session.ReplayToTransport();

			// Park the session until real user input arrives: an interrupted save can end with
			// dangling tool calls, and a fleet of restored sessions must not start running turns
			// (and spending tokens) on their own at startup. A delegate still owed is the exception.
			if (!continues)
			{
				session.MarkInterrupted();
			}

			// Every session that exists is serviced: register it and start its handler immediately.
			// The handler sits in the idle wait until the user talks to it. The restore-only
			// registration skips the parent-alive rule so orphaned child files still come back.
			// Linked under its parent, so a pause or a resume walking the tree reaches it.
			RegisterRestoredSession(session);
			FindParent(session)?.AddChild(session);
			EnsureHandler(session);
		}

		ResumeMailboxes();
	}

	// After a restart, the work saved mailboxes and task slots are waiting on carries on, and a report that came in but was
	// never announced is announced. A delegate that did not come back is reported as such.
	private void ResumeMailboxes()
	{
		List<Session> holders = new List<Session>();
		lock (_sessionLock)
		{
			foreach (Session s in _allSessions.Values)
			{
				holders.Add(s);
			}
		}

		foreach (Session holder in holders)
		{
			Mailbox? mailbox = holder.Mailbox;
			if (mailbox != null)
			{
				ResumeSlot(holder, mailbox, Session.MailNotice(mailbox.Name));
			}

			foreach (Mailbox task in holder.Tasks)
			{
				ResumeSlot(holder, task, Session.TaskNotice(task.Name));
			}
		}
	}

	private void ResumeSlot(Session holder, Mailbox slot, string notice)
	{
		Session? child = Registered(slot.ChildId);
		if (slot.Delivered)
		{
			if (!holder.HasUserText(notice))
			{
				holder.AddUserMessage(notice);
			}
		}
		else if (child == null || !child.OwesReply)
		{
			DeliverMail(slot.ChildId, false, $"{slot.Name} did not come back after a restart, so its work did not finish.", 0);
		}
		else
		{
			WakeDelegate(child, holder, string.Empty);
		}
	}

	private static void DfsAddToOrdered(
		SessionService.SessionFileInfo node,
		Dictionary<string, List<SessionService.SessionFileInfo>> childrenMap,
		List<SessionService.SessionFileInfo>                     ordered)
	{
		ordered.Add(node);
		if (childrenMap.TryGetValue(node.Session.Id, out List<SessionService.SessionFileInfo>? children))
		{
			foreach (SessionService.SessionFileInfo child in children)
			{
				DfsAddToOrdered(child, childrenMap, ordered);
			}
		}
	}

	private static string? GetParentId(string id)
	{
		int last = id.LastIndexOf('_');
		if (last < 0)
		{
			return null;
		}

		string suffix = id.Substring(last + 1);
		if (!int.TryParse(suffix, out _))
		{
			return null;
		}

		return id.Substring(0, last);
	}

	// ---- Input routing ----

	// Public so the client can build its own send-allowlist from it instead of maintaining a
	// parallel copy: a global command added here but forgotten there is refused inside the client
	// and never reaches the agent, which presents as a silent hang.
	public static readonly HashSet<string> GlobalCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
	{
		"quit", "finish", "reload", "help", "delete-session", "rename-session", "test", "clear", "force-model", "force-seed", "unattended", "client-ready",
		"config-endpoints", "config-catalog", "config-apply", "config-test", "config-search-apply", "config-endpoint-move", "config-hallmonitor",
		"config-roles", "config-role-apply", "client-task"
	};

	private static bool IsGlobalCommand(string text)
	{
		// Caller guarantees text starts with '/'.
		string trimmed  = text.Substring(1).Trim();
		int    spaceIdx = trimmed.IndexOf(' ');
		string verb     = spaceIdx >= 0 ? trimmed.Substring(0, spaceIdx) : trimmed;
		return GlobalCommands.Contains(verb);
	}

	// The global commands that can take long (catalog fetches, endpoint probes, git on the workspace, file deletes on the state
	// folder) go to the slow-command worker, and so does every command that reads or changes the configuration: a client asks
	// for the roles or endpoints right after an apply, and the answer must come after the apply.
	private static readonly HashSet<string> SlowGlobalCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
	{
		"finish", "reload", "delete-session", "config-apply", "config-search-apply", "config-role-apply", "config-endpoint-move",
		"config-hallmonitor", "config-endpoints", "config-roles"
	};

	private static bool IsSlowGlobalCommand(string text)
	{
		string trimmed  = text.Substring(1).Trim();
		int    spaceIdx = trimmed.IndexOf(' ');
		string verb     = spaceIdx >= 0 ? trimmed.Substring(0, spaceIdx) : trimmed;
		return SlowGlobalCommands.Contains(verb);
	}

	// Runs the slow global commands one at a time, in the order they came, until shutdown.
	private async Task RunSlowCommandsAsync(CancellationToken ct)
	{
		try
		{
			while (await _slowCommands.Reader.WaitToReadAsync(ct))
			{
				while (_slowCommands.Reader.TryRead(out (string SessionId, string Text) command))
				{
					await RunGlobalCommandAsync(command.SessionId, command.Text, ct);
				}
			}
		}
		catch (OperationCanceledException)
		{
		}
	}

	// One global command. A faulting handler must never end the loop that runs it: on the input loop that leaves the whole
	// process deaf, every later command silently ignored, which presents as a total hang.
	private async Task RunGlobalCommandAsync(string sessionId, string text, CancellationToken ct)
	{
		// Only the command's name goes to the log: a config apply carries API keys.
		int    space                 = text.IndexOfAny(new char[] { ' ', '\n' });
		string verb                  = space >= 0 ? text.Substring(0, space) : text;
		using Watchdog.Scope watched = Watchdog.Watch($"global command {verb}", Watchdog.kQuick);
		try
		{
			await HandleGlobalCommandAsync(sessionId, text, ct);
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine($"[AgentOrchestrator] Global command '{verb}' threw: {ex}");
			_transport.Error(sessionId, $"Command failed: {ex.Message}");
		}
	}

	private async Task ReadInputAsync(CancellationToken ct)
	{
		while (!ct.IsCancellationRequested)
		{
			// Inbound wire format: sessionId|content
			// Falls back to the active session if no pipe is present (e.g. debug transport).
			string? line = await _transport.TryReadAsync(100, ct);
			if (line == null)
			{
				_cancellationTokenSource.Cancel();
				break;
			}
			if (line.Length == 0)
			{
				continue;
			}

			int    pipe    = line.IndexOf('|');
			string content = pipe >= 0 ? line.Substring(pipe + 1) : line;
			if (content.Length == 0)
			{
				continue;
			}

			// A running host_command's output, exit or approval coming back from the client.
			if (content.StartsWith("/host-", StringComparison.Ordinal) && _hostCommands != null && _hostCommands.HandleInbound(content))
			{
				continue;
			}

			// The user's answer to a request_model question.
			if (_modelRequests != null && _modelRequests.HandleInbound(content))
			{
				continue;
			}

			if (content.StartsWith("/", StringComparison.Ordinal) && IsGlobalCommand(content))
			{
				// Global commands run exactly once; the session id only routes status output.
				// Dispatching per registered session ran /test N times, reloaded N times, and made
				// /finish delete every session tree instead of the one it was invoked from.
				string targetId = pipe >= 0 ? line.Substring(0, pipe) : string.Empty;
				if (targetId.Length == 0)
				{
					lock (_sessionLock)
					{
						foreach (string sid in _allSessions.Keys)
						{
							targetId = sid;
							break;
						}
					}
				}
				if (IsSlowGlobalCommand(content))
				{
					_slowCommands.Writer.TryWrite((targetId, content));
				}
				else
				{
					await RunGlobalCommandAsync(targetId, content, ct);
				}
				continue;
			}

			// Pause and resume act on every agent, from the orchestrator down, whichever session sent them.
			if (content.Equals("/pause", StringComparison.OrdinalIgnoreCase))
			{
				PauseTree();
			}
			else if (content.Equals("/resume", StringComparison.OrdinalIgnoreCase))
			{
				ResumeTree();
			}
			else if (pipe >= 0 && content.Equals("/stop-task", StringComparison.OrdinalIgnoreCase))
			{
				StopTask(line.Substring(0, pipe));
			}
			else if (pipe >= 0)
			{
				Deliver(line.Substring(0, pipe), content);
			}
			else
			{
				// No session prefix — broadcast to all registered sessions.
				List<Session> all;
				lock (_sessionLock)
				{
					all = new List<Session>(_allSessions.Values);
				}

				foreach (Session s in all)
				{
					s.Deliver(s.Id, content);
					EnsureHandler(s);
				}
			}
		}
	}

	// Stops every agent now: the orchestrator, every session still working for a caller or waiting on one, and
	// anything else mid-turn. A model reply streaming or a tool running is interrupted as /cancel does, and every
	// process the session has running is killed, background jobs and leftovers included, so nothing stuck is
	// waited out; resuming sends each conversation on from where it stopped, with a notice for each killed job.
	// Finished sessions sitting idle are left alone.
	private void PauseTree()
	{
		List<Session> all  = LiveSessions();
		Session?      root = CurrentRoot(all);
		foreach (Session s in all)
		{
			if (s == root || s.OwesReply || s.MailboxWaiting || s.IsBusy || s.HasPending)
			{
				s.PauseSelf();
				s.Interrupt();
				SessionProcesses.KillAll(s.Id);
			}
		}
	}

	// Starts every agent again: everything paused is let go, the orchestrator is resumed, and every delegate or task a
	// mailbox is waiting on is set working, whatever had stopped it.
	private void ResumeTree()
	{
		List<Session> all  = LiveSessions();
		Session?      root = CurrentRoot(all);
		foreach (Session s in all)
		{
			s.UnpauseSelf();
		}

		root?.Resume();
		foreach (Session holder in all)
		{
			List<Mailbox> slots   = holder.Tasks;
			Mailbox?      mailbox = holder.Mailbox;
			if (mailbox != null)
			{
				slots.Add(mailbox);
			}

			foreach (Mailbox slot in slots)
			{
				Session? child = !slot.Delivered ? Registered(slot.ChildId) : null;
				if (child != null && !child.Deleted)
				{
					WakeDelegate(child, holder, string.Empty);
				}
			}
		}

		if (root != null)
		{
			EnsureHandler(root);
		}
	}

	private List<Session> LiveSessions()
	{
		List<Session> live = new List<Session>();
		lock (_sessionLock)
		{
			foreach (Session s in _allSessions.Values)
			{
				if (!s.Deleted)
				{
					live.Add(s);
				}
			}
		}
		return live;
	}

	// The orchestrator the user is working with: the newest root, since compaction and /clear both make a
	// new root with the next number.
	private static Session? CurrentRoot(List<Session> sessions)
	{
		Session? newest   = null;
		long     newestId = -1;
		foreach (Session s in sessions)
		{
			if (!s.IsSubagent && long.TryParse(s.Id, out long id) && id > newestId)
			{
				newest   = s;
				newestId = id;
			}
		}
		return newest;
	}

	// Reloads every configuration component atomically. Snapshot every published reference first:
	// each component swaps atomically, but a failure partway (bad roles.json after settings
	// already loaded, probe error) would otherwise leave a MIX of old and new config. Restoring
	// the snapshots makes "keeping the previous config" true across the whole reload. Returns
	// true when the new configuration is live.
	private async Task<bool> ReloadConfigurationAsync(string sessionId, CancellationToken ct)
	{
		bool reloaded = false;

		// One at a time: the /config catalog visit reloads from a background task, and two overlapping
		// reloads would snapshot each other's half-finished state.
		await _reloadGate.WaitAsync(ct);
		(Dictionary<string, Role> Published, Dictionary<string, Role> RawHome) priorRoles = _roleService.SnapshotRoles();
		BeastSettings                priorSettings = _settings.SnapshotSettings();
		Dictionary<string, LlmModel> priorModels   = _registry.SnapshotModels();
		try
		{
			_roleService.Reload();
			_settings.LoadSettings();
			_registry.LoadFromConfigs(_settings, _roleService);
			await _registry.LoadAutoProvidersAsync(_settings, ct);
			_registry.ExpandRoleWildcards(_roleService);
			await _registry.ProbeEndpointsAsync(ct);
			_registry.ResetAllAvailability();
			_transport.Status(sessionId, "Config files reloaded.");

			// Signal every active session to refresh its role and LlmService so
			// changes to roles.json (roles added/removed/modified) and settings.json
			// (models/endpoints) propagate immediately to running sessions.
			List<Session> allSessions;
			lock (_sessionLock)
			{
				allSessions = new List<Session>(_allSessions.Values);
			}

			foreach (Session s in allSessions)
			{
				s.RequestRefresh();
			}

			reloaded = true;

			// A decision model newly assigned to HallMonitor is calibrated now, before its first use.
			_noticeSessionId = sessionId;
			_hallMonitor?.CalibrateNewModels();
		}
		catch (Exception ex)
		{
			_roleService.RestoreRoles(priorRoles);
			_settings.RestoreSettings(priorSettings);
			_registry.RestoreModels(priorModels);
			_transport.Error(sessionId, $"Reload failed: {ex}. Keeping the previous config.");
		}
		finally
		{
			_reloadGate.Release();
		}
		return reloaded;
	}

	// Sends one calibration progress update to the client, which shows it in a popup while it runs and
	// briefly once it finishes.
	private void SendCalibrationStatus(CalibrationStatus status)
	{
		System.Text.Json.Nodes.JsonObject frame = new System.Text.Json.Nodes.JsonObject
		{
			["kind"]      = "hallmonitor-calibration",
			["model"]     = status.ModelId,
			["remaining"] = status.Remaining,
			["total"]     = status.Total,
			["state"]     = status.State,
			["message"]   = status.Message
		};
		_transport.Config(_noticeSessionId, frame.ToJsonString());
	}

	// ---- /config flow ----

	// Sends the known endpoints (auto first, then the manual providers for reference) so the
	// picker's first screen can list them without Beast ever holding API keys.
	private void HandleConfigEndpoints(string sessionId)
	{
		ConfigEndpointsPayload payload = new ConfigEndpointsPayload();
		foreach (AutoProviderConfig auto in _settings.Settings.Auto)
		{
			// A disabled model keeps its entry for its overrides, so only the enabled ones count.
			int enabled = 0;
			foreach (AutoModelConfig m in auto.Models)
			{
				if (m.Enabled)
				{
					enabled++;
				}
			}

			payload.Endpoints.Add(new ConfigEndpointInfo { BaseUrl = auto.BaseUrl, Source = "auto", EnabledCount = enabled });
		}
		foreach (ProviderConfig manual in _settings.Settings.Providers)
		{
			int enabled = 0;
			foreach (ModelConfig m in manual.Models)
			{
				if (m.Enabled)
				{
					enabled++;
				}
			}
			payload.Endpoints.Add(new ConfigEndpointInfo { BaseUrl = manual.BaseUrl, Source = "manual", EnabledCount = enabled });
		}

		// The whole web-search roster rides along: the picker lists every provider Beast supports
		// so one can be added, and shows each one's live key resolution so a provider that cannot
		// run says why (no endpoint carries its domain) instead of silently doing nothing.
		List<WebSearchProviderConfig> entries = WebSearchRegistry.EffectiveEntries(_settings.Settings);
		foreach (WebSearchProvider provider in WebSearchRegistry.All)
		{
			WebSearchProviderConfig? entry = null;
			foreach (WebSearchProviderConfig candidate in entries)
			{
				if (string.Equals(candidate.Provider, provider.Id, StringComparison.OrdinalIgnoreCase))
				{
					entry = candidate;
					break;
				}
			}

			payload.Search.Add(new ConfigSearchInfo
			{
				Id               = provider.Id,
				Name             = provider.DisplayName,
				Domain           = provider.Domain,
				PricePerThousand = provider.PricePerThousand,
				Configured       = entry != null,
				Enabled          = entry != null && entry.Enabled,
				HasKey           = WebSearchRegistry.ResolveApiKey(_settings.Settings, provider).Length > 0,
				Model            = entry != null && !string.IsNullOrEmpty(entry.Model) ? entry.Model : provider.DefaultModel
			});
		}

		payload.HallMonitorUnsure = HostCommands.ParsePolicy(_settings.Settings.HallMonitorUnsure) switch
		{
			UnsurePolicy.BeSafe   => "beSafe",
			UnsurePolicy.BeUnsafe => "beUnsafe",
			_                     => "ask"
		};

		_transport.Config(sessionId, JsonSerializer.Serialize(payload, BeastJson.Compact.ConfigEndpointsPayload));
	}

	// Moves one auto endpoint up (delta -1) or down (+1) in settings.json, then resends the endpoint list.
	// "config-endpoint-move <-1|1> <baseUrl>". The order is the user's own, for the picker and nothing else.
	private void HandleConfigEndpointMove(string sessionId, string args)
	{
		int    space   = args.IndexOf(' ');
		string baseUrl = space >= 0 ? args.Substring(space + 1).Trim() : string.Empty;
		if (space < 0 || !int.TryParse(args.Substring(0, space), out int delta) || baseUrl.Length == 0)
		{
			_transport.Error(sessionId, $"config-endpoint-move: expected '<-1|1> <baseUrl>', got '{args}'");
		}
		else
		{
			_settings.MoveAutoEndpoint(baseUrl, delta);
		}

		HandleConfigEndpoints(sessionId);
	}

	// Sets what HallMonitor does with an Unsure host command: "config-hallmonitor ask|beSafe|beUnsafe".
	// HostCommands reads the setting at every command, so nothing needs reloading.
	private void HandleConfigHallMonitor(string sessionId, string args)
	{
		string value = args.Trim();
		if (value == "ask" || value == "beSafe" || value == "beUnsafe")
		{
			_settings.SaveHallMonitorUnsure(value);
		}
		else
		{
			_transport.Error(sessionId, $"config-hallmonitor: expected ask, beSafe or beUnsafe, got '{value}'");
		}

		HandleConfigEndpoints(sessionId);
	}

	// Sends every role with its model order for the /role editor. Models are labelled with cost and
	// modalities so the ordering decision can be made without leaving the editor, and ids the
	// registry no longer knows are still listed — configured-but-unavailable is information, and
	// dropping them here would quietly delete them on the next save.
	private void HandleConfigRoles(string sessionId)
	{
		ConfigRolesPayload payload = new ConfigRolesPayload();

		lock (_sessionLock)
		{
			if (_allSessions.TryGetValue(sessionId, out Session? session))
			{
				payload.Active = session.Role;
			}
		}

		foreach ((string name, Role role) in _roleService.Roles)
		{
			// The Summarizer's jobs have no models to arrange, so there is nothing to show for them.
			if (!RoleService.IsListed(role))
			{
				continue;
			}

			ConfigRoleInfo info = new ConfigRoleInfo { Name = role.Name, Kind = role.Kind.ToString(), Output = role.Produces };
			foreach (string modelId in role.Models)
			{
				LlmModel? model = _registry.GetModel(modelId);
				string    label = string.Empty;
				if (model != null)
				{
					bool free         = model.Config.Cost.Input == 0m && model.Config.Cost.Output == 0m;
					label             = free ? "free" : $"in:${model.Config.Cost.Input:0.00} out:${model.Config.Cost.Output:0.00}";
					string modalities = string.Empty;
					foreach (string input in model.Config.Input)
					{
						if (string.Equals(input, "text", StringComparison.OrdinalIgnoreCase))
						{
							continue;
						}

						modalities = modalities.Length == 0 ? input.ToLowerInvariant() : modalities + "," + input.ToLowerInvariant();
					}
					if (modalities.Length > 0)
					{
						label += "  +" + modalities;
					}

					if (!OutputModality.Produces(model.Config.Output, OutputModality.Text))
					{
						label += "  →" + string.Join(",", model.Config.Output);
					}
				}
				string shown = model != null && model.Config.Name.Length > 0 ? model.Config.Name : modelId;
				info.Models.Add(new ConfigRoleModel { Id = modelId, Name = shown, Label = label, Available = model != null });
			}
			payload.Roles.Add(info);
		}

		_transport.Config(sessionId, JsonSerializer.Serialize(payload, BeastJson.Compact.ConfigRolesPayload));
	}

	// Persists one role's model order, then reloads so running sessions pick up the new preference.
	private async Task HandleConfigRoleApplyAsync(string sessionId, string args, CancellationToken ct)
	{
		ConfigRoleApplyPayload? payload = null;
		try
		{
			payload = JsonSerializer.Deserialize(args, BeastJson.Compact.ConfigRoleApplyPayload);
		}
		catch (Exception ex)
		{
			_transport.Error(sessionId, $"config-role-apply: unusable payload: {ex.Message}");
		}

		if (payload != null && !string.IsNullOrWhiteSpace(payload.Role))
		{
			// Two honest failure modes: the save itself can fail (no such role, or the session's order file
			// could not be written), and a saved order can fail to APPLY (reload rejects the config). Claiming
			// success in either case told the user an inactive order was live.
			if (!_roleService.SaveRoleModelOrder(payload.Role, payload.Models))
			{
				_transport.Error(sessionId, $"The {payload.Role} order could not be saved for this session (see the agent log for the error).");
			}
			else if (await ReloadConfigurationAsync(sessionId, ct))
			{
				_transport.Status(sessionId, $"Saved model order for the {payload.Role} role in this session.");
			}
			else
			{
				_transport.Error(sessionId, $"The {payload.Role} order was saved for this session, but applying it failed — fix the reported problem, then /reload.");
			}
		}
	}

	// Persists the web-search provider list from the picker, then reloads so the tool set rebuilds
	// with the new selection. No API keys travel here — each provider borrows its key from the
	// endpoint sharing its domain, resolved fresh at every load.
	private async Task HandleConfigSearchApplyAsync(string sessionId, string args, CancellationToken ct)
	{
		ConfigSearchApplyPayload? payload = null;
		try
		{
			payload = JsonSerializer.Deserialize(args, BeastJson.Compact.ConfigSearchApplyPayload);
		}
		catch (Exception ex)
		{
			_transport.Error(sessionId, $"config-search-apply: unusable payload: {ex.Message}");
		}

		if (payload != null)
		{
			_settings.SaveWebSearchProviders(payload.Providers);
			bool reloaded = await ReloadConfigurationAsync(sessionId, ct);
			_transport.Config(sessionId, reloaded ? "{\"kind\":\"search-applied\"}" : "{\"kind\":\"apply-failed\"}");
		}
	}

	// Fetches an endpoint's catalog and sends it merged with the current enabled state and any
	// persisted overrides. args is JSON: {"baseUrl": "...", "apiKey": "..."} — the key may be
	// empty for an already-configured endpoint, whose stored key is used.
	private async Task HandleConfigCatalogAsync(string sessionId, string args, CancellationToken ct)
	{
		string baseUrl = string.Empty;
		string apiKey  = string.Empty;
		try
		{
			System.Text.Json.Nodes.JsonNode? node = System.Text.Json.Nodes.JsonNode.Parse(args);
			baseUrl = node?["baseUrl"]?.GetValue<string>() ?? string.Empty;
			apiKey  = node?["apiKey"]?.GetValue<string>() ?? string.Empty;
		}
		catch (Exception)
		{
		}

		ConfigCatalogPayload payload             = new ConfigCatalogPayload { BaseUrl = baseUrl };
		bool                 capabilitiesChanged = false;

		// Set when the Google subscription needs signing in: the picker gets the link instead of a catalog.
		string signInUrl = string.Empty;

		// What the picker itself sent, before a stored key stands in for a blank one.
		string typedKey = apiKey;
		if (string.IsNullOrWhiteSpace(baseUrl))
		{
			payload.Error = "No baseUrl supplied.";
		}
		else
		{
			AutoProviderConfig? existing = FindAutoEndpoint(baseUrl);
			if (string.IsNullOrEmpty(apiKey) && existing != null)
			{
				apiKey = existing.ApiKey;
			}

			// A manually-configured provider at the same URL can lend its key too, so browsing a
			// manual endpoint's catalog in the picker just works.
			if (string.IsNullOrEmpty(apiKey))
			{
				foreach (ProviderConfig manual in _settings.Settings.Providers)
				{
					if (string.Equals(manual.BaseUrl, baseUrl, StringComparison.OrdinalIgnoreCase))
					{
						apiKey = manual.ApiKey;
						break;
					}
				}
			}

			// Progress lands in the status bar, which stays visible under the picker modal — the
			// user can see exactly which step is in flight instead of a silent wait.
			List<DiscoveredModel> discovered;
			string                error;
			if (ClaudeCode.IsEndpoint(baseUrl))
			{
				(discovered, error) = await VerifySubscriptionAsync(sessionId, apiKey, ct);
			}
			else if (ChatGptSubscription.IsEndpoint(baseUrl))
			{
				(discovered, error) = await VerifyChatGptSubscriptionAsync(sessionId, ct);
			}
			else if (Antigravity.IsEndpoint(baseUrl))
			{
				(discovered, error, signInUrl) = await VerifyGoogleSubscriptionAsync(sessionId, typedKey, existing?.ApiKey ?? string.Empty, ct);
			}
			else
			{
				_transport.Status(sessionId, $"[config] Fetching catalog from {baseUrl} ...");
				(discovered, error) = await ModelCatalog.FetchAsync(baseUrl, apiKey, ct);
			}

			// Docker/native host mismatch: the picker runs on the host where "localhost" is the
			// natural spelling, but this fetch runs wherever the Agent runs — inside Docker that
			// host is host.docker.internal (and the reverse on a native run). Retry with the
			// swapped host and, when it works, adopt the swapped URL as the endpoint so the
			// WORKING form is what the picker carries forward and persists.
			if (error.Length > 0)
			{
				string swapped = SwapDockerHost(baseUrl);
				if (swapped.Length > 0)
				{
					_transport.Status(sessionId, $"[config] {baseUrl} unreachable; trying {swapped} ...");
					(List<DiscoveredModel> retried, string retryError) = await ModelCatalog.FetchAsync(swapped, apiKey, ct);
					if (retryError.Length == 0)
					{
						baseUrl         = swapped;
						payload.BaseUrl = swapped;
						discovered      = retried;
						error           = string.Empty;
						AutoProviderConfig? swappedExisting = FindAutoEndpoint(baseUrl);
						if (swappedExisting != null)
						{
							existing = swappedExisting;
						}
					}
				}
			}

			// A failed subscription login is never papered over with the cached list: the token is
			// exactly what this visit is checking.
			if (error.Length > 0 && !ClaudeCode.IsEndpoint(baseUrl) && !ChatGptSubscription.IsEndpoint(baseUrl) && !Antigravity.IsEndpoint(baseUrl))
			{
				List<DiscoveredModel>? cached = _registry.CachedCatalog(baseUrl);
				if (cached != null)
				{
					discovered = cached;
					error      = string.Empty;
				}
			}
			payload.Error = error;

			// Remembered so an apply from this picker knows each model's outputs before the reload
			// registers it — that is what places a newly enabled model on the right roles.
			if (error.Length == 0 && discovered.Count > 0)
			{
				capabilitiesChanged = existing != null && ModelCatalog.EnabledModelsChanged(_registry.CachedCatalog(baseUrl), discovered, existing.Models);
				_registry.RecordCatalog(baseUrl, discovered);
			}

			foreach (DiscoveredModel d in discovered)
			{
				AutoModelConfig? entry = FindAutoModel(existing, d.Id);
				payload.Models.Add(new ConfigModelInfo
				{
					Id               = d.Id,
					Name             = d.Name,
					Summary          = d.Summary,
					ContextWindow    = d.ContextWindow,
					MaxOutputTokens  = d.MaxOutputTokens,
					CostInput        = d.CostInput,
					CostOutput       = d.CostOutput,
					Modalities       = d.Modalities,
					Outputs          = d.Outputs,
					Efforts          = d.Efforts,
					EffortsListed    = d.EffortsListed,
					DefaultEffort    = d.DefaultEffort,
					ThinkingRequired = d.ThinkingRequired,
					Configured       = entry != null,
					Enabled          = entry != null && entry.Enabled,
					Created          = d.Created,
					Override         = entry
				});
			}

			// Configured models the catalog no longer lists still appear (temporarily disabled at
			// runtime), so the user can see them and deliberately drop them if the removal is real.
			if (existing != null)
			{
				foreach (AutoModelConfig entry in existing.Models)
				{
					bool inCatalog = false;
					foreach (DiscoveredModel d in discovered)
					{
						if (string.Equals(d.Id, entry.Id, StringComparison.OrdinalIgnoreCase))
						{
							inCatalog = true;
							break;
						}
					}
					if (!inCatalog)
					{
						payload.Models.Add(new ConfigModelInfo
						{
							Id         = entry.Id,
							Name       = $"{entry.Id} (not in catalog)",
							Configured = true,
							Enabled    = entry.Enabled,
							Missing    = true,
							Override   = entry
						});
					}
				}
			}
		}

		payload.SeedSupported = !ChatGptSubscription.IsEndpoint(payload.BaseUrl) && ProtocolProxy.EndpointTakesSeed(ModelCatalog.NormalizeRequestEndpoint(payload.BaseUrl));

		if (signInUrl.Length > 0)
		{
			// The picker opens the link on the host and asks for the code Google ends on; that code
			// comes back as the key of the next catalog request.
			_transport.Status(sessionId, "[config] Waiting for the Google sign-in ...");
			_transport.Config(sessionId, new JsonObject { ["kind"] = "signin", ["baseUrl"] = baseUrl, ["url"] = signInUrl }.ToJsonString());
		}
		else
		{
			_transport.Status(sessionId, payload.Error.Length > 0
				? $"[config] Catalog fetch failed: {payload.Error}"
				: $"[config] {payload.Models.Count} models from {payload.BaseUrl}");
			_transport.Config(sessionId, JsonSerializer.Serialize(payload, BeastJson.Compact.ConfigCatalogPayload));
		}

		// Visiting an endpoint is how the user asks what it can do now. Leaving the picker without a
		// change applies nothing, so an enabled model's new capabilities go live here. The picker
		// already has its list: this reload holds nothing up.
		if (capabilitiesChanged)
		{
			_transport.Status(sessionId, $"[config] {payload.BaseUrl} reports changed capabilities; updating running models ...");
			await ReloadConfigurationAsync(sessionId, ct);
		}
	}

	// Opening the subscription endpoint in /config is where its token is proved: the first use in
	// this container updates Claude Code, then one real request logs in, and only then is the
	// account's catalog listed — the CLI lists models even for a token that cannot log in. A failed
	// login offers nothing new to enable — only the models already configured, so they can be removed.
	private async Task<(List<DiscoveredModel> Models, string Error)> VerifySubscriptionAsync(string sessionId, string token, CancellationToken ct)
	{
		_transport.Status(sessionId, "[config] Verifying the subscription login with one Haiku request ...");
		string update = await ClaudeCode.EnsureUpdatedAsync(ct);
		if (update.Length > 0)
		{
			_transport.Status(sessionId, $"[config] {update}");
		}

		string                error  = await ClaudeCode.VerifyLoginAsync(token, ct);
		List<DiscoveredModel> models = new List<DiscoveredModel>();
		if (error.Length == 0)
		{
			_transport.Status(sessionId, "[config] Subscription login verified; listing its models ...");
			(models, error) = await ClaudeCode.FetchCatalogAsync(token, ct);
		}
		else
		{
			error = $"Subscription login failed: {error}";
		}
		return (models, error);
	}

	// Opening the ChatGPT subscription in /config is where it is signed in: a stored sign-in that still
	// refreshes is reused, otherwise the device-code flow puts a URL and a one-time code on the picker's
	// loading screen and waits (up to 15 minutes) for the user to approve it in any browser. Only then
	// is the account's catalog listed.
	private async Task<(List<DiscoveredModel> Models, string Error)> VerifyChatGptSubscriptionAsync(string sessionId, CancellationToken ct)
	{
		_transport.Status(sessionId, "[config] Checking the ChatGPT subscription sign-in ...");
		string error = await ChatGptSubscription.EnsureLoginAsync(message =>
			{
				// The picker's loading screen shows it; the status bar keeps a copy once the picker closes.
				_transport.Status(sessionId, $"[config] {message}");
				_transport.Config(sessionId, new System.Text.Json.Nodes.JsonObject { ["kind"] = "progress", ["text"] = message }.ToJsonString());
			}, ct);
		List<DiscoveredModel> models = new List<DiscoveredModel>();
		if (error.Length == 0)
		{
			_transport.Status(sessionId, "[config] ChatGPT subscription signed in; listing its models ...");
			(models, error) = await ChatGptSubscription.FetchCatalogAsync(ct);
		}
		else
		{
			error = $"ChatGPT sign-in failed: {error}";
		}
		return (models, error);
	}

	// Opening the Google subscription in /config is where it is signed in. A stored sign-in that still
	// opens a session is reused. Otherwise the Antigravity CLI's own sign-in is started and its Google
	// link returned for the picker to open; the picker then sends back the authorization code as
	// typedKey, the waiting sign-in turns it into a refresh token, and that is saved as the endpoint's
	// key in settings.json. Only then is the account's catalog listed.
	private async Task<(List<DiscoveredModel> Models, string Error, string SignInUrl)> VerifyGoogleSubscriptionAsync(string sessionId, string typedKey, string storedToken, CancellationToken ct)
	{
		List<DiscoveredModel> models    = new List<DiscoveredModel>();
		string                error     = string.Empty;
		string                signInUrl = string.Empty;
		string                token     = storedToken;

		if (typedKey.Length > 0 && Antigravity.LoginPending)
		{
			_transport.Status(sessionId, "[config] Completing the Google sign-in ...");
			(token, error) = await Antigravity.CompleteLoginAsync(typedKey, ct);
			if (error.Length == 0)
			{
				// Models already running on this endpoint carry the old token; the reload hands them the new one.
				_settings.SaveAutoEndpointTokens(Antigravity.EndpointUrl, Antigravity.IsEndpoint, token, null);
				await ReloadConfigurationAsync(sessionId, ct);
			}
		}

		if (error.Length == 0)
		{
			_transport.Status(sessionId, "[config] Checking the Google subscription sign-in ...");
			(List<DiscoveredModel> listed, string catalogError, bool needsLogin) = await Antigravity.FetchCatalogAsync(token, ct);
			if (needsLogin)
			{
				(signInUrl, error) = await Antigravity.BeginLoginAsync(ct);
			}
			else
			{
				(models, error) = (listed, catalogError);
			}
		}
		return (models, error, signInUrl);
	}

	// Tries a model's edited settings with one small request and tells the picker how it went. Nothing is
	// saved; an apply that did not re-enter the key uses the one on disk, as the save itself would.
	private async Task HandleConfigTestAsync(string sessionId, string args, CancellationToken ct)
	{
		ConfigTestPayload payload = JsonSerializer.Deserialize(args, BeastJson.Compact.ConfigTestPayload)!;
		string            apiKey  = payload.ApiKey.Length > 0 ? payload.ApiKey : FindAutoEndpoint(payload.BaseUrl)?.ApiKey ?? string.Empty;

		(LlmService? service, string error) = _registry.CreateTrialService(payload.BaseUrl, apiKey, payload.Model);
		if (service != null)
		{
			error = await ModelTrial.RunAsync(service, sessionId, ct);
		}

		JsonObject result = new JsonObject
		{
			["kind"]  = "test-result",
			["id"]    = payload.Id,
			["error"] = error
		};
		_transport.Config(sessionId, result.ToJsonString());
	}

	// Applies one endpoint's desired state from the picker: persists it to the project
	// settings.json, then runs the full reload so the new models are live immediately.
	private async Task HandleConfigApplyAsync(string sessionId, string args, CancellationToken ct)
	{
		ConfigApplyPayload? payload = null;
		try
		{
			payload = JsonSerializer.Deserialize(args, BeastJson.Compact.ConfigApplyPayload);
		}
		catch (Exception ex)
		{
			_transport.Error(sessionId, $"config-apply: unusable payload: {ex.Message}");
		}

		if (payload != null && !string.IsNullOrWhiteSpace(payload.BaseUrl))
		{
			// Enablement diff BEFORE the save: which ids this apply turns off (or drops with the
			// endpoint) and which it newly enables. The role orderings are updated to match — a
			// disabled model is gone from every role, a just-enabled one lands at the top. Removal
			// candidates are everything previously CONFIGURED, not just previously enabled, so
			// forgetting an already-disabled leftover still sweeps its id out of the roles.
			AutoProviderConfig? before               = FindAutoEndpoint(payload.BaseUrl);
			List<string>        previouslyConfigured = new List<string>();
			List<string>        previouslyEnabled    = new List<string>();
			if (before != null)
			{
				foreach (AutoModelConfig model in before.Models)
				{
					previouslyConfigured.Add(model.Id);
					if (model.Enabled)
					{
						previouslyEnabled.Add(model.Id);
					}
				}
			}
			List<string> nowEnabled = new List<string>();
			foreach (AutoModelConfig model in payload.Models)
			{
				if (model.Enabled)
				{
					nowEnabled.Add(model.Id);
				}
			}

			_settings.SaveAutoEndpoint(payload.BaseUrl, payload.ApiKey, payload.Models, payload.Remove);

			// Each newly enabled model carries its declared outputs, so it joins only the roles it can
			// serve: a decision model goes to HallMonitor, a chat model to the conversation roles.
			List<DiscoveredModel>?                  catalog = _registry.CachedCatalog(payload.BaseUrl);
			List<(string Id, List<string> Outputs)> added   = new List<(string Id, List<string> Outputs)>();
			foreach (string id in nowEnabled)
			{
				if (!ContainsIgnoreCase(previouslyEnabled, id))
				{
					added.Add((id, CatalogOutputs(catalog, id)));
				}
			}
			// A dropped id stays in the roles when ANOTHER source (a second endpoint, a manual
			// provider) still serves it enabled — checked against the just-saved settings.
			List<string> removed = new List<string>();
			foreach (string id in previouslyConfigured)
			{
				if (!ContainsIgnoreCase(nowEnabled, id) && !ModelEnabledAnywhere(id))
				{
					removed.Add(id);
				}
			}
			if (payload.AddLast)
			{
				added.Clear();
			}

			if (added.Count > 0 || removed.Count > 0)
			{
				_roleService.ApplyModelEnablement(added, removed);
			}

			// The client's model triggers hear which models this apply turned on and off.
			JsonArray turnedOn  = new JsonArray();
			JsonArray turnedOff = new JsonArray();
			foreach (string id in nowEnabled)
			{
				if (!ContainsIgnoreCase(previouslyEnabled, id))
				{
					turnedOn.Add((JsonNode?)JsonValue.Create(id));
				}
			}

			foreach (string id in previouslyEnabled)
			{
				if (!ContainsIgnoreCase(nowEnabled, id))
				{
					turnedOff.Add((JsonNode?)JsonValue.Create(id));
				}
			}

			bool reloaded = await ReloadConfigurationAsync(sessionId, ct);
			_transport.Config(sessionId, reloaded
				? new JsonObject { ["kind"] = "applied", ["enabled"] = turnedOn, ["disabled"] = turnedOff }.ToJsonString()
				: "{\"kind\":\"apply-failed\"}");
			if (reloaded)
			{
				_transport.Status(sessionId, $"Saved {payload.Models.Count} enabled model(s) for {payload.BaseUrl}.");
			}
		}
		else if (payload != null)
		{
			_transport.Error(sessionId, "config-apply: no baseUrl supplied.");
		}
	}

	// Swaps localhost ↔ host.docker.internal in a URL; empty when the host is neither (no swap
	// to try). Mirrors ProtocolProxy's probe fallback, in the opposite direction.
	private static string SwapDockerHost(string url)
	{
		if (!Uri.TryCreate(url.TrimEnd('/'), UriKind.Absolute, out Uri? uri))
		{
			return string.Empty;
		}

		string replacement;
		if (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) || uri.Host == "127.0.0.1")
		{
			replacement = "host.docker.internal";
		}
		else if (string.Equals(uri.Host, "host.docker.internal", StringComparison.OrdinalIgnoreCase))
		{
			replacement = "localhost";
		}
		else
		{
			return string.Empty;
		}

		UriBuilder builder = new UriBuilder(uri) { Host = replacement };
		return builder.Uri.ToString().TrimEnd('/');
	}

	private static bool ContainsIgnoreCase(List<string> ids, string id)
	{
		foreach (string candidate in ids)
		{
			if (string.Equals(candidate, id, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}
		return false;
	}

	// A model's declared outputs from the endpoint's catalog; text when the catalog is unknown or says nothing.
	private static List<string> CatalogOutputs(List<DiscoveredModel>? catalog, string id)
	{
		List<string>? outputs = null;
		if (catalog != null)
		{
			foreach (DiscoveredModel d in catalog)
			{
				if (string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase))
				{
					outputs = d.Outputs;
					break;
				}
			}
		}
		return outputs ?? new List<string> { OutputModality.Text };
	}

	// True when the id is still enabled by any configured source — another auto endpoint or a
	// manual provider — in which case it keeps its place in the role orderings.
	private bool ModelEnabledAnywhere(string id)
	{
		foreach (AutoProviderConfig auto in _settings.Settings.Auto)
		{
			foreach (AutoModelConfig model in auto.Models)
			{
				if (model.Enabled && string.Equals(model.Id, id, StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
			}
		}
		foreach (ProviderConfig provider in _settings.Settings.Providers)
		{
			foreach (ModelConfig model in provider.Models)
			{
				if (model.Enabled && string.Equals(model.Id, id, StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
			}
		}
		return false;
	}

	private AutoProviderConfig? FindAutoEndpoint(string baseUrl)
	{
		foreach (AutoProviderConfig auto in _settings.Settings.Auto)
		{
			if (string.Equals(auto.BaseUrl, baseUrl, StringComparison.OrdinalIgnoreCase))
			{
				return auto;
			}
		}
		return null;
	}

	private static AutoModelConfig? FindAutoModel(AutoProviderConfig? endpoint, string id)
	{
		if (endpoint == null)
		{
			return null;
		}

		foreach (AutoModelConfig model in endpoint.Models)
		{
			if (string.Equals(model.Id, id, StringComparison.OrdinalIgnoreCase))
			{
				return model;
			}
		}
		return null;
	}

	private async Task HandleGlobalCommandAsync(string sessionId, string text, CancellationToken ct)
	{
		string trimmed = text.Substring(1).Trim();
		string verb;
		int    spaceIdx = trimmed.IndexOf(' ');
		if (spaceIdx >= 0)
		{
			verb = trimmed.Substring(0, spaceIdx).ToLowerInvariant();
		}
		else
		{
			verb = trimmed.ToLowerInvariant();
		}

		switch (verb)
		{
			case "quit":
				_cancellationTokenSource.Cancel();
				break;
			case "finish":
				await FinishAsync(sessionId, ct);
				break;
			case "clear":
				// A new conversation without losing the old one: the previous root stays in the session
				// list (and on disk) to be reopened or deleted from there.
				StartReplacementRoot();
				_transport.Status(sessionId, "Started a new session.");
				break;
			case "reload":
				await ReloadConfigurationAsync(sessionId, ct);
				break;
			case "force-model":
				// Beast's --model, sent before anything else: every text role runs on this model alone. An id no
				// endpoint serves is kept all the same, so the run fails rather than falls back.
				if (spaceIdx >= 0)
				{
					_roleService.ForceModel(trimmed.Substring(spaceIdx + 1).Trim());
				}

				break;
			case "force-seed":
				// Beast's --seed, sent before /client-ready: every conversation samples under this seed where its protocol
				// takes one. A value that is not a number is refused, so a typo cannot leave the run unseeded unnoticed.
				if (spaceIdx >= 0 && long.TryParse(trimmed.Substring(spaceIdx + 1).Trim(), System.Globalization.NumberStyles.Integer,
					System.Globalization.CultureInfo.InvariantCulture, out long forcedSeed))
				{
					_registry.ForceSeed(forcedSeed);
				}
				else
				{
					_transport.Error(sessionId, $"/force-seed needs a whole number: {trimmed}");
				}

				break;
			case "unattended":
				_unattended = true;
				break;
			case "client-ready":
				_clientReady.TrySetResult();
				break;
			case "client-task":
			{
				// "/client-task <name>\n<request>": a task the client starts itself, such as Beastmaster's menu refresh.
				string rest               = spaceIdx >= 0 ? trimmed.Substring(spaceIdx + 1) : string.Empty;
				int    newline            = rest.IndexOf('\n');
				string name               = (newline >= 0 ? rest.Substring(0, newline) : rest).Trim();
				string request            = newline >= 0 ? rest.Substring(newline + 1).Trim() : string.Empty;
				(bool ok, string problem) = StartClientTask(name, request);
				if (!ok)
				{
					_transport.Error(sessionId, problem);
				}

				break;
			}
			case "config-endpoints":
				HandleConfigEndpoints(sessionId);
				break;
			case "config-catalog":
			{
				// Runs in the background: an unreachable endpoint can eat the full HTTP timeout
				// twice (host-swap retry), and the input loop must keep servicing commands —
				// including the /quit or Esc-driven traffic of a user giving up on the fetch.
				string catalogArgs = spaceIdx >= 0 ? trimmed.Substring(spaceIdx + 1).Trim() : string.Empty;
				_                  = Task.Run(async () =>
				{
					try
					{
						await HandleConfigCatalogAsync(sessionId, catalogArgs, ct);
					}
					catch (Exception ex)
					{
						Console.Error.WriteLine($"[AgentOrchestrator] config-catalog threw: {ex}");
						_transport.Error(sessionId, $"Catalog fetch failed: {ex.Message}");
					}
				}, ct);
				break;
			}
			case "config-apply":
				await HandleConfigApplyAsync(sessionId, spaceIdx >= 0 ? trimmed.Substring(spaceIdx + 1).Trim() : string.Empty, ct);
				break;
			case "config-test":
			{
				// In the background for the same reason as the catalog: a slow model must not leave the
				// input loop deaf while the user waits on it, or gives up.
				string testArgs = spaceIdx >= 0 ? trimmed.Substring(spaceIdx + 1).Trim() : string.Empty;
				_               = Task.Run(async () =>
				{
					try
					{
						await HandleConfigTestAsync(sessionId, testArgs, ct);
					}
					catch (Exception ex)
					{
						Console.Error.WriteLine($"[AgentOrchestrator] config-test threw: {ex}");
						_transport.Error(sessionId, $"Model test failed: {ex.Message}");
					}
				}, ct);
				break;
			}
			case "config-search-apply":
				await HandleConfigSearchApplyAsync(sessionId, spaceIdx >= 0 ? trimmed.Substring(spaceIdx + 1).Trim() : string.Empty, ct);
				break;
			case "config-endpoint-move":
				HandleConfigEndpointMove(sessionId, spaceIdx >= 0 ? trimmed.Substring(spaceIdx + 1).Trim() : string.Empty);
				break;
			case "config-hallmonitor":
				HandleConfigHallMonitor(sessionId, spaceIdx >= 0 ? trimmed.Substring(spaceIdx + 1).Trim() : string.Empty);
				break;
			case "config-roles":
				HandleConfigRoles(sessionId);
				break;
			case "config-role-apply":
				await HandleConfigRoleApplyAsync(sessionId, spaceIdx >= 0 ? trimmed.Substring(spaceIdx + 1).Trim() : string.Empty, ct);
				break;
			case "help":
				_transport.Output(sessionId, "Commands: /compact, /clear, /reload, /model <id>, /pause, /resume, /finish, /test, /quit");
				break;
			case "delete-session":
			{
				string? target = spaceIdx >= 0 ? trimmed.Substring(spaceIdx + 1).Trim() : null;
				if (string.IsNullOrEmpty(target))
				{
					_transport.Error(sessionId, "No session specified to delete.");
				}
				else
				{
					// Stop and unregister the target AND every descendant before touching the files:
					// a live handler anywhere in the subtree would otherwise save its session again
					// and resurrect the files DeleteTree just removed. Collect, mark, and remove
					// under ONE lock hold so a concurrently spawning child either lands in the sweep
					// or is refused by RegisterSession's parent-alive rule — never orphaned between.
					string        childPrefix = target + "_";
					List<Session> doomed      = new List<Session>();
					lock (_sessionLock)
					{
						foreach ((string id, Session s) in _allSessions)
						{
							if (string.Equals(id, target, StringComparison.Ordinal) || id.StartsWith(childPrefix, StringComparison.Ordinal))
							{
								doomed.Add(s);
							}
						}
						foreach (Session s in doomed)
						{
							s.MarkDeleted();
							_allSessions.Remove(s.Id);
						}
					}
					foreach (Session s in doomed)
					{
						// A caller still waiting on a deleted child gets a definitive failure
						// instead of hanging on a session that will never answer.
						CompleteSession(s.Id, false, "The session was deleted.", 0);
					}
					SessionService.DeleteTree(target);
					_transport.Status(sessionId, $"Deleted session: {target}");

					// If that removed the last root, the client is now showing nothing and waiting
					// for the replacement the agent is contracted to provide: start a fresh root
					// and ask the client to show it so the user can keep working.
					if (!AnyRootRegistered())
					{
						StartReplacementRoot();
					}
				}
				break;
			}
			case "rename-session":
			{
				// "/rename-session <id> <name>": the user's own name for a session. It replaces the role name, so the
				// automatic naming leaves it alone.
				string   rest   = spaceIdx >= 0 ? trimmed.Substring(spaceIdx + 1).Trim() : "";
				int      cut    = rest.IndexOf(' ');
				string   target = cut > 0 ? rest.Substring(0, cut) : rest;
				string   name   = cut > 0 ? rest.Substring(cut + 1).Trim() : "";
				Session? found  = null;
				lock (_sessionLock)
				{
					_allSessions.TryGetValue(target, out found);
				}

				if (found == null || name.Length == 0)
				{
					_transport.Error(sessionId, "Usage: /rename-session <session id> <name>, for a session that exists.");
				}
				else
				{
					found.Rename(name);
					if (!found.Ephemeral)
					{
						SessionService.Save(found.Data);
					}
				}
				break;
			}
			case "test":
			{
				if (_testTask != null && !_testTask.IsCompleted)
				{
					_transport.Status(sessionId, "A /test run is already in progress.");
					break;
				}

				string? filter = spaceIdx >= 0 ? trimmed.Substring(spaceIdx + 1).Trim() : null;
				// Run in the background so the input loop keeps servicing commands (including
				// /quit) while the suite executes. Tracked so a second /test cannot overlap it.
				_testTask = Task.Run(async () =>
				{
					try
					{
						await RunTestsAsync(sessionId, filter, ct);
					}
					catch (OperationCanceledException)
					{
					}
					catch (Exception ex)
					{
						_transport.Error(sessionId, $"/test failed: {ex}");
					}
				}, ct);
				break;
			}
		}
	}

	// ---- /finish (worktree integration) ----

	// Bash script to check whether the worktree's feature branch is fully integrated into the base
	// branch and has no uncommitted changes. Reports PENDING with details or OK with both branch names.
	private const string FinishCheckScript =
		"feat=$(git -C /workspace rev-parse --abbrev-ref HEAD)\n" +
		"base=$(git -C /git rev-parse --abbrev-ref HEAD)\n" +
		"dirty=$(git -C /workspace status --porcelain)\n" +
		"if [ -n \"$dirty\" ]; then echo PENDING; echo \"Uncommitted changes in the worktree:\"; echo \"$dirty\"; exit 0; fi\n" +
		"if ! git -C /git merge-base --is-ancestor \"$feat\" \"$base\"; then\n" +
		"  n=$(git -C /git rev-list --count \"$base\"..\"$feat\" 2>/dev/null)\n" +
		"  echo PENDING; echo \"$n commit(s) on '$feat' are not yet integrated into '$base'.\"; exit 0\n" +
		"fi\n" +
		"echo OK; echo \"$feat\"; echo \"$base\"\n";

	// Bash script to detach the worktree, prune its registration, and delete its merged branch.
	private const string FinishRemoveScript =
		"cd /git\n" +
		"feat=$(git -C /workspace rev-parse --abbrev-ref HEAD)\n" +
		"git worktree remove --force /workspace >/dev/null 2>&1 || true\n" +
		"git worktree prune >/dev/null 2>&1 || true\n" +
		"if git worktree list --porcelain | grep -qx 'worktree /workspace'; then echo 'ERROR: worktree still registered at /workspace.'; exit 1; fi\n" +
		"git branch -d \"$feat\" >/dev/null 2>&1 || true\n" +
		"echo REMOVED\n";

	private async Task FinishAsync(string sessionId, CancellationToken ct)
	{
		if (!Directory.Exists("/git"))
		{
			_transport.Error(sessionId, "/finish is only available inside a Beast worktree container.");
			return;
		}

		if (_testTask != null && !_testTask.IsCompleted)
		{
			_transport.Error(sessionId, "/finish refused: a /test run is still in progress. Wait for it to complete.");
			return;
		}

		ToolResult check = await ShellTools.BashAsync("finish_check", FinishCheckScript, null, string.Empty, ct);
		string[]   lines = check.StdOut.Trim().Length == 0
			? Array.Empty<string>()
			: check.StdOut.Trim().Split('\n');
		string verdict = lines.Length > 0 ? lines[0].Trim() : string.Empty;

		if (verdict != "OK")
		{
			string detail = lines.Length > 1
				? string.Join("\n", lines, 1, lines.Length - 1)
				: "Could not determine worktree status.";
			_transport.Output(sessionId,
				"Cannot finish yet — the worktree is not fully integrated:\n" + detail +
				"\n\nTell the agent that its task is to finish the work (review and approve the changes) or to reset the branch, then run /finish again.");
			return;
		}

		string baseBranch = lines.Length > 2 ? lines[2].Trim() : string.Empty;

		// The check said clean — but a still-running handler could land new commits or edits
		// between that check and the forced worktree removal below. Quiesce every session (and
		// WAIT for the handlers to unwind), then re-check: anything that slipped in while they
		// wound down keeps the worktree alive instead of being destroyed with it.
		if (!await QuiesceAllSessionsAsync("The worktree is being finished.", ct))
		{
			_quiescing = false;
			_transport.Error(sessionId,
				"Aborting /finish: a session did not stop in time. The worktree was left in place; a fresh session has been started.");
			StartReplacementRoot();
			return;
		}

		ToolResult recheck      = await ShellTools.BashAsync("finish_check", FinishCheckScript, null, string.Empty, ct);
		string[]   recheckLines = recheck.StdOut.Trim().Length == 0
			? Array.Empty<string>()
			: recheck.StdOut.Trim().Split('\n');
		if (recheckLines.Length == 0 || recheckLines[0].Trim() != "OK")
		{
			string changed = recheckLines.Length > 1
				? string.Join("\n", recheckLines, 1, recheckLines.Length - 1)
				: "Could not determine worktree status.";
			_quiescing = false;
			_transport.Error(sessionId,
				"Aborting /finish: the worktree changed while sessions were being stopped:\n" + changed +
				"\nThe worktree was left in place. All sessions were stopped; a fresh session has been started.");
			StartReplacementRoot();
			return;
		}

		// No session-file deletion here: Beast deletes the session's whole folder (conversations and
		// logs) once it hears the worktree is finished, so a FAILED removal loses no conversation.
		// Root: removing the worktree deletes what the sandbox made root-owned (the .git pointer, the
		// locked dot-folders, .beast), which the shell user cannot.
		ToolResult remove = await ShellTools.AgentBashAsync("finish_remove", FinishRemoveScript, null, ct);
		if (!remove.StdOut.Contains("REMOVED"))
		{
			string detail = remove.StdErr;
			if (!string.IsNullOrEmpty(remove.StdOut))
			{
				detail = string.IsNullOrEmpty(detail) ? remove.StdOut : detail + "\n" + remove.StdOut;
			}

			_quiescing = false;
			_transport.Error(sessionId, "Failed to remove the worktree:\n" +
				(string.IsNullOrWhiteSpace(detail) ? "(no output)" : detail) +
				"\nAll sessions were stopped; a fresh session has been started.");
			StartReplacementRoot();
			return;
		}

		// The CWD (/workspace) is gone now; move to /git so the process keeps a valid working directory.
		try
		{ Directory.SetCurrentDirectory("/git"); }
		catch { }

		_transport.Output(sessionId, $"Worktree finished and integrated into '{baseBranch}'. Removing it and shutting down.");
		_transport.Status(sessionId, "worktree-finished");
	}

	// ---- Helpers ----

	private async Task RunTestsAsync(string sessionId, string? filter, CancellationToken ct)
	{
		_transport.Status(sessionId, "Running tests...");
		TestContext ctx = new TestContext(_transport);
		LlmServiceTests.Test(ctx);
		ContextBudgetTests.Test(ctx);
		MechanicalCompactionTests.Test(ctx);
		FixJsonTests.Test(ctx);
		await FileToolsTests.TestAsync(ctx);
		ShellToolsTests.Test(ctx);
		await FakeLlmTests.TestAsync(ctx);

		Session? any;
		lock (_sessionLock)
		{
			any = null;
			foreach (Session s in _allSessions.Values)
			{
				any = s;
				break;
			}
		}
		if (any != null)
		{
			await WebToolsTests.TestAsync(ctx, _settings.Settings, _roleService, _transport, any, ct);
		}

		await PerModelLlmTests.TestAsync(ctx, _registry, _roleService, _settings, ct);
		ProtocolSwitchTests.Test(ctx);
		_transport.Output(sessionId, $"=== Tests complete: {ctx.Passed} passed, {ctx.Failed} failed ===");
	}
}