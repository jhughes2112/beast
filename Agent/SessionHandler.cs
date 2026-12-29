using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;


// Drives one session chain to completion. Every session runs the same loop; the differences are
// configured, never discovered: the session itself carries its reply obligation (terminator tool,
// output budget, and work-turn budget, all persisted on BeastSession so they survive save/load
// and travel to compaction successors; root sessions carry none of them), the orchestrator
// resolves the parent linkage from the session id and holds the live completion callback for a
// waiting caller, the Role's tool list declares which capabilities ToolFactory grants, and the
// Role's prompts drive compaction and nudges.
//
// Sessions are never mutated in place. Compaction appends a fresh successor session to the chain
// and the handler advances to it; the reply obligation is handed to the successor while the
// predecessor keeps its full history — registered, saved, and replayable — as forensics. Once a
// session answers its caller, its obligation is cleared: it remains viable for conversation but
// can no longer reply as a tool.
public class SessionHandler
{
	// Advances along the chain when the session compacts.
	private Session     _activeSession;
	private LlmService? _service;
	private string?     _nextModel;
	private bool        _wantsCompact;

	// Set when a drain applies a /reload: the running turn cluster re-fetches its role and rebuilds
	// its toolset before the next LLM call, so the reload reaches tools mid-cluster.
	private bool _toolsStale;

	// Terminator sink written by the tool callback, read after each dispatch round.
	private string? _terminatorValue;
	private bool    _terminatorSucceeded;
	private bool    _terminatorCalled;
	private int     _terminatorTokens;

	// Failure reason recorded when the model could not complete and no fallback was available.
	private string? _lastFailure;

	// Set when every model in the role failed and the session parked on the alert. The next human
	// input retries the whole role list from the top instead of re-hitting the dead service.
	private bool _modelsExhausted;

	// Set while the turn waits out a usage limit that no other model could take over from; the
	// first call that succeeds afterwards announces the resume.
	private bool _waitingOnLimit;

	// The models this turn has failed on and moved off, so a fallback never returns to one of them and
	// the failure report can say how many were tried. Emptied when a turn succeeds.
	private readonly HashSet<string> _modelsTried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	// Set when RollUpCost moved spend into ancestors that have not been saved since.
	private bool _rolledUpUnsaved;

	// Last measured input token count, recorded by the tracer or after each successful turn.
	// Used to compute whether the context window is full without a live model call.
	private int _lastInputTokens;

	// Work budget bookkeeping. A turn is one model response, counted as it lands: the budget used to
	// count turn CLUSTERS, which a model that keeps calling tools never ends, so it could work
	// unbounded. Turns only — wall clock punishes slow models, rate limits, and retries that are not
	// the model's doing.
	private int _workTurns;
	private int _budgetWarnLevel;

	// Grace turns after the budget is spent for the forced terminator to land before the reply is salvaged.
	private const int kMaxWindDownTurns = 5;

	// The output ceiling of a forced terminator turn: room for its thinking and a full report.
	private const int kForcedTurnMaxOutputTokens = 8192;


	// Cancellation scope for the current turn cluster; replaced by ResetScope at each cluster
	// start and after a steering resume. The session's /cancel handler cancels the installed scope.
	private CancellationTokenSource _scope;

	public SessionHandler(Session session)
	{
		_activeSession = session;
		_scope         = new CancellationTokenSource();

		// A session still owing its reply carries on with the budget it had. One that has answered runs free.
		if (session.OwesReply)
		{
			_workTurns       = session.Data.WorkTurns;
			_budgetWarnLevel = session.Data.BudgetWarnLevel;
		}
	}

	// Drives the session chain until shutdown. Answering the caller does not end the run — the
	// session stays alive after its reply so the user can keep interacting with it. replayOnStart
	// is true only for a resumed root (the client has not seen its history yet); fresh children
	// have nothing committed, and revived sessions were already replayed by the restore pass or
	// streamed live.
	public async Task RunAsync(LlmRegistry registry, RoleService roleService, SettingsService settings, ITransportServer transport, ISessionOrchestrator orchestrator, bool replayOnStart, CancellationToken ct)
	{
		// The client is shown how many processes this session has running while the handler drives it.
		SessionProcesses.Track(_activeSession);

		if (replayOnStart)
		{
			_activeSession.ReplayToTransport();
		}

		LlmModel? shownModel = registry.GetModel(_activeSession.Model);
		if (shownModel != null)
		{
			_activeSession.ShowEffort(shownModel);
		}

		_activeSession.SendStats();
		_activeSession.AnnounceToClient();

		// Restored with work still out: that work shows as a running process until the report lands.
		_activeSession.ShowWaitingOnMailbox();

		Role? role = null;

		ResetScope(ct);

		try
		{
			// Handlers run until shutdown or deletion: a session that exists is always serviced.
			// Budgets never end the run — running out of turns while a reply is owed forces the
			// answer out (step 7) and the session continues as a free-floating conversation.
			while (!ct.IsCancellationRequested && !_activeSession.Deleted)
			{
				// 0. Input arriving at a session parked on "every model failed" IS the human retry.
				// Every model in the role gets a fresh chance, starting from the top of the ranked
				// list — rebuilding from the session's model would land on the one that failed last,
				// whose fallback chain has nothing after it.
				if (_activeSession.HasPending)
				{
					RetryExhaustedModels(roleService, registry);
				}

				// 1. Drain pending commands and queued text; refresh role, service, and completions.
				await DrainInput(roleService, registry, transport, ct);
				role = ResolveRole(roleService);

				// Apply a queued /model right away — even when the session then parks idle — so the
				// choice takes visible effect immediately instead of waiting for the next turn.
				ApplyPendingModelSwitch(role, registry);
				RefreshService(role, registry);
				_activeSession.UpdateCompletions(BuildCompletionCandidates(roleService, registry));

				// 2. Compact when requested; the loop continues on the successor session. On failure,
				// drop the service so the next iteration re-selects a model that still fits the
				// conversation — the summarizer runs on throwaway stage sessions and leaves this
				// session's state untouched.
				if (_wantsCompact)
				{
					_wantsCompact = false;
					// User-requested /compact: the successor picks up wherever the predecessor stood,
					// so nothing is injected to restart it — it runs only if the history calls for it.
					if (!await CompactAsync(role, false, registry, roleService, transport, orchestrator, ct))
					{
						_service = null;
					}
				}

				// 3. Wait if there is nothing to do. A model forced by beast --model that cannot serve the role at
				// all (no endpoint has it, or it does not write text) never will, and nothing else may stand in:
				// the turn fails instead of waiting for a model forever.
				if (_service == null && role != null && _activeSession.NeedsAttention() && roleService.ForcedModel.Length > 0
					&& registry.GetMillisecondsUntilAvailable(role) == long.MaxValue)
				{
					// A turn that fails at once: Busy then Idle, so the client sees the input taken and the work over.
					_activeSession.SendBusy();
					_lastFailure = $"the forced model '{roleService.ForcedModel}' cannot run the '{role.Name}' role";
					transport.Alert(_activeSession.Id, ForcedModelProblem(roleService.ForcedModel, role, registry));
					_activeSession.MarkInterrupted();
					_modelsExhausted = true;
					NotifyComplete(role.Name, orchestrator, true);
					_lastFailure = null;
					_activeSession.SendIdle();
					continue;
				}

				if (!_activeSession.NeedsAttention() || _service == null || role == null)
				{
					// Input drained without a turn (a paused session, say) can change what Play would do.
					_activeSession.ReportPlayState();
					await WaitForInputOrModelAsync(ct, role, registry, transport);
					continue;
				}

				// 3.5. Input that landed AFTER this iteration's drain goes back through the drain,
				// never straight into a turn. Racing it in broke visibly with attachments: Beast
				// sends "/attach" then the text as two frames, and a text arriving in the gap
				// between step 1 and here would start a cluster whose flush (correctly) refuses to
				// commit text with unresolved media — so the model was called with NOTHING new,
				// answered its own previous reply, and the user saw an unprompted second response.
				if (_activeSession.HasPending)
				{
					continue;
				}

				// 4. Run one turn cluster.
				_activeSession.EnsureNamedAndAnnounce();
				_activeSession.SendBusy();
				ResetScope(ct);

				// Wind-down only makes sense while the session still owes a reply to force out.
				// Budgets live on the session (part of its reply obligation), so they survive reload,
				// travel to compaction successors, and clear the moment the caller has been answered.
				bool windDown    = _activeSession.OwesReply && BudgetUsed() >= 1.0;
				bool contextFull = false;
				try
				{
					contextFull = await RunTurnClusterAsync(role, windDown, registry, roleService, settings, transport, orchestrator, ct);
				}
				catch (OperationCanceledException) when (_scope.IsCancellationRequested && !ct.IsCancellationRequested)
				{
					Console.Error.WriteLine($"[SessionHandler] Session {_activeSession.Id} turn interrupted between tool calls.");
					_activeSession.MarkInterrupted();
				}
				finally
				{
					_activeSession.ClearSendRequest();
					_activeSession.SetDispatchScope(null);
					_activeSession.SendIdle();
					if (!_activeSession.Ephemeral)
					{
						SaveSession(_activeSession);
					}

					SaveRolledUpCost(orchestrator);
				}

				// 5. Compact when the context filled mid-cluster (the turn was cut short, so the
				// successor resumes). Compaction sizes its work to the summarizing model's own
				// window, so no conversation is too large for it — reaching the failure path means
				// there was no usable model to compact WITH, or that compaction already ran and the
				// result STILL does not fit. Either way only a human can resolve it.
				// A provider can report overflow on a conversation that occupies almost none of its
				// window — a request sized wrong, or a configured window/output ceiling that does not
				// match what the provider actually allows. Compaction has nothing to remove there, and
				// running it anyway is worse than useless: the successor measures SMALLER, so the next
				// request asks for MORE output and is rejected again. That spun out 22 successor
				// sessions in a minute, each one a real API call and a session file. Compaction is only
				// an answer when there is something to compact.
				// A size taken from another provider's copy says nothing about how full this window is, so
				// it cannot be the reason to call an overflow implausible.
				bool compactable = _activeSession.Budget.OverflowPlausible() || SizedFromAnotherCopy(_service);
				if (contextFull && (!compactable || !await CompactAsync(role, true, registry, roleService, transport, orchestrator, ct)))
				{
					transport.Alert(_activeSession.Id, compactable
						? "The context window is full and compaction could not fix it — either no usable model was available to summarize with, or the conversation still does not fit after compacting. Use /model to switch to a model with a larger window, or /compact to retry."
						: $"Model '{_service?.Model.Config.Name ?? _activeSession.Model}' rejected the request as too large, but this conversation fills almost none of its window — compaction cannot fix that. The model's contextWindow or maxOutputTokens in settings.json most likely does not match what the provider really allows. Correct it, then /reload or /model.");
					_service = null;
					if (_lastFailure == null)
					{
						_lastFailure = "the context window filled and compaction could not run";
					}

					// Park until a human actually answers the alert. Dropping the service was not
					// enough on its own: the next iteration rebuilds one from the role, finds the
					// conversation still owing a turn, and runs straight back into the same wall —
					// which, against a provider that rejects instantly, is a spin that emits an
					// alert per pass and grew a session log to hundreds of megabytes before the app
					// died. The latch clears the moment any input arrives, including the /model and
					// /compact the alert asks for.
					_activeSession.MarkInterrupted();
				}

				// 6. Answer the caller at the first terminator call or failure. NotifyComplete clears
				// the reply obligation, so it fires at most once; the session stays alive afterwards
				// to accept new user input.
				if (_terminatorCalled || _lastFailure != null)
				{
					NotifyComplete(role.Name, orchestrator, true);
					_lastFailure      = null;
					_terminatorCalled = false;
				}

				// 7. Out of budget while still owing a reply, and the wind-down grace is spent too:
				// answer the caller now with whatever the session produced (NotifyComplete salvages the
				// last assistant text). The obligation — and with it every budget — is cleared; from here
				// on this is just a session the user can chat with.
				if (_activeSession.OwesReply && BudgetBlown())
				{
					NotifyComplete(role.Name, orchestrator, true);
				}
			}
		}
		catch (OperationCanceledException)
		{
			if (!ct.IsCancellationRequested)
			{
				Console.Error.WriteLine($"[SessionHandler] Session {_activeSession.Id} exited on unexpected OCE.");
			}
		}
		finally
		{
			_scope.Dispose();
			RollUpCost(orchestrator);
			if (!_activeSession.Ephemeral)
			{
				SaveSession(_activeSession);
			}

			SaveRolledUpCost(orchestrator);
			_activeSession.SendIdle();

			// Shutting down is not the end of the work: the obligation stays saved, and the restart carries
			// on with it. Deletion or a handler failure does end it, and the caller hears so.
			if (!ct.IsCancellationRequested)
			{
				NotifyComplete(role?.Name ?? _activeSession.Role, orchestrator, false);
			}

			// The loop only exits on shutdown, deletion, or an unhandled failure. Release the session
			// either way; after a failure with input already queued, hand it straight back to the
			// orchestrator so a fresh handler processes that input rather than leaving it to sit.
			SessionProcesses.Untrack(_activeSession.Id);
			_activeSession.DetachHandler();
			if (!ct.IsCancellationRequested && !_activeSession.Deleted && _activeSession.HasPending)
			{
				orchestrator.EnsureHandler(_activeSession);
			}
		}
	}

	// ---- Turn cluster ----

	// Runs assistant turns and tool dispatch until the model stops calling tools, the user steers,
	// or the run fails. Returns true when the context is full and the caller must compact.
	private async Task<bool> RunTurnClusterAsync(Role role, bool windDown, LlmRegistry registry, RoleService roleService, SettingsService settings, ITransportServer transport, ISessionOrchestrator orchestrator, CancellationToken ct)
	{
		_toolsStale          = false;
		Tool[]  tools        = BuildTools(role, windDown, settings, registry, roleService, orchestrator);
		string? forcedTool   = windDown ? _activeSession.TerminatorName : null;
		bool    contextFull  = false;
		bool    turnComplete = false;

		// Deleted ends the cluster immediately: MarkDeleted wakes a parked handler through the
		// input signal, and without this check the wake would read as steering and run more turns.
		// Paused ends it here too, which is the end of a turn: the last round's tool results are committed.
		while (!turnComplete && !contextFull && !ct.IsCancellationRequested && !_activeSession.Deleted && !_activeSession.Paused)
		{
			// A /reload applied by a drain since the last round: pick up the republished role and
			// rebuild the toolset from live config before the next call. A role that vanished left
			// the service null (see DrainInput), which ends the cluster just below.
			if (_toolsStale)
			{
				_toolsStale    = false;
				Role? reloaded = ResolveRole(roleService);
				if (reloaded != null)
				{
					role  = reloaded;
					tools = BuildTools(role, windDown, settings, registry, roleService, orchestrator);
				}
			}

			// The budget is judged before every call, not just at cluster start: a model that keeps
			// calling tools never ends a cluster, so the loop top alone would never see it spent.
			// Spent forces the terminator; short of that, the countdown warnings fire at 50% and 80%.
			if (!windDown && _activeSession.OwesReply)
			{
				double used = BudgetUsed();
				if (used >= 1.0)
				{
					windDown   = true;
					tools      = BuildTools(role, windDown, settings, registry, roleService, orchestrator);
					forcedTool = _activeSession.TerminatorName;
				}
				else
				{
					WarnIfBudgetLow(used);
				}
			}

			// Reconcile service with any deferred /model switch before each LLM call.
			ApplyPendingModelSwitch(role, registry);
			LlmService? service = _service;
			if (service == null)
			{
				break;
			}

			_activeSession.ShowEffort(service.Model);
			Tool[] offered = WithMemoryTool(service.Seeded ? WithoutHostCommand(tools) : tools);

			contextFull = await CheckContextFullAsync(service, offered, transport, _scope.Token);
			if (contextFull)
			{
				break;
			}

			// No caller-imposed output cap: a session answers at the size its work warrants, and the
			// model's own ceiling (or the window remainder) is the only bound. A forced terminator turn is
			// the exception: its report is short, and a model that loops inside the forced call (thinking
			// confusedly under the server's tool grammar) is stopped there instead of at 32K tokens.
			int            outputCap = forcedTool != null ? kForcedTurnMaxOutputTokens : 0;
			ProtocolResult result    = await service.RunToCompletionAsync(_activeSession, offered, forcedTool, GetCompactionReserve(), outputCap, true, transport, _scope.Token);

			if (result.Outcome == ProtocolCallOutcome.ContextFull)
			{
				contextFull = true;
			}
			else if (result.Outcome == ProtocolCallOutcome.Yielded)
			{
				// A retry backoff was interrupted because input arrived. Drain it here so a queued
				// /model applies at the loop top before the next attempt; not a failure, no fallback.
				await DrainInput(roleService, registry, transport, ct);
			}
			else if (result.Outcome == ProtocolCallOutcome.Interrupted)
			{
				turnComplete = !await TryResumeAfterInterruptAsync(role, roleService, registry, transport, ct);
			}
			else if (result.Outcome != ProtocolCallOutcome.Success)
			{
				string? failure = FallBackOrFail(service, result, role, registry, transport);
				if (failure != null)
				{
					_lastFailure = failure;
					turnComplete = true;

					// Park until a human answers the alert. Keeping the dead service let the next
					// iteration run the same turn again; a down model fails without a network call,
					// so that was a tight loop emitting one alert per pass until the app died.
					_service         = null;
					_modelsExhausted = true;
					_activeSession.MarkInterrupted();
				}
			}
			else
			{
				_modelsTried.Clear();
				if (_waitingOnLimit)
				{
					_waitingOnLimit = false;
					transport.Status(_activeSession.Id, $"Usage limit lifted; resumed on {service.Model.Config.Name}");
					_activeSession.QueryLog.Note($"Usage limit lifted; resumed on {service.Model.Config.Name}");
				}

				// Ahead of the commit, whose save has to include it. A turn of work is one model call,
				// however many turns its tool calls were handed over in.
				if (!result.Payload!.ContinuesModelCall)
				{
					_workTurns++;
				}

				_activeSession.Data.WorkTurns            = _workTurns;
				_activeSession.Data.ContextSizeOfOwnCopy = service.KeepsOwnConversation;
				_activeSession.CommitAssistantTurn(result.Payload!);
				if (result.Payload!.Usage.PromptTokens > 0)
				{
					_lastInputTokens = result.Payload.Usage.PromptTokens;
				}

				// WORKING fills the vacancy: a model that just served a turn becomes the role's
				// sticky preference only when none is set. A turn already in flight when the user
				// typed /model must not clobber that explicit choice before it ever dispatches.
				registry.RecordWorkingModel(role.Name, service.Model.ConfigId);

				bool hasToolCalls;
				try
				{
					hasToolCalls = await ToolDispatch.DispatchAsync(result.Payload!, offered, _activeSession, transport, _scope.Token, service.Seeded);
				}
				catch (OperationCanceledException) when (_scope.IsCancellationRequested && !ct.IsCancellationRequested)
				{
					Console.Error.WriteLine($"[SessionHandler] {role.Name} session {_activeSession.Id} dispatch cancelled.");

					// The assistant turn is already committed, so every tool call it made MUST be
					// answered — a call with no result is a malformed conversation that the strict
					// providers reject outright ("No tool output found for function call …") on the
					// very next request, taking the model down with it. ToolDispatch fills in a
					// cancelled result for each call before it throws; commit those.
					_activeSession.CommitToolResults(result.Payload!);

					turnComplete = !await TryResumeAfterInterruptAsync(role, roleService, registry, transport, ct);
					continue;
				}

				if (hasToolCalls)
				{
					_activeSession.CommitToolResults(result.Payload!);
					orchestrator.NameRoot(_activeSession, WorkText(result.Payload!.ToolCalls));
				}

				// Drain any queued commands (e.g. /model) between tool rounds so they take
				// effect before the next LLM call rather than waiting for the turn to end.
				await DrainInput(roleService, registry, transport, ct);

				turnComplete = TurnComplete(role, windDown, hasToolCalls, result.Payload!);

				// The round's spend (its own completion, tool fees, children's rollups) reaches every
				// ancestor now, not whenever this session next happens to reply or exit.
				RollUpCost(orchestrator);
				_activeSession.SendStats();
			}
		}
		return contextFull;
	}

	// A round's tool calls as text for the namer: each call's name and its arguments.
	private static string WorkText(IReadOnlyList<SemanticToolCall> toolCalls)
	{
		List<string> calls = new List<string>();
		foreach (SemanticToolCall call in toolCalls)
		{
			calls.Add($"{call.Name} {call.ArgumentsJson}");
		}

		return string.Join("\n", calls);
	}

	// The fraction of the work budget spent, 0 when the session has none.
	private double BudgetUsed()
	{
		double used = 0.0;
		if (_activeSession.MaxWorkTurns > 0)
		{
			used = (double)_workTurns / _activeSession.MaxWorkTurns;
		}

		return used;
	}

	// True once the budget is spent AND the wind-down grace after it is too: the forced terminator
	// had its chance and the caller must be answered with whatever exists.
	private bool BudgetBlown()
	{
		return _activeSession.MaxWorkTurns > 0 && _workTurns >= _activeSession.MaxWorkTurns + kMaxWindDownTurns;
	}

	// Injects the countdown warning once per line crossed (50%, then 80%). Skipped while the tail is
	// user text so it never stacks on steering; the level only advances when it is actually sent, so
	// the next round retries.
	private void WarnIfBudgetLow(double used)
	{
		int level = used >= 0.8 ? 2 : (used >= 0.5 ? 1 : 0);
		if (level > _budgetWarnLevel && !TailIsUserMessage())
		{
			_budgetWarnLevel                    = level;
			_activeSession.Data.BudgetWarnLevel = level;
			_activeSession.AddUserMessage(Nudges.BudgetCheck(level == 2 ? 80 : 50, _workTurns, _activeSession.MaxWorkTurns, _activeSession.TerminatorName));
		}
	}

	// Decides whether the turn cluster is finished after a successful assistant round. One policy
	// for every session; terminator behaviour engages only while the session owes a reply.
	private bool TurnComplete(Role role, bool windDown, bool hasToolCalls, ProtocolCallPayload payload)
	{
		bool complete;
		if (_terminatorCalled)
		{
			// The reply is accepted at whatever size it is. Making a subagent rewrite its answer to
			// fit the caller's leftover room degraded the answer to protect a window the caller can
			// simply compact — the caller deals with the size when the reply lands.
			_terminatorTokens = _activeSession.LastTokenUsage?.CompletionTokens ?? 0;
			complete          = true;
		}
		else if (windDown)
		{
			_activeSession.AddUserMessage(Nudges.OutOfTurns(_activeSession.TerminatorName));
			complete = true;
		}
		else if (_activeSession.HasPending)
		{
			// New input arrived mid-round; end the cluster so the boundary drain applies it in order.
			complete = true;
		}
		else if (hasToolCalls && _activeSession.RunningSubagents().Count > 0 && OnlyRefusedWaitCalls(payload))
		{
			// The model asks to wait in the only way it knows: a refused stop_work or collect_report. Its subagents'
			// reports wake it, so ending the turn here gives it the wait it asked for. Feeding back the refusal instead
			// let one orchestrator call stop_work 598 times while its Developer worked.
			_activeSession.QueryLog.Note($"[mailbox] turn ended to wait on {string.Join(", ", _activeSession.RunningSubagents())}: the round made only refused wait calls");
			complete = true;
		}
		else if (hasToolCalls)
		{
			complete = false;
		}
		else
		{
			// Plain response with no tool calls: nudge and end the turn, unless fresh user input
			// already drives the next one. Sessions that owe a reply are always steered back toward
			// the terminator; other sessions only while their work loop is in progress.
			// A session with background jobs running may end its turn to wait for them: their notices wake it,
			// so a nudge now would only spend a turn polling.
			string? nudge = null;
			if (SessionProcesses.HasRunningJobs(_activeSession.Id))
			{
				_activeSession.QueryLog.Note("[jobs] turn ended to wait on background jobs");
			}
			else if (_activeSession.MailboxWaiting)
			{
				// Its delegate's report wakes it, so a nudge now would only spend a turn waiting.
				_activeSession.QueryLog.Note($"[mailbox] turn ended to wait on {_activeSession.Mailbox?.Name}");
			}
			else if (_activeSession.OwesReply)
			{
				nudge = string.IsNullOrEmpty(role.EndOfTurnPrompt)
					? Nudges.ContinueTask(_activeSession.TerminatorName)
					: role.EndOfTurnPrompt;
			}
			else if (_activeSession.WorkInProgress && !string.IsNullOrEmpty(role.EndOfTurnPrompt))
			{
				nudge = role.EndOfTurnPrompt;
			}
			if (nudge != null && !TailIsUserMessage())
			{
				_activeSession.AddUserMessage(nudge);
			}

			complete = true;
		}
		return complete;
	}

	// True when every call of the round is a stop_work or collect_report that was refused, so the round did nothing
	// but ask to wait.
	private static bool OnlyRefusedWaitCalls(ProtocolCallPayload payload)
	{
		bool onlyWait = payload.ToolCalls.Count > 0;
		foreach (SemanticToolCall call in payload.ToolCalls)
		{
			if (call.Name != "stop_work" && call.Name != "collect_report")
			{
				onlyWait = false;
			}
		}

		foreach (ToolResult toolResult in payload.ToolResults)
		{
			if (toolResult.ExitCode == 0)
			{
				onlyWait = false;
			}
		}

		return onlyWait;
	}

	// True when the conversation already ends on user text (e.g. steering committed by the drain),
	// so an end-of-turn nudge would be redundant noise.
	private bool TailIsUserMessage()
	{
		IReadOnlyList<CanonicalMessage> messages = _activeSession.Bundle.Canonical.Messages;
		return messages.Count > 0 && messages[messages.Count - 1] is UserMessage;
	}

	// Estimates headroom and runs a cheap tracer call when close to the limit. Returns true when
	// the context is full and the turn must end in compaction.
	private async Task<bool> CheckContextFullAsync(LlmService service, Tool[] tools, ITransportServer transport, CancellationToken token)
	{
		// The same compaction line the turn's own budget enforces, so this gate and the request
		// sizing can never disagree about whether there is room for another answer.
		bool full      = false;
		int  threshold = ContextBudget.CompactionThreshold(_activeSession.ContextWindow, GetCompactionReserve(), _activeSession.ContextLength);

		// Only text appended since the last measurement counts: everything up to and including the
		// last assistant turn is already inside ContextLength, and unmeasured tool outputs are
		// covered by PendingReserve. Counting the whole history here made the estimate grow without
		// bound and fire the tracer on every turn of a long conversation.
		int pendingBytes = 0;
		IReadOnlyList<CanonicalMessage> messages = _activeSession.Bundle.Canonical.Messages;
		for (int i = messages.Count - 1; i >= 0; i--)
		{
			if (messages[i] is AssistantMessage)
			{
				break;
			}

			if (messages[i] is UserMessage um)
			{
				pendingBytes += System.Text.Encoding.UTF8.GetByteCount(um.Text);
			}
		}
		int estimate = _activeSession.ContextLength + (pendingBytes / 3) + _activeSession.Budget.PendingReserve;

		// A session nobody has measured yet must be counted before it is sized, not after it fails.
		// The chars/3 figure above is a gate, not a number to size a request from: it only decides
		// whether the real count is worth asking for, and on a fresh session — a compaction successor
		// especially — it reads near zero while the conversation holds a full summary. Sizing the
		// request from that produced a max_out of 29492 on top of an uncounted 7438-token prompt,
		// which the provider rejected as overflow, which compacted, which built another unmeasured
		// session. Counting first costs one call and makes every number after it real.
		// A size that describes another provider's own copy of the conversation is no measurement of this one.
		bool unmeasured = (_activeSession.ContextLength <= 0 || SizedFromAnotherCopy(service)) && messages.Count > 0;

		// No new turn begins past the line. A provider-measured size already there is the whole answer:
		// counting again costs a full prefill on a local engine, and could only talk this out of compacting.
		if (_activeSession.ContextLength >= threshold)
		{
			transport.Status(_activeSession.Id, $"Context full ({_activeSession.ContextLength}/{_activeSession.ContextWindow}), compacting...");
			full = true;
		}
		else if (estimate >= threshold || unmeasured)
		{
			TracerResult tracer = await service.RunTracerAsync(_activeSession, tools, null, token);
			if (tracer.Succeeded)
			{
				// TracerResult.InputTokens is the total prompt size (cached included) — adding
				// CachedTokens on top double-counted the cache and compacted prematurely. It lands
				// on the session as well as the budget: the two disagreeing is what let a counted
				// session still report ContextLength 0 to everything that reads it.
				_activeSession.RecordCountedContext(tracer.InputTokens, tracer.CachedTokens);
				_activeSession.Data.ContextSizeOfOwnCopy = service.KeepsOwnConversation;
				_lastInputTokens                         = tracer.InputTokens;
				// Same current-context reading as Session.SendStats. The tracer measured the entire
				// prompt the next call would send, so cached plus the fresh remainder IS the whole
				// context here — including the previous turn's output, which the prompt now contains.
				// Reporting that output again as its own figure would count it twice, so it reads 0
				// until the turn about to start streams its own.
				int tracerFresh = tracer.InputTokens > tracer.CachedTokens ? tracer.InputTokens - tracer.CachedTokens : 0;
				transport.Stats(_activeSession.Id, _activeSession.Model + ReasoningEffort.DisplaySuffix(service.Model.Config.ReasoningEffort), _activeSession.Role,
					tracerFresh, 0,
					_activeSession.TotalCost, _activeSession.ContextWindow, tracer.InputTokens, tracer.CachedTokens, _activeSession.WorkedMs);
				if (_lastInputTokens >= ContextBudget.CompactionThreshold(_activeSession.ContextWindow, GetCompactionReserve(), tracer.InputTokens))
				{
					transport.Status(_activeSession.Id, $"Context full ({_lastInputTokens}/{_activeSession.ContextWindow}), compacting...");
					full = true;
				}
			}
			else if (tracer.ContextBlown
				|| (estimate >= threshold && ProtocolHelpers.IsOverflowStatusCandidate(tracer.HttpStatus) && !ProtocolHelpers.IsAccountError(tracer.ErrorMessage ?? string.Empty)))
			{
				// ContextBlown means the body text matched a known overflow phrasing, which is
				// evidence on its own. The status check is the structural fallback and it rests
				// entirely on the estimate already standing at the compaction threshold: THERE a
				// client rejection is overflow however the server worded it. It says nothing of the
				// kind on a count of a session nobody has measured yet, which is why that case is
				// excluded — reading it as overflow would compact a conversation on no evidence
				// beyond "a request failed". An account error is never overflow either way.
				transport.Status(_activeSession.Id, $"Context exceeds limit ({tracer.ErrorMessage}), compacting...");
				full = true;
			}
		}
		return full;
	}

	// True when the session's size is what a provider holding its own copy reported, and the model about to
	// answer is not that provider: it gets the whole canonical history, which nothing has counted.
	private bool SizedFromAnotherCopy(LlmService? service)
	{
		return service != null && _activeSession.Data.ContextSizeOfOwnCopy && !service.KeepsOwnConversation;
	}

	// Swaps _service to a fallback model when one exists. When none does but the limit lifts at a
	// stated time, swaps to the model that recovers first and lets the turn wait for it. Returns a
	// failure message only when neither is possible and the turn must end.
	private string? FallBackOrFail(LlmService service, ProtocolResult result, Role role, LlmRegistry registry, ITransportServer transport)
	{
		string? failure     = null;
		bool    rateLimited = result.Outcome == ProtocolCallOutcome.TooManyRetries;

		// The model failed this session: if it is still the role's sticky preference, clear it so
		// selection reverts to the ranked pecking order (a failure never wipes a NEWER choice).
		registry.ClearRolePreferredModel(_activeSession.Role, service.Model.ConfigId);

		// PendingReserve covers tool outputs appended since the last measurement — without it a
		// tool-heavy round can pick a fallback model the real conversation no longer fits in.
		int minContext = _activeSession.ContextLength + _activeSession.Budget.PendingReserve + GetCompactionReserve();
		_modelsTried.Add(service.Model.ConfigId);
		LlmService? fallback = registry.CreateFallbackService(service, minContext, role.NoReasoning, _modelsTried);

		// A limit with a stated reset (a subscription's usage window) lifts on its own. The registry
		// already holds every model's backoff, so selection returns whichever role model serves
		// soonest — possibly one above this in the list, past its own limit by now.
		LlmService? waitOn = fallback == null && rateLimited && result.RetryAfter.HasValue ? registry.CreateService(role, string.Empty, minContext, false, registry.SeedOf(_activeSession)) : null;
		if (fallback != null)
		{
			_activeSession.QueryLog.FallbackTransition(service, fallback,
				rateLimited ? "Rate limited after retries" : "Model failed",
				string.IsNullOrEmpty(result.ErrorMessage) ? "(no error message)" : result.ErrorMessage);
			_service = fallback;
			_activeSession.UpdateModel(fallback.Model);
			_activeSession.SendStats();
			string reason = rateLimited && result.ErrorMessage.Length > 0 ? $"Rate limited ({result.ErrorMessage})" : rateLimited ? "Rate limited" : "Model failed";
			transport.Status(_activeSession.Id, $"{reason}; falling back to {fallback.Model.Config.Name}");
		}
		else if (waitOn != null)
		{
			// Nothing to intervene on, so no alert: the cluster carries on, and the next call waits
			// out the backoff before re-submitting the turn. That wait yields to input, so a message
			// or /model still applies at once rather than when the limit lifts.
			DateTimeOffset now     = DateTimeOffset.UtcNow;
			string         resume  = waitOn.AvailableAt > now ? ProtocolHelpers.DescribeReset(waitOn.AvailableAt, now) : "now";
			string         waiting = $"{(result.ErrorMessage.Length > 0 ? result.ErrorMessage : "Rate limited.")} No other model can take over; the turn resumes automatically on {waitOn.Model.Config.Name} {resume}. Send a message or use /model to intervene.";
			_activeSession.QueryLog.Note(waiting);
			_service        = waitOn;
			_waitingOnLimit = true;
			_activeSession.UpdateModel(waitOn.Model);
			_activeSession.SendStats();
			transport.Status(_activeSession.Id, waiting);
		}
		else
		{
			// A rate limit's message is what the provider said about it — for a subscription, the
			// usage of each window and when it resets — so the human can see how long to wait.
			string detail = rateLimited
				? result.ErrorMessage.Length > 0 ? $"Rate limited, and no fallback model is available. {result.ErrorMessage}" : "Rate limited after too many retries, and no fallback model is available."
				: string.IsNullOrEmpty(result.ErrorMessage) ? "Model failed and no fallback model is available." : result.ErrorMessage;
			_activeSession.QueryLog.SessionFailure(_activeSession, service, detail, _modelsTried.Count);
			// Every model in the role is exhausted — nothing the system can do, so raise it loudly and
			// persistently. The advice follows the last failure: credits and keys only when the provider
			// said so, and never for a model that merely failed, which sent people looking at keys that were fine.
			string advice = rateLimited
				? "Wait out the rate limits, or add another model to the role"
				: ProtocolHelpers.IsAccountError(result.ErrorMessage)
					? "Add provider credits or fix the API key in settings.json"
					: "The model itself failed on this conversation; nothing is wrong with the account. Retry, or pick another model with /model";
			transport.Alert(_activeSession.Id,
				$"Every model available to the '{_activeSession.Role}' role has failed ({_modelsTried.Count} tried). Last error: {detail}\n"
				+ $"A human needs to intervene. {advice} — then send a message to retry, or /reload or /model to resume.");
			failure = string.IsNullOrEmpty(result.ErrorMessage) ? "all models failed" : result.ErrorMessage;
		}
		return failure;
	}

	// ---- Compaction ----

	// Compacts the active session into a fresh successor appended to the chain, then advances
	// _activeSession/_service to it. A mechanical elision pass runs first — no LLM call, real user
	// messages kept verbatim — and only when it cannot reclaim enough space does the full staged
	// summarization run. Neither sees a tool round still in flight: unanswered calls are held aside
	// and re-attached once compaction is done. Both successor shapes are headed by the ledger. The
	// reply obligation is handed to the successor — the predecessor can no longer answer as a tool
	// but is otherwise left intact: saved, registered, and replayable as forensics. Returns false
	// when no successor history could be produced or no service was available for the successor.
	// How many recent assistant turns to leave verbatim, tried in order. The first attempt summarizes
	// everything but the last couple of turns — the most reclaimed space — and each retreat hands the
	// summarizer LESS history to fold while keeping more of the recent conversation untouched. So a
	// summarize that cannot complete over the whole backlog is offered a smaller and smaller job
	// instead of simply failing, and whatever it does summarize is replaced wholesale.
	private static readonly int[] kRetreatTurns = new int[] { 2, 4, 8, 16, 32 };

	// Summarizes the conversation up to a retreat point and returns [summary] + the verbatim tail.
	// Keeping the tail is the point: a summary is a description of work, and the model still needs the
	// last few turns as they actually happened to carry on from them. Returns null only when every
	// retreat has been tried and none produced a summary.
	private async Task<List<CanonicalMessage>?> SummarizeWithRetreatAsync(List<CanonicalMessage> settled, Role role, LlmRegistry registry, RoleService roleService, ITransportServer transport, CancellationToken ct)
	{
		List<CanonicalMessage>? seed = null;

		for (int attempt = 0; attempt < kRetreatTurns.Length && seed == null; attempt++)
		{
			int split = MechanicalCompaction.TailStart(settled, kRetreatTurns[attempt]);
			if (split <= 0)
			{
				// The conversation has fewer turns than this retreat keeps, so there is nothing left
				// in front of the tail to summarize. Retreating further can only be emptier still.
				transport.Status(_activeSession.Id, "[Compaction] Nothing left to summarize ahead of the recent turns.");
				break;
			}

			List<CanonicalMessage> prefix = settled.GetRange(    0,                 split);
			List<CanonicalMessage> tail   = settled.GetRange(split, settled.Count - split);

			transport.Status(_activeSession.Id, $"[Compaction] Summarizing everything but the last {kRetreatTurns[attempt]} turns ({prefix.Count} messages)...");
			string? summary = await Summarizer.SummarizeAsync(_activeSession, prefix, role.SummaryPrompt, registry, roleService, transport, ct);

			if (!string.IsNullOrWhiteSpace(summary))
			{
				seed = new List<CanonicalMessage> { new UserMessage(summary!) };
				seed.AddRange(tail);
			}
			else if (attempt + 1 < kRetreatTurns.Length)
			{
				transport.Status(_activeSession.Id, $"[Compaction] That summarize did not complete; retreating to keep the last {kRetreatTurns[attempt + 1]} turns and summarize less.");
			}
		}

		if (seed == null)
		{
			transport.Status(_activeSession.Id, "[Compaction] Summarization could not complete at any retreat point.");
		}

		return seed;
	}

	private async Task<bool> CompactAsync(Role? role, bool resumeWork, LlmRegistry registry, RoleService roleService, ITransportServer transport, ISessionOrchestrator orchestrator, CancellationToken ct)
	{
		bool compacted = false;
		if (role == null)
		{
			transport.Status(_activeSession.Id, "[Compaction] No role available.");
		}
		else if (_activeSession.IsUncompactableSuccessor)
		{
			// Compaction just built this session and it has not managed a single turn since. Whatever
			// rejected its first request will reject the next successor identically, so compacting
			// again only spends a summarizer pass to arrive back here. Fail out to the caller, which
			// parks the session and asks a human for a model that fits.
			transport.Status(_activeSession.Id, "[Compaction] The freshly compacted conversation still does not fit — compacting again cannot help.");
		}
		else
		{
			transport.Status(_activeSession.Id, "[Compaction] Started.");

			// A tool round still in flight is not history yet: neither pass may rewrite half of a
			// call/result pair. Hold that tail aside, compact only the settled prefix, and re-attach
			// the tail verbatim afterwards. Ordinarily the tail is empty — the turn loop commits every
			// result before it ever compacts — but a session restored from an interrupted save, or one
			// the user compacts by hand mid-round, arrives here with calls still open.
			(List<CanonicalMessage> settled, List<CanonicalMessage> pending) = MechanicalCompaction.SplitPending(_activeSession.Data.Messages);
			if (pending.Count > 0)
			{
				transport.Status(_activeSession.Id, $"[Compaction] Holding {pending.Count} in-flight message(s) aside.");
			}

			string                  logPath = CompactionLog.PathFor(_activeSession.Id);
			bool                    resends = _service != null && _service.ResendsThinking;
			CompactionLog           log     = new CompactionLog(logPath);
			List<CanonicalMessage>? seed    = MechanicalCompaction.TryBuild(settled, role.EndOfTurnPrompt,
				_activeSession.ContextLength, _activeSession.ContextWindow, resends, _lastToolChars, log, new Dictionary<string, string>());
			if (seed != null)
			{
				// Only now is it worth paying for summaries of the traces this pass takes out: a full summary
				// would only have folded them away. They add a little back, so if that undoes the pass's
				// savings its references stand alone.
				if (resends)
				{
					Dictionary<string, string> summaries = await ReasoningSummarizer.SummarizeStaleAsync(_activeSession, settled, roleService, registry, transport, ct);
					if (summaries.Count > 0)
					{
						CompactionLog           summarizedLog = new CompactionLog(logPath);
						List<CanonicalMessage>? summarized    = MechanicalCompaction.TryBuild(settled, role.EndOfTurnPrompt,
							_activeSession.ContextLength, _activeSession.ContextWindow, resends, _lastToolChars, summarizedLog, summaries);
						if (summarized != null)
						{
							seed = summarized;
							log  = summarizedLog;
						}
					}
				}

				log.Save();
				transport.Status(_activeSession.Id, "[Compaction] Stale tool traffic elided mechanically; no summarization needed.");
			}
			else if (!string.IsNullOrEmpty(role.SummaryPrompt))
			{
				seed = await SummarizeWithRetreatAsync(settled, role, registry, roleService, transport, ct);
			}
			else
			{
				transport.Status(_activeSession.Id, "[Compaction] No summary prompt available.");
			}

			// The ledger heads both successor shapes: files touched, with ranges, rebuilt fresh
			// from the predecessor's actual tool calls so repeated compactions never stack it up.
			if (seed != null)
			{
				string ledger = MechanicalCompaction.BuildLedger(_activeSession.Data.Messages);
				if (MechanicalCompaction.HasDigest(seed))
				{
					ledger = MechanicalCompaction.WithDigestNote(ledger);
				}

				if (ledger.Length > 0)
				{
					seed.Insert(0, new UserMessage(ledger));
				}

				// The held-aside tail goes back on the end, after everything compaction produced, so
				// the calls sit in the same order the model made them. Any still unanswered is closed
				// with a note — its result is never coming, and a successor carrying an open call is
				// rejected by every protocol on its first request.
				if (pending.Count > 0)
				{
					MechanicalCompaction.CloseOpenCalls(pending);
					seed.AddRange(pending);
				}

				// Compaction interrupted work in progress, so the successor must pick it straight
				// back up. Both shapes now hand over history that can end on satisfied tool results —
				// nothing there asks the model for anything — so a resume message is appended unless
				// the seed already ends on user text. Checked last, once the verbatim tail and any
				// held-aside round are back in place, since those are what the seed ends on.
				if (resumeWork && MechanicalCompaction.NeedsResumePrompt(seed))
				{
					seed.Add(new UserMessage(Nudges.ResumeAfterCompaction()));
				}
			}

			LlmService? service = seed == null ? null : registry.CreateService(role, _activeSession.Model, 0, false, registry.SeedOf(_activeSession));
			if (seed == null || service == null)
			{
				transport.Status(_activeSession.Id, "[Compaction] Failed.");
			}
			else
			{
				Session  predecessor = _activeSession;
				Session? parent      = orchestrator.FindParent(predecessor);

				// Hand the reply obligation (terminator, turn budget) to the successor before the
				// predecessor is saved, so a reload never resurrects two sessions both claiming to
				// answer the same caller.
				string terminatorName = predecessor.TerminatorName;
				int    maxWorkTurns   = predecessor.MaxWorkTurns;
				predecessor.ClearReplyObligation();

				// The session left behind takes the next compaction number, and the successor carries on
				// under the plain name, so the live conversation is the one without a number.
				(string plainName, int legacyNumber) = Session.SplitCompactionNumber(predecessor.DisplayName);
				int compactions                      = Math.Max(predecessor.Data.Compactions, legacyNumber) + 1;
				predecessor.Rename(Session.CompactedName(plainName, compactions));

				// The work and the tasks it handed out report to the successor; taken off before the save below.
				Mailbox?       mailbox = predecessor.ReleaseMailbox();
				List<Mailbox>? tasks   = predecessor.ReleaseTasks();

				predecessor.SetDispatchScope(null);
				predecessor.SendIdle();
				RollUpCost(orchestrator);
				if (!predecessor.Ephemeral)
				{
					SaveSession(predecessor);
				}

				SaveRolledUpCost(orchestrator);

				// A child successor gets the next ID under the same parent; a root successor gets the
				// next root ID. Everything else about the two is identical.
				string successorId;
				if (parent != null)
				{
					successorId = parent.AllocateChildId();
					if (!parent.Ephemeral)
					{
						SessionService.Save(parent.Data);
					}
				}
				else
				{
					successorId = SessionService.AllocateRootId();
				}

				// The successor's history is seeded directly as its message list — the mechanical
				// pass hands over the full elided conversation, the summarize path a single summary
				// message, both possibly headed by the ledger. Seeding the list verbatim (rather
				// than through OnUserMessage) keeps the ledger its own strippable message instead
				// of merging into adjacent user text.
				BeastSession successorData = new BeastSession(successorId, plainName,
					service.Model.ConfigId, role.Name, terminatorName,
					seed, null, 0m, 0, 0, 0, predecessor.Ephemeral);
				successorData.ConferredSeed = predecessor.Data.ConferredSeed;
				successorData.Compactions   = compactions;
				Session successor           = new Session(successorData, role.SystemPrompt, transport, predecessor.IsSubagent);
				successor.InheritUntoldCost(predecessor);

				successor.AdoptMailbox(mailbox);
				successor.AdoptTasks(tasks);

				// The successor carries on the same work, so it takes over whatever the predecessor has running,
				// and the notices of its background jobs.
				SessionProcesses.Inherit(successor, predecessor.Id);

				successor.MarkCompactionSuccessor();
				successor.SetMaxWorkTurns(maxWorkTurns);
				successor.SetCallRole(predecessor.CallRole);

				successor.UpdateModel(service.Model);
				if (predecessor.WorkInProgress)
				{
					successor.BeginWork();
				}

				successor.SetDispatchScope(_scope);

				// Announce the successor like any other new session, then ask the client to show it.
				// Nothing is torn down: compaction ADDS a session, it does not replace one, so the
				// client has nothing to invalidate and everything it already knows stays put. This
				// used to send a SessionReset first, which cleared the client's entire session list —
				// and since only the predecessor was re-announced behind it, every other live session
				// (sibling subagents, predecessors from earlier compactions) vanished from the client
				// while still running in the agent.
				//
				// Only a root asks for focus. A child compaction leaves the user wherever they were
				// looking; the successor simply appears in the tree.
				successor.AnnounceToClient();
				successor.ReplayToTransport();

				// A pause belongs to the conversation, which now continues on the successor.
				if (predecessor.Paused)
				{
					successor.Pause();
					predecessor.ClearPause();
				}

				if (parent == null)
				{
					transport.SessionActivate(successor.Id);
				}
				else
				{
					parent.AddChild(successor);
				}

				if (!successor.Ephemeral)
				{
					SaveSession(successor);
				}

				orchestrator.RegisterSession(successor);

				// The caller waiting on the predecessor (if any) is now waiting on the successor,
				// which inherited the obligation to answer it.
				orchestrator.TransferCompletion(predecessor.Id, successor.Id);

				// This handler now drives the successor. The predecessor gets its own handler right
				// away — every session that exists is serviced — parked on the input wait until the
				// user actually talks to it (its context is full, so an unprompted turn would only
				// trigger another compaction).
				successor.TryAttachHandler();
				predecessor.DetachHandler();
				predecessor.MarkInterrupted();
				predecessor.MarkCompactedAway();
				orchestrator.EnsureHandler(predecessor);

				_activeSession   = successor;
				_service         = service;
				_lastInputTokens = 0;
				transport.Status(predecessor.Id, "[Compaction] Complete.");
				compacted = true;
			}
		}
		return compacted;
	}

	// ---- Input drain ----

	// True when the last measured input token count fills the current model's context window.
	// Recomputed each drain from the stored measurement; clears automatically when the model or
	// conversation changes so /model and /compact always resolve it without a sticky flag.
	private bool IsContextBlocked
	{
		get
		{
			return _lastInputTokens > 0
		&& _activeSession.ContextWindow > 0
		&& _lastInputTokens >= ContextBudget.CompactionThreshold(_activeSession.ContextWindow, GetCompactionReserve(), _lastInputTokens);
		}
	}

	// Drains all pending commands and queued text for any session type.
	// When the context is full, plain text is dropped with a message;
	// /compact and /model are always let through to resolve the blocked state.
	// Also checks the session's NeedsRefresh flag: when set, re-fetches the role
	// and recreates the LlmService so /reload changes propagate immediately.
	private async Task DrainInput(RoleService roleService, LlmRegistry registry, ITransportServer transport, CancellationToken ct)
	{
		if (_activeSession.NeedsRefresh)
		{
			_activeSession.ClearRefresh();
			// Re-fetch role — it may have been modified or removed.
			Role? refreshedRole = ResolveRole(roleService);
			if (refreshedRole == null)
			{
				// The session's role no longer exists in roles.json.
				// Clear service so the handler parks; send a status so the user knows.
				_service = null;
				transport.Status(_activeSession.Id, $"Role '{_activeSession.Role}' no longer exists after reload. This session is orphaned.");
			}
			else
			{
				// Force service recreation so updated model configs (endpoints, etc.)
				// from the reloaded settings take effect.
				_service = null;
				RefreshService(refreshedRole, registry);
				_toolsStale = true;
				_activeSession.SendStats();
				transport.Status(_activeSession.Id, "Configuration reloaded for this session.");
			}
		}

		await DrainPendingAsync(registry, roleService, transport, ct);
	}

	// Resolves every staged file for this turn and commits the user message with whatever the
	// resolution produced: real attachments for a model that can see them, substituted text
	// otherwise. A staged copy that became an attachment is kept — the attachment leaves the
	// context once answered, and the file is how the model looks again — and lives as long as the
	// worktree; every other
	// staged copy is deleted once consumed.
	private async Task DeliverWithAttachmentsAsync(string line, LlmRegistry registry, RoleService roleService, ITransportServer transport, CancellationToken ct)
	{
		// Taken (not read) so they can only ever be applied to this one message.
		List<string> taken = _activeSession.TakePendingAttachments();

		// Only markers whose file actually reached the agent are stripped: a marker the client
		// FAILED to stage stays in the text, so the request for that file is never silently erased.
		HashSet<string> stagedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (string entry in taken)
		{
			int sep = entry.IndexOf('\x01');
			if (sep >= 0)
			{
				stagedPaths.Add(entry.Substring(sep + 1));
			}
		}

		StringBuilder         text        = new StringBuilder(MediaIntake.StripPathMarkers(line, stagedPaths));
		List<MediaAttachment> attachments = new List<MediaAttachment>();
		List<(string Display, MediaKind Kind, string Staged)> unsupported = new List<(string, MediaKind, string)>();

		foreach (string entry in taken)
		{
			int    sep          = entry.IndexOf('\x01');
			string stagedName   = sep >= 0 ? entry.Substring(0, sep) : entry;
			string originalPath = sep >= 0 ? entry.Substring(sep + 1) : string.Empty;

			(string note, MediaAttachment? attachment, string unsupportedDisplay, MediaKind kind) = await MediaIntake.ResolveAsync(
				stagedName, originalPath, _activeSession, registry, ct);

			if (attachment != null)
			{
				attachments.Add(attachment);
			}

			if (note.Length > 0)
			{
				text.Append("\n\n").Append(note);
			}

			if (unsupportedDisplay.Length > 0)
			{
				unsupported.Add((unsupportedDisplay, kind, stagedName));
			}
			else if (attachment == null)
			{
				MediaIntake.DiscardStaged(stagedName);
			}
		}

		// A memory file another session changed since this one's prompt was made.
		string memoryNotes = MemoryFiles.ChangeNotes(_activeSession.Id, _activeSession.SystemPrompt);
		if (memoryNotes.Length > 0)
		{
			text.Append("\n\n").Append(memoryNotes);
		}

		_activeSession.Bundle.OnUserMessage(text.ToString(), attachments);

		// Media the current model cannot take is a human decision, not something to work around.
		// Substituting a description would not give the model what native input gives it — the
		// image tokens the attention heads actually reason over — so say plainly that the wrong
		// model is loaded, and name the ones that would work.
		Role? activeRole = ResolveRole(roleService);
		foreach ((string display, MediaKind kind, string staged) in unsupported)
		{
			transport.Alert(_activeSession.Id, BuildCapabilityAlert(display, kind, registry, activeRole));
			MediaIntake.DiscardStaged(staged);
		}
	}

	// The red banner raised when a dropped file needs a modality the loaded model does not declare.
	// It names the file, what it needs, and the capable models IN THIS ROLE — /model can only
	// switch within the role's list, so suggesting anything outside it hands the user a command
	// that would be refused.
	private static string BuildCapabilityAlert(string display, MediaKind kind, LlmRegistry registry, Role? activeRole)
	{
		string         modality = MediaKinds.Modality(kind);
		List<LlmModel> capable  = activeRole != null
			? MediaKinds.CapableModels(registry, kind, activeRole.Models)
			: new List<LlmModel>();

		if (capable.Count == 0)
		{
			return $"'{display}' needs {modality} input, which the current model does not accept — and no model in this role does either. "
				+ "Enable a capable model in /config, or add one to this role's list in /role, then send it again.";
		}

		StringBuilder names = new StringBuilder();
		foreach (LlmModel model in capable)
		{
			if (names.Length > 0)
			{
				names.Append('\n');
			}

			names.Append("  /model ").Append(model.ConfigId).Append($"   (in:${model.Config.Cost.Input:0.00}/Mtok)");
		}

		return $"'{display}' needs {modality} input and the current model does not accept it, so it was NOT sent.\n"
			+ $"These enabled models do — switch with /model and send it again:\n{names}";
	}

	private async Task DrainPendingAsync(LlmRegistry registry, RoleService roleService, ITransportServer transport, CancellationToken ct)
	{
		while (_activeSession.TryDequeuePending(out string? line))
		{
			if (!line!.StartsWith("/", StringComparison.Ordinal))
			{
				if (IsContextBlocked)
				{
					// The text is dropped, so the media staged for it must go with it — leaving the
					// attachments armed silently glued the old file onto the next unrelated message
					// sent after a /compact or /model resolved the block.
					if (_activeSession.HasPendingAttachments)
					{
						foreach (string entry in _activeSession.TakePendingAttachments())
						{
							int sep = entry.IndexOf('\x01');
							MediaIntake.DiscardStaged(sep >= 0 ? entry.Substring(0, sep) : entry);
						}
					}
					transport.Status(_activeSession.Id, "Context window full — the message (and any attached files) was dropped. Use /compact or /model <id>, then send it again.");
				}
				else
				{
					// Files dropped into the input arrive as /attach lines immediately before the
					// text they belong to, so anything staged is folded into THIS turn.
					if (_activeSession.HasPendingAttachments)
					{
						await DeliverWithAttachmentsAsync(line, registry, roleService, transport, ct);
					}
					else
					{
						_activeSession.Bundle.OnUserMessage(line);
					}

					// New input on a completed session: clear status so the session runs again.
					if (_activeSession.Status != SessionStatus.Ongoing)
					{
						_activeSession.ResumeFromComplete();
					}
				}
				continue;
			}

			string  trimmed  = line.TrimStart('/').Trim();
			int     spaceIdx = trimmed.IndexOf(' ');
			string  verb     = (spaceIdx >= 0 ? trimmed.Substring(0, spaceIdx) : trimmed).ToLowerInvariant();
			string? args     = spaceIdx >= 0 ? trimmed.Substring(spaceIdx + 1).Trim() : null;

			switch (verb)
			{
				case "compact":
					_wantsCompact = true;
					if (_activeSession.Status != SessionStatus.Ongoing)
					{
						_activeSession.ResumeFromComplete();
					}

					break;
				case "model":
					if (args != null)
					{
						QueueModelSwitch(args, roleService, registry, transport);
					}

					break;
				case "effort":
					ApplyEffort(args, registry, transport);
					break;
				case "attach":
					// Staged-file notice from the client: "stagedName\x01originalPath". Held until
					// the message text arrives so the files land on the turn they belong to.
					if (args != null)
					{
						_activeSession.AddPendingAttachment(args);
					}

					break;
				case "resume":
					// Session.Resume already released the session; this line exists to wake it.
					if (!_activeSession.RequestSend())
					{
						transport.Status(_activeSession.Id, "Nothing to resume: the model has already answered.");
					}
					else if (_activeSession.Status != SessionStatus.Ongoing)
					{
						_activeSession.ResumeFromComplete();
					}

					break;
				case "pop":
					// Takes back the last N user messages and all that followed them: how a client edits a sent message,
					// by popping it and sending the new text.
					if (int.TryParse(args, NumberStyles.None, CultureInfo.InvariantCulture, out int count) && _activeSession.PopUserTurns(count))
					{
						_lastInputTokens = 0;
						SaveSession(_activeSession);
					}
					else
					{
						transport.Error(_activeSession.Id, $"/pop {args}: this chat does not have that many messages of yours to take back.");
					}

					break;
				case "help":
					transport.Output(_activeSession.Id, "Commands: /compact, /model <id>, /effort <none|minimal|low|medium|high|max>, /pop <n>, /pause, /resume, /cancel");
					break;
				default:
					transport.Error(_activeSession.Id, $"Unknown command: /{verb}");
					break;
			}
		}
		transport.PendingQueue(_activeSession.Id, _activeSession.PeekAllPending());
	}

	// Reads or sets how hard the CURRENT model thinks. The change belongs to the model, not to this
	// session or its role: every session already using it picks the new level up on its next turn,
	// and it is written to settings so the next run starts there. Applies immediately — unlike
	// /model there is no queue, because nothing about the conversation has to be re-validated.
	//
	// A blank effort reports the setting in force, which is never blank: a loaded model holds none or one
	// of its own options. Only those are accepted, the same choices /config's toggle steps through, so a
	// word the model does not take is refused rather than sent.
	private void ApplyEffort(string? args, LlmRegistry registry, ITransportServer transport)
	{
		LlmModel? model = registry.GetModel(_activeSession.Model);
		if (model == null)
		{
			transport.Error(_activeSession.Id, $"No model is active for this session.");
			return;
		}

		List<string> choices = ReasoningEffort.Choices(model.Config.ReasoningEfforts ?? new List<string>(), model.Config.ThinkingRequired);
		string       source  = model.Config.EffortsListed ? "as its endpoint lists them" : "its protocol's words: its endpoint lists none";
		if (string.IsNullOrEmpty(args))
		{
			transport.Output(_activeSession.Id, $"{model.ConfigId} is thinking at '{model.Config.ReasoningEffort}'. Its choices ({source}): {string.Join(", ", choices)}. Change it with /effort <choice>.");
			return;
		}

		string  word   = args.Trim();
		string? stored = null;
		foreach (string choice in choices)
		{
			if (string.Equals(choice, word, StringComparison.OrdinalIgnoreCase))
			{
				stored = choice;
			}
		}
		if (stored == null)
		{
			transport.Error(_activeSession.Id, $"{model.ConfigId} has no effort '{word}'. Its choices ({source}): {string.Join(", ", choices)}.");
			return;
		}
		bool   saved  = registry.UpdateModelReasoning(model.ConfigId, stored, null, null);
		string suffix = saved ? "saved" : "for this run only — the model has no settings entry to write to";

		// Session carries a cached "(high)" suffix for its committed stat frames, stamped when the
		// model was set. Re-stamp it or this session would keep reporting the level it replaced.
		_activeSession.UpdateModel(model);
		transport.Status(_activeSession.Id, $"{model.ConfigId} now thinks at '{stored}' ({suffix}). It takes effect on the next turn, for every session using this model.");
	}

	// Validates a /model request and queues it; applied before the next LLM call (or immediately
	// when the session is idle). The request is resolved DIRECTLY and never substituted: asking
	// for a model that is down resets its availability and honors the choice, and an unknown or
	// out-of-role model is an error — previously GetModelForRole silently swapped in a different
	// model while the status message still named the one the user asked for.
	private void QueueModelSwitch(string args, RoleService roleService, LlmRegistry registry, ITransportServer transport)
	{
		int       spaceIdx    = args.IndexOf(' ');
		string    modelArg    = spaceIdx >= 0 ? args.Substring(0, spaceIdx) : args;
		Role?     role        = ResolveRole(roleService);
		LlmModel? target      = registry.GetModel(modelArg);
		int       minRequired = _activeSession.ContextLength + GetCompactionReserve();

		bool inRole = false;
		if (role != null && target != null)
		{
			foreach (string id in role.Models)
			{
				if (string.Equals(id, target.ConfigId, StringComparison.OrdinalIgnoreCase))
				{
					inRole = true;
					break;
				}
			}
		}

		if (roleService.ForcedModel.Length > 0)
		{
			transport.Error(_activeSession.Id, $"This run is forced to model '{roleService.ForcedModel}' by beast --model, so /model cannot change it.");
		}
		else if (target == null)
		{
			transport.Error(_activeSession.Id, $"Unknown model: {modelArg}");
		}
		else if (!inRole)
		{
			transport.Error(_activeSession.Id, $"Model '{target.ConfigId}' is not in the '{_activeSession.Role}' role's model list.");
		}
		else if (role != null && !OutputModality.Produces(target.Config.Output, role.Produces))
		{
			transport.Error(_activeSession.Id, $"Model '{target.ConfigId}' produces {string.Join(", ", target.Config.Output)}, and the '{_activeSession.Role}' role needs {role.Produces}.");
		}
		else if (target.Config.ContextWindow <= minRequired)
		{
			transport.Error(_activeSession.Id, $"Model '{target.ConfigId}' context window ({target.Config.ContextWindow}) is too small for the current conversation ({minRequired} tokens needed).");
		}
		else
		{
			// Canonical ConfigId everywhere (not the raw typed arg), so the later ordinal
			// comparisons in the apply and switch-back paths always match. Availability is reset
			// BEFORE anything selects against it — the whole point of an explicit /model on a
			// down model is to force a retry.
			registry.ResetAvailability(target.ConfigId);
			_nextModel = target.ConfigId;
			// Explicit user pick: overwrites the role preference unconditionally. It holds until
			// this model FAILS a dispatch (which clears it back to the pecking order) — an
			// in-flight turn on the old model cannot clobber it (RecordWorkingModel only fills
			// an empty slot).
			registry.SetRolePreferredModel(_activeSession.Role, target.ConfigId);
			_lastInputTokens = 0;
			transport.Status(_activeSession.Id, $"Model queued: {target.ConfigId}");
			if (_activeSession.Status != SessionStatus.Ongoing)
			{
				_activeSession.ResumeFromComplete();
			}
		}
	}

	// Applies a queued /model switch to the session and service, pushing fresh stats so the
	// client's model display reflects the switch the moment it lands.
	private void ApplyPendingModelSwitch(Role? role, LlmRegistry registry)
	{
		if (_nextModel != null)
		{
			if (_service == null || _nextModel != _service.Model.ConfigId)
			{
				LlmModel? target = registry.GetModel(_nextModel);
				if (target != null)
				{
					_activeSession.UpdateModel(target);
					RefreshService(role, registry);
					_activeSession.SendStats();
				}
			}
			_nextModel = null;
		}
	}

	// ---- Tool building ----

	// One toolset builder for every session. Which tools exist is configured by the role's tool
	// list (ToolFactory checks it); the terminator callback is supplied only while the session
	// owes a reply, and ToolFactory picks the matching terminator tool from the role.
	// Size of the tool definitions last sent to the model, which compaction's projection needs to know.
	private int _lastToolChars;

	// A Summarizer job runs on the role its caller made for it; every other session on the role it names.
	private Role? ResolveRole(RoleService roleService)
	{
		return _activeSession.CallRole ?? roleService.GetRole(_activeSession.Role);
	}

	// The same tools on every turn of a session, whatever state it is in: Anthropic and OpenAI both throw away
	// a cached prompt whose tools changed at all, so a list that grows and shrinks pays for the whole prompt
	// again each time. What a state rules out is refused when called instead of being taken off the list:
	// once the budget is spent every tool but the terminator answers with an error (the turn is also forced
	// to the terminator where the protocol can force one), and a subagent that has already reported keeps its
	// terminator, which then says so. A root session never has a terminator, which is just as steady.
	private Tool[] BuildTools(Role role, bool windDown, SettingsService settings, LlmRegistry registry, RoleService roleService, ISessionOrchestrator orchestrator)
	{
		Tool[] full = ToolFactory.BuildForRole(
			settings,
			role,
			registry,
			roleService,
			_activeSession,
			(name, displayName, systemPrompt, userPrompt, jobTools, maxTurns, spawnCt) =>
				orchestrator.RunSummarizerAsync(_activeSession, name, displayName, systemPrompt, userPrompt, jobTools, maxTurns, spawnCt),
			() => _activeSession.BeginWork(),
			() => _activeSession.EndWork(),
			_activeSession.IsSubagent ? Terminate : null,
			orchestrator.HostCommands,
			orchestrator);
		_lastToolChars = MechanicalCompaction.ToolDefinitionChars(full);

		Tool[] offered = new Tool[full.Length];
		for (int i = 0; i < full.Length; i++)
		{
			bool terminator = ToolFactory.IsTerminator(full[i].Definition.Function.Name);
			if (terminator && !_activeSession.OwesReply)
			{
				offered[i] = Refusing(full[i], "Error: you have already delivered your results to the agent that gave you this work, so there is nothing left to return. Answer in plain text instead.");
			}
			else if (terminator && !windDown)
			{
				offered[i] = WaitingOnMailbox(full[i]);
			}
			else if (windDown && !terminator)
			{
				offered[i] = Refusing(full[i], $"Error: your work budget is spent, so this call was not run. The only call left is {_activeSession.TerminatorName}: call it now with your report.");
			}
			else
			{
				offered[i] = full[i];
			}
		}
		return offered;
	}

	// The same tool as the model sees it, answering every call with the reason it cannot run now.
	private static Tool Refusing(Tool tool, string reason)
	{
		return new Tool
		{
			Definition = tool.Definition,
			Handler    = (args, toolCallId, ct, transport, sessionId, maxOutputTokens) => Task.FromResult(new ToolResult(toolCallId, string.Empty, reason, 1, 0))
		};
	}

	// The terminator, refused while work this session handed out has not reported back yet. Checked when it
	// is called, since the work may have been handed out earlier in the same round of turns.
	private Tool WaitingOnMailbox(Tool tool)
	{
		return new Tool
		{
			Definition = tool.Definition,
			Handler    = (args, toolCallId, ct, transport, sessionId, maxOutputTokens) =>
			{
				Mailbox? mailbox = _activeSession.Mailbox;
				string   refusal = mailbox == null ? string.Empty
					: mailbox.Delivered ? $"Error: {mailbox.Name}'s report is waiting for you and has not been read. Call collect_report first."
					: $"Error: {mailbox.Name} is still working on what you gave it. End your turn and wait: you will be told when its report is ready to collect.";
				return refusal.Length > 0
					? Task.FromResult(new ToolResult(toolCallId, string.Empty, refusal, 1, 0))
					: tool.Handler(args, toolCallId, ct, transport, sessionId, maxOutputTokens);
			}
		};
	}

	// A seeded run keeps to its sandbox: a command on the user's own machine sees another clock and another
	// machine's state, and can stop to ask a human.
	private static Tool[] WithoutHostCommand(Tool[] tools)
	{
		List<Tool> kept = new List<Tool>(tools.Length);
		foreach (Tool tool in tools)
		{
			if (tool.Definition.Function.Name != "host_command")
			{
				kept.Add(tool);
			}
		}
		return kept.ToArray();
	}

	// A history holding compaction records declares the record's name, so a model copying one is answered
	// instead of the request failing on a server that only lets declared tools be called.
	private Tool[] WithMemoryTool(Tool[] tools)
	{
		Tool[] offered = tools;
		if (MechanicalCompaction.HasMemoryCalls(_activeSession.Bundle.Canonical.Messages))
		{
			offered = new Tool[tools.Length + 1];
			tools.CopyTo(offered, 0);
			offered[tools.Length] = MechanicalCompaction.MemoryTool();
		}

		return offered;
	}

	// Terminator tool callback: records the reply so the loop can deliver it to the caller. Every
	// terminator tool shares this shape — a success flag and an output string.
	private void Terminate(bool success, string output)
	{
		_terminatorSucceeded = success;
		_terminatorValue     = output;
		_terminatorCalled    = true;
	}

	// ---- Steering / idle waits ----

	// Installs a fresh dispatch cancellation scope linked to the ancestor token, replacing (and
	// disposing) the previous one. Clears the session's reference first so /cancel never races a
	// disposed scope.
	private void ResetScope(CancellationToken ct)
	{
		_activeSession.SetDispatchScope(null);
		_scope.Dispose();
		_scope = CancellationTokenSource.CreateLinkedTokenSource(ct);
		_activeSession.SetDispatchScope(_scope);
	}

	// Parks the session until the user sends steering input after a direct /cancel, then installs
	// a fresh scope, re-drains input, and refreshes the service. Returns false when the wait is
	// cancelled by an ancestor or shutdown.
	private async Task<bool> TryResumeAfterInterruptAsync(Role? role, RoleService roleService, LlmRegistry registry, ITransportServer transport, CancellationToken ct)
	{
		bool resumed = false;
		_activeSession.SendIdle();
		try
		{
			// Wait until REAL input is queued. The input semaphore can hold a stale permit: any
			// line delivered while the turn was running signals it, and the mid-turn drains consume
			// the queue without consuming the permit. Without the HasPending check a single Escape
			// appeared not to stop the agent — the park woke instantly on the stale permit and the
			// turn resumed, until a second Escape found the semaphore empty and actually parked.
			// A deletion also releases this wait; it must read as "do not resume", not as steering.
			// A paused session (F9) waits on through whatever arrives — a job's notice, a delegate's report —
			// until something unpauses it: the user's text, or play.
			for (; ; )
			{
				await _activeSession.WaitForInputAsync(ct);
				if (ct.IsCancellationRequested || _activeSession.Deleted)
				{
					break;
				}

				if (_activeSession.HasPending && !_activeSession.Paused)
				{
					resumed = true;
					break;
				}
			}
		}
		catch (OperationCanceledException)
		{
		}

		if (resumed)
		{
			_activeSession.SendBusy();
			ResetScope(ct);
			await DrainInput(roleService, registry, transport, ct);
			RefreshService(role, registry);
		}
		return resumed;
	}

	// Waits for input or until the model becomes available again, whichever comes first.
	// When the model is immediately available, waits on the input signal so the loop always
	// has a real async yield point — without it the loop spins synchronously and starves other
	// async tasks (including the transport read loop that delivers user input).
	private async Task WaitForInputOrModelAsync(CancellationToken ct, Role? role, LlmRegistry registry, ITransportServer transport)
	{
		long waitMs = role != null ? registry.GetMillisecondsUntilAvailable(role) : 1000;

		// A session with no work waits for input whether or not a model is ready: a backing-off model is no news to an idle
		// chat, and reporting it each pass filled the client's status line with "waiting 1s" while nothing waited.
		if (waitMs == 0 || !_activeSession.NeedsAttention())
		{
			// Model is ready or not needed; block until the user sends input. This is the normal idle path
			// and must be a real await so other continuations (transport receive, etc.) can run.
			try
			{ await _activeSession.WaitForInputAsync(ct); }
			catch (OperationCanceledException) { }
			return;
		}

		int delayMs = waitMs == long.MaxValue ? 60000 : (int)Math.Min(waitMs, int.MaxValue);
		transport.Status(_activeSession.Id, waitMs == long.MaxValue
			? "No Models Available"
			: $"No Models Available, waiting {(int)Math.Ceiling(waitMs / 1000.0)}s");

		using CancellationTokenSource waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
		Task waitTask                         = _activeSession.WaitForInputAsync(waitCts.Token);
		await Task.WhenAny(Task.Delay(delayMs, ct), waitTask);
		waitCts.Cancel();
		try
		{ await waitTask; }
		catch (OperationCanceledException) { }
	}

	// ---- Helpers ----

	// Why the model forced by beast --model cannot run the role, with the enabled models that could.
	private static string ForcedModelProblem(string forced, Role role, LlmRegistry registry)
	{
		List<string> serving = new List<string>();
		foreach ((string id, LlmModel candidate) in registry.SnapshotModels())
		{
			if (OutputModality.Produces(candidate.Config.Output, role.Produces))
			{
				serving.Add(id);
			}
		}
		serving.Sort(StringComparer.OrdinalIgnoreCase);

		LlmModel? model = registry.GetModel(forced);
		string    why;
		if (model == null)
		{
			why = $"--model '{forced}' is not an enabled model.";
		}
		else if (!OutputModality.Produces(model.Config.Output, role.Produces))
		{
			why = $"--model '{model.ConfigId}' produces {string.Join(", ", model.Config.Output)}, and the '{role.Name}' role needs {role.Produces}.";
		}
		else
		{
			why = $"--model '{model.ConfigId}' is down: it failed in a way retrying will not fix.";
		}

		string choices = serving.Count > 0 ? $"Models that can run the '{role.Name}' role:\n  {string.Join("\n  ", serving)}" : $"No enabled model can run the '{role.Name}' role.";
		return $"{why}\n{choices}";
	}

	private static bool ListsModel(Role role, string configId)
	{
		bool listed = false;
		foreach (string id in role.Models)
		{
			listed |= string.Equals(id, configId, StringComparison.OrdinalIgnoreCase);
		}

		return listed;
	}

	// Ensures _service matches the session's model and is healthy; creates a replacement when it
	// is missing, down, or pointing at a different model. Keeps the old service when creation fails.
	// There is no switch-back to an earlier explicit choice: WORKING is preferred — whatever model
	// is currently serving stays, and each successful turn records it as the role's preference.
	// A service on a model the role no longer lists (beast --model forced another) is dropped even when nothing
	// replaces it: keeping it would be a fallback the role does not allow.
	private void RefreshService(Role? role, LlmRegistry registry)
	{
		bool unlisted = _service != null && role != null && !ListsModel(role, _service.Model.ConfigId);
		if (_service == null || _service.IsDown || _service.Model.ConfigId != _activeSession.Model || unlisted)
		{
			int         minCtx     = _activeSession.ContextLength + GetCompactionReserve();
			LlmService? newService = registry.CreateService(role, _activeSession.Model, minCtx, false, _activeSession.Data.ConferredSeed);
			if (newService != null)
			{
				_activeSession.UpdateModel(newService.Model);
				_service = newService;
			}
			else if (unlisted)
			{
				_service = null;
			}
		}
	}

	// Resets the role's models and rebuilds the service from the top of the ranked list when the
	// session is parked on exhausted models. A fresh handler has no flag, so a role whose every
	// model is down counts as exhausted too — otherwise new input would wait on it forever.
	private void RetryExhaustedModels(RoleService roleService, LlmRegistry registry)
	{
		Role? role = ResolveRole(roleService);
		if (role != null && (_modelsExhausted || registry.GetMillisecondsUntilAvailable(role) == long.MaxValue))
		{
			_modelsExhausted = false;
			_modelsTried.Clear();
			registry.ResetRoleAvailability(role);
			LlmService? retry = registry.CreateService(role, "", _activeSession.ContextLength + GetCompactionReserve(), false, _activeSession.Data.ConferredSeed);
			if (retry != null)
			{
				_activeSession.UpdateModel(retry.Model);
				_service = retry;
			}
		}
	}

	private int GetCompactionReserve()
	{
		return Math.Min((int)(_activeSession.ContextWindow * 0.1), 7500);
	}

	private void SaveSession(Session session)
	{
		// A deleted session must never be written again — its files were just removed, and a
		// late save from a still-unwinding handler would silently resurrect them.
		if (session.Deleted)
		{
			return;
		}

		if (session.InferDisplayName())
		{
			session.AnnounceToClient();
		}

		SessionService.Save(session.Data);
	}

	private List<string> BuildCompletionCandidates(RoleService roleService, LlmRegistry registry)
	{
		List<string> candidates  = new List<string> { "/compact", "/clear", "/config", "/role", "/reload", "/model", "/pop", "/pause", "/resume", "/finish", "/help" };
		Role?        activeRole  = ResolveRole(roleService);
		LlmModel?    activeModel = activeRole != null
			? registry.GetModelForRole(activeRole, _activeSession.Model, _activeSession.ContextLength + GetCompactionReserve())
			: null;
		if (activeRole != null)
		{
			string       currentModelId = activeModel != null ? activeModel.ConfigId : _activeSession.Model + " (not available)";
			List<string> enabledModels  = registry.GetEnabledModelsForRole(activeRole);
			if (!string.IsNullOrEmpty(currentModelId) && enabledModels.Contains(currentModelId))
			{
				candidates.Add("/model " + currentModelId + ModelPricingLabel(currentModelId, registry));
			}

			foreach (string modelId in enabledModels)
			{
				if (modelId == currentModelId)
				{
					continue;
				}

				candidates.Add("/model " + modelId + ModelPricingLabel(modelId, registry));
			}
		}
		return candidates;
	}

	// The completion label for one model: what it costs, and what it can actually take as input.
	// Capabilities belong here because /model is the switch a user reaches for when the model in
	// front of them cannot read what they just dropped in.
	private string ModelPricingLabel(string modelId, LlmRegistry registry)
	{
		LlmModel? model = registry.GetModel(modelId);
		if (model == null)
		{
			return string.Empty;
		}

		CostConfig cost  = model.Config.Cost;
		string     label = $"  in:${cost.Input:0.00} out:${cost.Output:0.00} /Mtok";

		string modalities = ModalityLabel(model.Config);
		if (modalities.Length > 0)
		{
			label += "  " + modalities;
		}

		return label;
	}

	// Non-text input modalities, named rather than abbreviated: this shows up in a completion list
	// where there is room, and "image" reads better than a letter code.
	private static string ModalityLabel(ModelConfig config)
	{
		string label = string.Empty;
		foreach (string input in config.Input)
		{
			if (string.Equals(input, "text", StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			label = label.Length == 0 ? input.ToLowerInvariant() : label + "," + input.ToLowerInvariant();
		}
		return label.Length == 0 ? string.Empty : "+" + label;
	}

	// Answers the caller once: delivers the terminator result, a failure report, or the salvaged
	// last assistant text, then clears the session's reply obligation — it remains viable for
	// conversation but can no longer respond as a tool. A no-op when no reply is owed, which is
	// what makes it safe to call from both the turn loop and the run's finally.
	// markStatus stamps the persisted termination status (Success/Failure) at the moment the reply
	// is delivered — this is the single place a struck-off session is labeled, so the caller moving
	// on (even to a replacement subagent) always leaves the session's fate visible and serialized.
	// The shutdown unwind passes false: a session unloaded mid-work is marked Incomplete by the
	// restore pass instead, and must not read as a deliberate failure.
	private void NotifyComplete(string roleName, ISessionOrchestrator orchestrator, bool markStatus)
	{
		if (_activeSession.OwesReply)
		{
			bool   ok;
			string output;
			int    tokens = _terminatorTokens;

			if (_terminatorCalled)
			{
				ok     = _terminatorSucceeded;
				output = _terminatorValue ?? string.Empty;
			}
			else
			{
				string salvaged = LastAssistantText();
				if (!string.IsNullOrEmpty(_lastFailure))
				{
					ok     = false;
					output = string.IsNullOrEmpty(salvaged)
						? $"The {roleName} subagent could not finish: {_lastFailure}."
						: $"The {roleName} subagent could not finish: {_lastFailure}.\n\nLast progress before it stopped:\n{salvaged}";
				}
				else if (string.IsNullOrEmpty(salvaged))
				{
					ok     = false;
					output = "The subagent finished without returning a result.";
				}
				else
				{
					ok     = true;
					output = salvaged;
					tokens = _activeSession.LastTokenUsage?.CompletionTokens ?? _terminatorTokens;
				}
			}

			// The session's duties are over one way or the other; persist how it ended so the F10
			// tree and status bar show it, and a reload remembers it without re-deriving. Leave the
			// delegation loop too — a struck-off session must not keep getting end-of-turn nudges
			// to continue work its caller has already written off.
			if (markStatus)
			{
				_activeSession.SetTerminationStatus(ok ? SessionStatus.Success : SessionStatus.Failure);
				_activeSession.EndWork();
			}

			// Bill the parent before the caller resumes so its cost display is current at the
			// moment the tool result lands.
			RollUpCost(orchestrator);
			_activeSession.ClearReplyObligation();
			RollUpCost(orchestrator);

			// Its work is over, so is everything it left running: a background job, a server, a browser.
			SessionProcesses.End(_activeSession.Id);

			orchestrator.CompleteSession(_activeSession.Id, ok, Session.WithCost(output, _activeSession.TakeUntoldCost()), tokens);
			if (!_activeSession.Ephemeral)
			{
				SaveSession(_activeSession);
			}

			SaveRolledUpCost(orchestrator);
		}
	}

	// Rolls the active session's unreported spend up the whole ancestor chain, after every round and
	// again at reply, compaction hand-off and handler exit. It does not stop at the parent: an idle
	// parent (a human re-prompting a finished subagent) runs no turn of its own to pass the spend
	// on, so each ancestor forwards its own unreported remainder and refreshes its display. Moves
	// money in memory only; SaveRolledUpCost persists it at the session's own save points. Working time
	// travels with it, and moves even when the money does not, since a local model costs nothing. A session
	// still working for its caller holds its time until it replies: that is when a call returns what it worked.
	private void RollUpCost(ISessionOrchestrator orchestrator)
	{
		Session  child  = _activeSession;
		Session? parent = orchestrator.FindParent(child);
		bool     moved  = true;
		while (parent != null && moved)
		{
			decimal cost = child.ReportCostTo(parent);
			long    work = child.OwesReply ? 0 : child.ReportWorkTo(parent);
			moved        = cost != 0m || work != 0;
			if (moved)
			{
				_rolledUpUnsaved = true;
				parent.SendStats();
				child  = parent;
				parent = orchestrator.FindParent(child);
			}
		}
	}

	// Saves every ancestor that received rolled-up spend. Called right after the active session is
	// saved, so a reload finds the reported markers and the totals that received them in agreement.
	private void SaveRolledUpCost(ISessionOrchestrator orchestrator)
	{
		if (_rolledUpUnsaved)
		{
			_rolledUpUnsaved  = false;
			Session? ancestor = orchestrator.FindParent(_activeSession);
			while (ancestor != null)
			{
				if (!ancestor.Ephemeral && !ancestor.Deleted)
				{
					SessionService.Save(ancestor.Data);
				}

				ancestor = orchestrator.FindParent(ancestor);
			}
		}
	}

	private string LastAssistantText()
	{
		IReadOnlyList<CanonicalMessage> messages = _activeSession.Data.Messages;
		for (int i = messages.Count - 1; i >= 0; i--)
		{
			if (messages[i] is AssistantMessage am && !string.IsNullOrWhiteSpace(am.Text))
			{
				return am.Text;
			}
		}
		return string.Empty;
	}
}