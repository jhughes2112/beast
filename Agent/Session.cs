using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;


// Stateful adapter over BeastSession. Owns all mutation of conversation state.
// One Session = one independent conversation thread with its own bundle, queues, and turn CTS.
//
// Callers load/save BeastSession (pure data), wrap it in Session, then talk to Session only.
// SessionRunner drives the LLM; Session provides BeginTurn/EndTurn lifecycle hooks and exposes
// Bundle so SessionRunner can pass it through to LlmService.
// systemPrompt is applied once at construction. For sessions loaded from disk the prompt is
// already in Messages; pass string.Empty to skip re-injection.
public class Session
{
	private readonly BeastSession     _data;
	private readonly ListenerBundle   _bundle;
	private readonly ITransportServer _transport;
	private readonly ContextBudget    _budget = new ContextBudget();

	// Single ordered queue of pending inbound lines: plain user text and slash commands interleaved
	// in arrival order. /cancel is never queued — Deliver handles it immediately. Both the turn-boundary
	// drain and the mid-turn checkpoint pull from this one queue, so commands and steering text are
	// picked up with identical timing.
	private readonly ConcurrentQueue<string> _pending = new ConcurrentQueue<string>();

	// Serializes every change to _pending, so /unqueue can take the queue apart and put it back without a
	// line arriving or leaving halfway through. Emptiness checks still read the queue directly.
	private readonly object _pendingLock = new object();

	// The queue entries the user typed, oldest first, so /unqueue can take back all of them and nothing
	// else (a nudge or a late tool result shares the queue). Compared by reference: equal text from
	// anywhere else is not theirs. Guarded by _pendingLock.
	private readonly List<string> _clientTexts = new List<string>();

	// Last known termination status. Ongoing while busy; updated by SetTerminationStatus.
	// Initialized from BeastSession.TerminalStatus so reloaded sessions reflect their prior state.
	private SessionStatus _status = SessionStatus.Ongoing;

	private readonly SemaphoreSlim            _inputSignal = new SemaphoreSlim(0, 1);
	private          CancellationTokenSource? _turnCts;
	// The whole-turn cancellation scope owned by the runner. Unlike _turnCts (alive only for the duration of a
	// single LLM call), this spans the entire turn including the tool-dispatch rounds between LLM calls, so a
	// /cancel that arrives while a tool is running still interrupts it instead of being dropped.
	private CancellationTokenSource? _dispatchCts;
	private bool                     _isSubagent;

	// " (high)" style suffix for the active model's reasoning level, shown after the model name in stats.
	// Set by UpdateModel each turn; empty until the first turn or when thinking is off.
	private string _modelDisplaySuffix = string.Empty;

	// Concurrent: parallel assign_work tool calls add children from different threads while the
	// transport delivery path enumerates the set to route messages into the subtree.
	private readonly ConcurrentDictionary<string, Session> _children = new ConcurrentDictionary<string, Session>(StringComparer.Ordinal);

	public SessionLogger QueryLog { get; }

	// Set when a turn is interrupted; cleared when new user text arrives via AddUserMessage.
	// NeedsAttention() returns false while set, so the idle loop waits for real new input.
	private bool _interruptedAndWaiting = false;

	// Set by /pause: the turn in flight finishes, tool results included, and no further turn starts until
	// /resume or new text from the user. Unlike the interrupted wait, messages the session sends itself
	// (nudges, a subagent's reply) do not clear it, or a paused session would restart on its own.
	// Runtime-only, like the wait: a restored session is parked anyway.
	private volatile bool _paused = false;

	// Set by an explicit /resume on a conversation ending in tool results, which NeedsLlmAttention reads as
	// settled: normally the turn loop carries them straight to the next call, and a terminator's result
	// really is the end. Asking to resume says they are not, so the next cluster sends them.
	private bool _sendRequested = false;

	// What the client was last told about /resume, so it can offer Play only where Play would do something.
	private volatile bool _canContinue = false;

	// Set on a compaction predecessor: the conversation carries on in its successor, and an unprompted turn
	// here would only trigger another compaction. Talking to it still works.
	private volatile bool _compactedAway = false;

	// True while the session is in a delegation loop: assign_work sets it, stop_work clears it. While set,
	// the runner re-injects the role's end-of-turn prompt after a no-tool-call turn (so the session is asked
	// to delegate more or stop) and exposes the stop_work tool. Runtime-only state, not persisted; a resumed
	// or switched-in session starts out of the loop, and compaction carries it forward explicitly.
	private bool _workInProgress = false;

	// Set by the orchestrator's /reload command to signal the handler to re-fetch its role and
	// recreate its LlmService on the next loop iteration. Checked in DrainInput, cleared after
	// processing. The flag survives the idle wait because it is not tied to the pending queue.
	private bool _needsRefresh;

	// Last completions payload sent; compared each update to suppress redundant frames.
	private string _completionsJson = string.Empty;

	// Expose raw data only for persistence (SessionService.Save). All other access goes through
	// the typed properties and methods below.
	public BeastSession Data
	{
		get
		{
			return _data;
		}
	}

	public string Id
	{
		get
		{
			return _data.Id;
		}
	}

	public string DisplayName
	{
		get
		{
			return _data.DisplayName;
		}
	}

	public string Model
	{
		get
		{
			return _data.Model;
		}
	}

	public int ContextWindow
	{
		get
		{
			return _data.ContextWindow;
		}
	}

	public string Role
	{
		get
		{
			return _data.Role;
		}
	}

	public bool Ephemeral
	{
		get
		{
			return _data.Ephemeral;
		}
	}

	public bool IsSubagent
	{
		get
		{
			return _isSubagent;
		}
	}

	public bool IsEmpty
	{
		get
		{
			return string.IsNullOrEmpty(_data.DisplayName);
		}
	}

	public int ContextLength
	{
		get
		{
			return _data.CurrentContextSize;
		}
	}

	public TokenUsageInfo? LastTokenUsage
	{
		get
		{
			return _data.LastTokenUsage;
		}
	}

	public decimal TotalCost
	{
		get
		{
			return _data.TotalCost;
		}
	}

	public long WorkedMs
	{
		get
		{
			lock (_costLock)
			{
				return _data.WorkedMs;
			}
		}
	}
	public int CumulativeInputTokens
	{
		get
		{
			return _data.CumulativeInputTokens;
		}
	}

	public int CumulativeOutputTokens
	{
		get
		{
			return _data.CumulativeOutputTokens;
		}
	}

	// Central token accounting for the context window. LlmService configures it at turn start and
	// queries it for completion sizing and tool-response reservations.
	public ContextBudget Budget
	{
		get
		{
			return _budget;
		}
	}

	// The status the client should display: a session that has not terminated but still owes its
	// caller a reply reads as Working, distinct from a free-floating Ongoing conversation.
	private SessionStatus EffectiveStatus
	{
		get
		{
			return _status == SessionStatus.Ongoing && OwesReply ? SessionStatus.Working : _status;
		}
	}

	// Sends current session stats and termination status to the client.
	//
	// The token counts describe THIS conversation's current context, not the session's lifetime
	// totals: cached + fresh input + output is exactly what the provider processed last turn, which
	// is the context the next turn starts from — so the three numbers add up to the fullness figure
	// shown beside them. Cost and working time are the lifetime numbers, and they alone roll up child
	// sessions.
	public void SendStats()
	{
		int cachedTokens = _data.LastTokenUsage?.CachedTokens ?? 0;
		int inputTokens  = (_data.LastTokenUsage?.PromptTokens ?? 0) - cachedTokens;
		int outputTokens = _data.LastTokenUsage?.CompletionTokens ?? 0;
		_transport.Stats(_data.Id, _data.Model + _modelDisplaySuffix, _data.Role,
			inputTokens, outputTokens,
			_data.TotalCost, _data.ContextWindow, _data.CurrentContextSize, cachedTokens, WorkedMs);
		_transport.SessionStatus(_data.Id, EffectiveStatus.ToString());
	}

	// Updates the tab-completion candidates. Serializes to JSON and sends over transport only when
	// the candidate list has changed since the last call.
	public void UpdateCompletions(List<string> candidates)
	{
		string json = System.Text.Json.JsonSerializer.Serialize(candidates, BeastJson.Compact.ListString);
		if (string.Equals(json, _completionsJson, StringComparison.Ordinal))
		{
			return;
		}

		_completionsJson = json;
		_transport.Completions(_data.Id, json);
	}

	public Session(BeastSession data, string systemPrompt, ITransportServer transport, bool isSubagent)
	{
		_data       = data;
		_transport  = transport;
		_isSubagent = isSubagent;
		QueryLog    = new SessionLogger(data.Id);
		_bundle     = new ListenerBundle(
			new CanonicalConversation(data.Messages),
			new ListenerTransport(_transport, data.Id));
		// Persist the system prompt to canonical only — never emit it to the transport here. Display is
		// owned by ReplayToTransport (called on every display path), so emitting at construction too would
		// show the prompt twice on a fresh conversation. The active protocol rehydrates it from canonical.
		if (!string.IsNullOrEmpty(systemPrompt))
		{
			_bundle.Canonical.OnSystemMessage(systemPrompt);
		}

		if (Enum.TryParse(data.TerminalStatus, out SessionStatus persisted))
		{
			_status = persisted;
		}

		ProtocolChatCompletions.SkipXmlCallIdsIn(data.Messages);
	}

	// Monotonically increasing counter for child session IDs, rooted at this session's ID.
	// Session.AllocateChildId() increments this and returns "{Id}_{n}".
	// Backed by BeastSession.ChildCounter so the counter survives reload — a re-entered worktree
	// must not reuse a child ID that was already issued to another session.
	private int _childCounter;

	// ---- Child ID allocation ----

	// Guards allocation so the persisted counter only ever moves forward: with a bare interlocked
	// increment, two parallel allocations could write ChildCounter back in reverse order (2 then 1),
	// and a reload would re-issue an ID already given out.
	private readonly object _childIdLock = new object();

	// Allocates a unique child session ID rooted at this session's ID.
	// IDs form a path: "parentId_N" where N increments from 1.
	public string AllocateChildId()
	{
		int n;
		lock (_childIdLock)
		{
			// Seed from the persisted counter so a reloaded session continues past any IDs already issued.
			if (_data.ChildCounter > _childCounter)
			{
				_childCounter = _data.ChildCounter;
			}

			n                  = ++_childCounter;
			_data.ChildCounter = n;
		}
		return $"{_data.Id}_{n}";
	}

	// ---- Handler attachment ----

	// At most one SessionHandler may drive this session at a time. Every handler-start path claims
	// the session via TryAttachHandler first; the handler detaches on exit (or hands attachment to
	// its compaction successor). The orchestrator uses this to revive a dormant session — one whose
	// handler has exited — with a fresh handler when new input arrives for it.
	private int _handlerAttached;

	public bool TryAttachHandler()
	{
		return Interlocked.CompareExchange(ref _handlerAttached, 1, 0) == 0;
	}

	public void DetachHandler()
	{
		Interlocked.Exchange(ref _handlerAttached, 0);
	}

	// True while a handler is driving this session. The quiesce path polls this after MarkDeleted
	// to know the handler has actually unwound (its finally detaches) before touching the disk.
	public bool HasAttachedHandler
	{
		get
		{
			return _handlerAttached != 0;
		}
	}

	// ---- Busy/Idle signaling ----

	// Reference count: Busy fires on 0→1, Idle fires on 1→0.
	// Safe for concurrent callers (parallel tool calls adding/removing children).
	private int _busyCount;

	// The notice of a delegate's filed report, set when the report is filed and cleared when this session's next turn
	// starts or the notice leaves the pending queue, mid-turn or not. Until then the report still counts as work out
	// (ReportActivity), so the client never sees a moment with nothing running between the delegate's Idle and this
	// session's Busy. A notice drained into a running turn must clear it too: no next turn may come.
	private volatile string? _unseenNotice;

	public void SendBusy()
	{
		if (Interlocked.Increment(ref _busyCount) == 1)
		{
			_transport.Busy(_data.Id);
			_unseenNotice = null;
		}
		ReportActivity();
	}

	public void SendIdle()
	{
		if (Interlocked.Decrement(ref _busyCount) == 0)
		{
			ReportPlayState();

			// Ahead of the Idle, which can end a beast -p run: the client then holds the final RunTotals.
			SendStats();
			_transport.Idle(_data.Id, _isSubagent);
		}
		ReportActivity();
	}

	// What the client shows this session doing (SessionActivity): model requests in flight, the processes
	// it has running (SessionProcesses counts them, and a delegate its mailbox waits on is one more), and the
	// busy count above. Sent only when it changes.
	private readonly object _activityLock = new object();
	private          int    _modelCalls;
	private          int    _processes;
	private          string _lastActivity = string.Empty;

	public void BeginModelCall()
	{
		Interlocked.Increment(ref _modelCalls);
		ReportActivity();
	}

	public void EndModelCall()
	{
		Interlocked.Decrement(ref _modelCalls);
		ReportActivity();
	}

	public void SetProcessCount(int processes)
	{
		Volatile.Write(ref _processes, processes);
		ReportActivity();
	}

	private void ReportActivity()
	{
		// A delegate counts toward the processes, but a session waiting only on it is waiting, not working. Its report
		// counts too until its notice reaches the model or this session's next turn starts.
		int    jobs      = Volatile.Read(ref _processes);
		bool   delegated = MailboxWaiting || _unseenNotice != null;
		int    processes = jobs + (delegated ? 1 : 0);
		string kind      = Volatile.Read(ref _modelCalls) > 0 ? SessionActivity.Receiving
			: jobs > 0 ? SessionActivity.Working
			: Volatile.Read(ref _busyCount) > 0 || delegated ? SessionActivity.Waiting
			: SessionActivity.Idle;
		string activity = $"{kind} {processes}";
		bool   changed;
		lock (_activityLock)
		{
			changed       = activity != _lastActivity;
			_lastActivity = activity;
		}

		if (changed)
		{
			_transport.Activity(_data.Id, kind, processes);
		}
	}

	public void AnnounceToClient()
	{
		InferDisplayName();
		if (string.IsNullOrEmpty(_data.DisplayName))
		{
			return;
		}
		// Hand-built node instead of an anonymous type: anonymous types have no source-generated
		// metadata and would need the reflection serializer, which Native AOT does not have.
		JsonObject announce = new JsonObject();
		announce["id"]      = _data.Id;
		announce["name"]    = _data.DisplayName;
		announce["role"]    = _data.Role;
		_transport.SessionAnnounce(_data.Id, announce.ToJsonString());
	}

	// Reports the session's termination status to the client and persists it so reloaded sessions
	// reflect how they finished. Called by SessionHandler.NotifyComplete when the caller's reply is
	// delivered (terminator, failure report, or salvage), and by the restore pass (Incomplete).
	public void SetTerminationStatus(SessionStatus status)
	{
		_status              = status;
		_data.TerminalStatus = status.ToString();
		_transport.SessionStatus(_data.Id, status.ToString());
	}

	// Resets the session back to Ongoing, clearing the persisted terminal status. Called when
	// new user input arrives on a completed session so it can run again. Reported through
	// EffectiveStatus so a session that still owes its reply reads as Working, not Ongoing.
	public void ResumeFromComplete()
	{
		_status              = SessionStatus.Ongoing;
		_data.TerminalStatus = string.Empty;
		_transport.SessionStatus(_data.Id, EffectiveStatus.ToString());
	}

	public SessionStatus Status
	{
		get
		{
			return _status;
		}
	}

	// Names a still-nameless root from its first user message and announces it immediately, so the
	// client shows the name from the first turn rather than the raw session ID for its whole duration
	// (the name was previously only set when the turn finished and the session was saved). Flushing the
	// pending input here is safe: a nameless session has no prior assistant turn, so there are no
	// dangling tool calls to order the user message against. A no-op once the session already has a name.
	public void EnsureNamedAndAnnounce()
	{
		if (!string.IsNullOrEmpty(_data.DisplayName))
		{
			return;
		}

		FlushPendingMessages();
		AnnounceToClient();
	}

	// ---- Work loop ----

	// True while a delegation loop is active (assign_work called, stop_work not yet). Read by the runner to
	// decide whether to re-prompt with the end-of-turn prompt and whether to expose stop_work.
	public bool WorkInProgress
	{
		get
		{
			return _workInProgress;
		}
	}

	// True when this session is a prompt the CALLER built and can rebuild differently — a summarizer
	// stage, a media probe — rather than a conversation someone is having. Such a prompt is cheap to
	// reshape and retry smaller, so a failure is better handed straight back than retried verbatim.
	// Deliberately NOT the same thing as Ephemeral: that only means "not saved to disk", which is
	// true of every session in a current-folder launch, including the real ones doing the work.
	// Conflating them cut a working Developer session down to a single retry.
	public bool IsStagePrompt
	{
		get
		{
			return _isStagePrompt;
		}
	}

	private bool _isStagePrompt;

	// Marks this session as a caller-built stage prompt. Set at construction by the summarizer and
	// the media inspector; never set on a session a user or subagent converses in.
	public void MarkStagePrompt()
	{
		_isStagePrompt = true;
	}

	// True when this session was produced by compaction and has not yet completed a turn of its own
	// (ContextLength stays 0 until a provider response measures it). Compacting such a session cannot
	// help: its history is whatever compaction just decided was small enough, so summarizing it again
	// yields another session of the same shape, and the loop repeats forever. Seen in the field as
	// eleven successors in nine minutes, each one dying on its very first request.
	public bool IsUncompactableSuccessor
	{
		get
		{
			return _bornOfCompaction && _data.CurrentContextSize == 0;
		}
	}

	private bool _bornOfCompaction;

	// Marks this session as the product of a compaction. Set by SessionHandler on every successor.
	public void MarkCompactionSuccessor()
	{
		_bornOfCompaction = true;
	}

	// Enters the delegation loop. Called from the assign_work tool handler.
	public void BeginWork()
	{
		_workInProgress = true;
	}

	// Leaves the delegation loop. Called from the stop_work tool handler.
	public void EndWork()
	{
		_workInProgress = false;
	}

	// ---- Reply obligation ----

	// The terminator tool this session must call to answer the caller that spawned it; empty when
	// no caller is waiting. Lives on the persisted data so it survives a save/load cycle and can
	// be handed to a compaction successor.
	public string TerminatorName
	{
		get
		{
			return _data.TerminatorName;
		}
	}

	// Working-turn budget before wind-down forces the terminator; a turn is one model response. 0 =
	// unlimited. Part of the reply obligation: set at spawn, handed to a compaction successor,
	// cleared with the reply.
	public int MaxWorkTurns
	{
		get
		{
			return _data.MaxWorkTurns;
		}
	}

	public void SetMaxWorkTurns(int maxWorkTurns)
	{
		_data.MaxWorkTurns = maxWorkTurns;
	}

	// The role a Summarizer job was made with, which no lookup by name could produce: its caller chose the
	// prompt and tools. Runtime-only: a restored job comes back as the entry in roles.json with its name.
	public Role? CallRole { get; private set; }

	public void SetCallRole(Role? role)
	{
		CallRole = role;
	}

	// True while this session may still respond to its caller as a tool.
	public bool OwesReply
	{
		get
		{
			return !string.IsNullOrEmpty(_data.TerminatorName);
		}
	}

	// Ends this session's ability to respond as a tool: called once the reply (or failure report)
	// has been delivered, or when compaction hands the obligation to a successor. The session
	// remains viable for conversation afterwards, with no budgets applying. Pushes the status to
	// the client since Working derives from the obligation that just cleared.
	public void ClearReplyObligation()
	{
		_data.TerminatorName = string.Empty;
		_data.MaxWorkTurns   = 0;
		_transport.SessionStatus(_data.Id, EffectiveStatus.ToString());
	}

	// ---- Mailbox ----

	// Guards the mailbox: the delegate's handler fills it while this session's handler reads and empties it.
	private readonly object _mailboxLock = new object();

	// The delegated work this session waits on, or null. See Mailbox.
	public Mailbox? Mailbox
	{
		get
		{
			lock (_mailboxLock)
			{
				return _data.Mailbox;
			}
		}
	}

	// True while a delegate is still working on what this session gave it.
	public bool MailboxWaiting
	{
		get
		{
			Mailbox? mailbox = Mailbox;
			return mailbox != null && !mailbox.Delivered;
		}
	}

	// The names of the subagents still working for this session: the delegate in the mailbox, then each task still out.
	public List<string> RunningSubagents()
	{
		List<string> running = new List<string>();
		Mailbox?     mailbox = Mailbox;
		if (mailbox != null && !mailbox.Delivered)
		{
			running.Add(mailbox.Name);
		}

		foreach (Mailbox task in Tasks)
		{
			if (!task.Delivered)
			{
				running.Add(task.Name);
			}
		}

		return running;
	}

	public void OpenMailbox(string childId, string name)
	{
		lock (_mailboxLock)
		{
			_data.Mailbox = new Mailbox(childId, name, false, false, string.Empty, 0);
		}
		ShowWaitingOnMailbox();
	}

	// Files the delegate's report. False when this session is not waiting on that delegate.
	public bool FillMailbox(string childId, bool success, string report, int tokens)
	{
		bool filled = false;
		lock (_mailboxLock)
		{
			Mailbox? mailbox = _data.Mailbox;
			if (mailbox != null && !mailbox.Delivered && mailbox.ChildId == childId)
			{
				_data.Mailbox = new Mailbox(childId, mailbox.Name, true, success, report, tokens);
				filled        = true;
				_unseenNotice = MailNotice(mailbox.Name);
			}
		}

		EndWaitingOnMailbox();
		return filled;
	}

	// Work handed out and not yet reported counts as one of the session's processes, so the client shows it
	// working (and counts it) though its own turn has ended. Called again when a handler starts, for a
	// session restored with work out.
	public void ShowWaitingOnMailbox()
	{
		ReportActivity();
	}

	private void EndWaitingOnMailbox()
	{
		ReportActivity();
	}

	// Takes a delivered report out, emptying the mailbox; null while nothing has been delivered.
	public Mailbox? TakeMail()
	{
		Mailbox? taken = null;
		lock (_mailboxLock)
		{
			if (_data.Mailbox != null && _data.Mailbox.Delivered)
			{
				taken         = _data.Mailbox;
				_data.Mailbox = null;
			}
		}
		return taken;
	}

	// The delegate compacted: its successor owes the report now.
	public bool RetargetMailbox(string fromChildId, string toChildId)
	{
		bool moved = false;
		lock (_mailboxLock)
		{
			Mailbox? mailbox = _data.Mailbox;
			if (mailbox != null && !mailbox.Delivered && mailbox.ChildId == fromChildId)
			{
				_data.Mailbox = new Mailbox(toChildId, mailbox.Name, false, false, string.Empty, 0);
				moved         = true;
			}
		}
		return moved;
	}

	// This session compacted: it lets go of what it was waiting on, which its successor adopts, so the
	// two never both hold it.
	public Mailbox? ReleaseMailbox()
	{
		Mailbox? mailbox;
		lock (_mailboxLock)
		{
			mailbox       = _data.Mailbox;
			_data.Mailbox = null;
			_unseenNotice = null;
		}

		EndWaitingOnMailbox();
		return mailbox;
	}

	public void AdoptMailbox(Mailbox? mailbox)
	{
		lock (_mailboxLock)
		{
			_data.Mailbox = mailbox;
		}
		ShowWaitingOnMailbox();
	}

	// The notice that wakes a session whose delegate has reported. Fixed text, so a restart can tell
	// whether it was already given.
	public static string MailNotice(string name)
	{
		return $"[Beast: {name} has finished and its report is waiting. Call collect_report to read it.]";
	}

	// ---- Tasks ----

	// A copy of the task slots: those still working and those with a report waiting. Empty when there are none.
	public List<Mailbox> Tasks
	{
		get
		{
			lock (_mailboxLock)
			{
				return _data.Tasks != null ? new List<Mailbox>(_data.Tasks) : new List<Mailbox>();
			}
		}
	}

	public void OpenTask(string childId, string name)
	{
		lock (_mailboxLock)
		{
			List<Mailbox> tasks = _data.Tasks ?? new List<Mailbox>();
			tasks.Add(new Mailbox(childId, name, false, false, string.Empty, 0));
			_data.Tasks = tasks;
		}
	}

	// Files a task's report. The slot's name, or null when this session started no such task, or it already reported.
	public string? FillTask(string childId, bool success, string report, int tokens)
	{
		string? name = null;
		lock (_mailboxLock)
		{
			List<Mailbox>? tasks = _data.Tasks;
			for (int i = 0; tasks != null && i < tasks.Count; i++)
			{
				if (!tasks[i].Delivered && tasks[i].ChildId == childId)
				{
					name     = tasks[i].Name;
					tasks[i] = new Mailbox(childId, name, true, success, report, tokens);
				}
			}
		}
		return name;
	}

	// Takes every delivered task report out, in the order the tasks started; the tasks still working stay.
	public List<Mailbox> TakeTasks()
	{
		List<Mailbox> taken = new List<Mailbox>();
		lock (_mailboxLock)
		{
			List<Mailbox> kept = new List<Mailbox>();
			foreach (Mailbox task in _data.Tasks ?? new List<Mailbox>())
			{
				(task.Delivered ? taken : kept).Add(task);
			}

			_data.Tasks = kept.Count > 0 ? kept : null;
		}
		return taken;
	}

	// The task compacted: its successor owes the report now.
	public bool RetargetTask(string fromChildId, string toChildId)
	{
		bool moved = false;
		lock (_mailboxLock)
		{
			List<Mailbox>? tasks = _data.Tasks;
			for (int i = 0; tasks != null && i < tasks.Count; i++)
			{
				if (!tasks[i].Delivered && tasks[i].ChildId == fromChildId)
				{
					tasks[i] = new Mailbox(toChildId, tasks[i].Name, false, false, string.Empty, 0);
					moved    = true;
				}
			}
		}
		return moved;
	}

	// This session compacted: its successor takes over the tasks, as it does the mailbox.
	public List<Mailbox>? ReleaseTasks()
	{
		List<Mailbox>? tasks;
		lock (_mailboxLock)
		{
			tasks       = _data.Tasks;
			_data.Tasks = null;
		}
		return tasks;
	}

	public void AdoptTasks(List<Mailbox>? tasks)
	{
		lock (_mailboxLock)
		{
			_data.Tasks = tasks;
		}
	}

	// The notice that wakes a session when one of its tasks has reported. Fixed text, so a restart can tell whether it was
	// already given.
	public static string TaskNotice(string name)
	{
		return $"[Beast: the task {name} has finished and its report is waiting. Call collect_tasks to read it.]";
	}

	// ---- Mutation ----

	// Renames the session and tells the client.
	public void Rename(string displayName)
	{
		_data.DisplayName = displayName;
		AnnounceToClient();
	}

	// Sets the active model name. Call InvalidateProtocol() separately if the model switch
	// requires discarding the in-progress protocol (e.g. via the /model command).
	public void UpdateModel(LlmModel model) { _data.Model = model.ConfigId; _data.ContextWindow = model.Config.ContextWindow; _modelDisplaySuffix = ReasoningEffort.DisplaySuffix(model.Config.ReasoningEffort); }

	// The effort the model runs at, shown after the model's name in the stats: " (medium)".
	public void ShowEffort(LlmModel model)
	{
		_modelDisplaySuffix = ReasoningEffort.DisplaySuffix(model.Config.ReasoningEffort);
	}

	// Set by the orchestrator's /reload command to signal the handler to re-fetch its role and
	// recreate its LlmService on the next loop iteration. The handler checks this at the top of
	// its loop and clears it after processing.
	public bool NeedsRefresh
	{
		get
		{
			return _needsRefresh;
		}
	}

	// Signals the handler to re-fetch the session's role and recreate its LlmService on the next
	// loop iteration. Also wakes the handler if it is idling on the input wait.
	public void RequestRefresh()
	{
		_needsRefresh = true;
		Signal();
	}

	// Clears the refresh flag after the handler has processed it.
	public void ClearRefresh()
	{
		_needsRefresh = false;
	}

	// Signals the bundle that the active protocol should be discarded on next turn.
	public void InvalidateProtocol()
	{
		_bundle.InvalidateProtocol();
	}

	// Commits the full assistant turn from a successful ProtocolCallPayload to both canonical
	// storage and the active protocol's native state. Handles the assistant message (text,
	// thinking, tool calls) plus any tool results that came back with this payload. This is the
	// single entry point for turning an in-flight provider response into committed session state.
	public void CommitAssistantTurn(ProtocolCallPayload payload)
	{
		_bundle.OnAssistantTurn(payload.AssistantText, payload.Thinking, payload.ToolCalls);

		// RecordTurnUsage feeds the reported size into the budget (ContextBudget.RecordMeasurement),
		// which resets pending reservations: the size already includes any prior tool outputs. A further
		// tool call of a model call already returned measured nothing new: the results of the calls before
		// it are not in that measurement, so it must not settle their reservations.
		if (!payload.ContinuesModelCall)
		{
			RecordTurnUsage(payload.Usage);
		}

		RecordTurnBilling(payload.Billed);
	}

	// Delivers the output of a tool call that finished AFTER its slot was already answered — an
	// interrupted subagent that kept working and eventually reported back. The work is real and the
	// content is useful; only its provenance changed, so it arrives as ordinary input rather than
	// being forced into a tool-result slot that is already filled and would duplicate the id.
	public void DeliverLateToolResult(string toolName, string content)
	{
		if (string.IsNullOrWhiteSpace(content))
		{
			return;
		}

		AddUserMessage($"[late result of the interrupted {toolName} call]\n{content}");
	}

	public void CommitToolResults(ProtocolCallPayload payload)
	{
		foreach (ToolResult result in payload.ToolResults)
		{
			_bundle.OnToolResult(result);
		}
	}

	// Guards TotalCost: a single turn records its own cost, but parallel subagent tool calls roll
	// their spend up into the same parent session concurrently after their rounds complete.
	private readonly object _costLock = new object();

	// Commits cost into the session total. Called by LlmService immediately on success so cost is
	// accurate before the caller commits the assistant turn, and by SessionHandler to roll a
	// child session's spend up into the calling agent.
	public void RecordCost(decimal cost)
	{
		lock (_costLock)
		{
			_data.TotalCost += cost;
		}
	}

	// Rolls the spend this session has not yet reported up into its parent and returns how much that
	// was. The reported amount lives on the session data, so however many handlers run this session
	// over its life, the parent receives each cent of it exactly once.
	public decimal ReportCostTo(Session parent)
	{
		decimal unreported;
		lock (_costLock)
		{
			unreported                 = _data.TotalCost - _data.CostReportedToParent;
			_data.CostReportedToParent = _data.TotalCost;
		}
		parent.RecordCost(unreported);
		return unreported;
	}

	// The spend, its own subagents' included, since this session last reported to its caller; marks it told.
	public decimal TakeUntoldCost()
	{
		lock (_costLock)
		{
			decimal untold         = _data.TotalCost - _data.CostToldToCaller;
			_data.CostToldToCaller = _data.TotalCost;
			return untold;
		}
	}

	// A compaction successor carries on its predecessor's work, so its first report names what the predecessor had not told.
	public void InheritUntoldCost(Session predecessor)
	{
		lock (_costLock)
		{
			_data.CostToldToCaller = _data.TotalCost - (predecessor.Data.TotalCost - predecessor.Data.CostToldToCaller);
		}
	}

	// A report with what its work cost appended, for the caller's model to weigh what delegating costs. Free work adds nothing.
	public static string WithCost(string report, decimal cost)
	{
		return cost > 0m ? $"{report}\n\n[Beast: this work cost ${cost.ToString("0.00##", System.Globalization.CultureInfo.InvariantCulture)}.]" : report;
	}

	// The system prompt the conversation carries now; "" before it has one.
	public string SystemPrompt
	{
		get
		{
			return _bundle.Canonical.Messages.Count > 0 && _bundle.Canonical.Messages[0] is SystemMessage system ? system.Text : string.Empty;
		}
	}

	// Adds or removes the seeded-run note at the end of the system prompt. Dynamic because only the model about
	// to answer decides it; a conversation already carrying the right text is left byte-identical.
	public void SetSeededRun(bool seeded)
	{
		string current = SystemPrompt;
		bool   hasNote = current.EndsWith(RoleService.SeededRunNote, StringComparison.Ordinal);
		if (seeded != hasNote)
		{
			_bundle.OnSystemPromptChanged(seeded ? current + RoleService.SeededRunNote : current.Substring(0, current.Length - RoleService.SeededRunNote.Length));
		}
	}

	// Adds working time to the session total: what LlmService measures of a model call, what a tool call's
	// clock comes to, and a child session's total when it rolls up.
	public void RecordWork(long ms)
	{
		lock (_costLock)
		{
			_data.WorkedMs += ms;
		}
	}

	// As ReportCostTo, for working time.
	public long ReportWorkTo(Session parent)
	{
		long unreported;
		lock (_costLock)
		{
			unreported                 = _data.WorkedMs - _data.WorkReportedToParent;
			_data.WorkReportedToParent = _data.WorkedMs;
		}
		parent.RecordWork(unreported);
		return unreported;
	}

	// Records a standalone token count of the prompt as it stands right now — no turn has run, so
	// there is no completion and nothing has been cached yet: (cached 0, input X, output 0). This is
	// a provider measurement, the same authority as a turn's usage, so it sets the context size the
	// budget sizes the next request from. Cumulative totals are deliberately untouched: nothing was
	// billed for the conversation itself, and the next real turn reports this same prompt in its
	// PromptTokens, where it would be counted a second time.
	internal void RecordCountedContext(int promptTokens, int cachedTokens)
	{
		_data.LastTokenUsage     = new TokenUsageInfo { PromptTokens = promptTokens, CompletionTokens = 0, CachedTokens = cachedTokens };
		_data.CurrentContextSize = promptTokens;
		_budget.RecordMeasurement(promptTokens);
	}

	// Commits the tokens one turn is charged into the monotonic session totals.
	private void RecordTurnBilling(TokenUsageInfo billed)
	{
		// Cumulative input tracks only fresh (non-cached) tokens — cached reads are already "paid for"
		// and don't represent additional spend across turns. PromptTokens is the TOTAL the provider
		// processed (including cached), so subtract CachedTokens to get the fresh portion.
		_data.CumulativeInputTokens  += billed.PromptTokens - billed.CachedTokens;
		_data.CumulativeOutputTokens += billed.CompletionTokens;
	}

	// Commits one turn's measured context: the figures the status bar shows and the budget sizes from.
	private void RecordTurnUsage(TokenUsageInfo usage)
	{
		_data.LastTokenUsage = usage;
		// The context size is exactly the tokens the provider processed this turn: the whole prompt it
		// read plus the completion it produced. That is the conversation's true size going into the
		// next turn, and it already includes any tool outputs appended since the last response, so the
		// budget's pending reservations are now fully accounted for.
		_data.CurrentContextSize = usage.PromptTokens + usage.CompletionTokens;
		_budget.RecordMeasurement(_data.CurrentContextSize);
	}

	// ---- Attention / input ----

	public bool NeedsAttention()
	{
		return !_pending.IsEmpty || (!_interruptedAndWaiting && !_paused && (_sendRequested || NeedsLlmAttention()));
	}

	public bool Paused
	{
		get
		{
			return _paused;
		}
	}

	// Handler thread, draining /resume. True when the conversation has something to send to the model.
	public bool RequestSend()
	{
		bool sendable  = HasSomethingToSend();
		_sendRequested = sendable && EndsInToolResult();
		return sendable;
	}

	// Handler thread. Tells the client when Play starts or stops being able to do anything.
	public void ReportPlayState()
	{
		bool canContinue = HasSomethingToSend();
		if (canContinue != _canContinue)
		{
			_canContinue = canContinue;
			SendPlayState();
		}
	}

	public void MarkCompactedAway()
	{
		_compactedAway = true;
	}

	// A session that delivered its result, or handed its conversation to a successor, is finished: only new
	// text from the user reopens it. Anything else may still owe the model's next turn.
	private bool HasSomethingToSend()
	{
		bool finished = _compactedAway || _status == SessionStatus.Success || _status == SessionStatus.Failure;
		return !finished && (EndsInToolResult() || NeedsLlmAttention());
	}

	private bool EndsInToolResult()
	{
		List<CanonicalMessage> messages = _data.Messages;
		return messages.Count > 0 && messages[messages.Count - 1] is ToolResultMessage;
	}

	// The cluster that carried the requested send has finished.
	public void ClearSendRequest()
	{
		_sendRequested = false;
	}

	// Pauses this session and whatever under it is still working, since a parent waiting on a subagent
	// would otherwise only stop after the subagent had spent its whole run.
	public void Pause()
	{
		SetPaused(true);
		foreach (Session child in _children.Values)
		{
			child.PauseIfActive();
		}
	}

	private void PauseIfActive()
	{
		if (Volatile.Read(ref _busyCount) > 0 || !_pending.IsEmpty)
		{
			SetPaused(true);
		}

		foreach (Session child in _children.Values)
		{
			child.PauseIfActive();
		}
	}

	// Sends the conversation as it stands, including one parked by /cancel, a failed model or a restart.
	// The queued line is what wakes a parked handler and retries exhausted models. Below this session only
	// what was paused resumes: parked compaction predecessors and finished children must stay parked.
	public void Resume()
	{
		if (!_compactedAway)
		{
			_interruptedAndWaiting = false;
		}

		SetPaused(false);
		Enqueue("/resume");
		Signal();
		foreach (Session child in _children.Values)
		{
			child.ResumeIfPaused();
		}
	}

	private void ResumeIfPaused()
	{
		if (_paused)
		{
			SetPaused(false);
			Signal();
		}
		foreach (Session child in _children.Values)
		{
			child.ResumeIfPaused();
		}
	}

	// Drops the flag without waking anything, for a compaction predecessor handing its pause on.
	public void ClearPause()
	{
		SetPaused(false);
	}

	// One step of a pause or resume the orchestrator walks over the whole tree: this session alone.
	public void PauseSelf()
	{
		SetPaused(true);
	}

	public void UnpauseSelf()
	{
		if (_paused)
		{
			SetPaused(false);
			Signal();
		}
	}

	// True while a turn is running or the session is waiting on a call it made.
	public bool IsBusy
	{
		get
		{
			return Volatile.Read(ref _busyCount) > 0;
		}
	}

	// True when a resume would give the model something to answer.
	public bool CanSend
	{
		get
		{
			return HasSomethingToSend();
		}
	}

	// True when the conversation, or the input queued for it, holds this exact user text.
	public bool HasUserText(string text)
	{
		bool found = false;
		foreach (CanonicalMessage msg in _data.Messages)
		{
			found = found || (msg is UserMessage um && um.Text == text);
		}

		foreach (string line in _pending)
		{
			found = found || line == text;
		}
		return found;
	}

	private void SetPaused(bool paused)
	{
		if (_paused != paused)
		{
			_paused = paused;
			SendPlayState();
		}
	}

	private void SendPlayState()
	{
		JsonObject state = new JsonObject
		{
			["kind"]        = "session-state",
			["paused"]      = _paused,
			["canContinue"] = _canContinue
		};
		_transport.Config(_data.Id, state.ToJsonString());
	}

	public string? GetLastAssistantText()
	{
		return _bundle.GetLastAssistantText();
	}

	// True while any line remains queued. The handler ends the turn cluster when this is set so the
	// boundary drain applies the queued input in arrival order.
	public bool HasPending
	{
		get
		{
			return !_pending.IsEmpty;
		}
	}

	// Dequeues the next pending line in arrival order (plain text or slash command), or returns false
	// when the queue is empty. The boundary drain uses this to process everything that is waiting.
	public bool TryDequeuePending(out string? line)
	{
		lock (_pendingLock)
		{
			bool dequeued = _pending.TryDequeue(out line);
			ForgetConsumedClientText(line);
			ForgetConsumedNotice(line);
			return dequeued;
		}
	}

	private void Enqueue(string line)
	{
		lock (_pendingLock)
		{
			_pending.Enqueue(line);
		}
	}

	// Queues text the user typed, remembering it as theirs for /unqueue.
	private void EnqueueClientText(string text)
	{
		lock (_pendingLock)
		{
			_pending.Enqueue(text);
			_clientTexts.Add(text);
		}
	}

	// The queue is FIFO, so the user's texts leave it oldest first: a dequeued line that is the oldest
	// remembered one is no longer waiting. Called under _pendingLock.
	private void ForgetConsumedClientText(string? line)
	{
		if (_clientTexts.Count > 0 && ReferenceEquals(line, _clientTexts[0]))
		{
			_clientTexts.RemoveAt(0);
		}
	}

	// The report's notice leaving the queue is the model being told: the report no longer counts as work out. Not
	// reported to the client here: the turn that takes the notice reports when it ends, and a report now, before a
	// turn starts, would show the client a moment with nothing running.
	private void ForgetConsumedNotice(string? line)
	{
		string? notice = _unseenNotice;
		if (notice != null && line == notice)
		{
			_unseenNotice = null;
		}
	}

	// Takes back every piece of text the user sent that the handler has not consumed yet, joined in order
	// into one block, so sending A then B and pressing Up gives back A and B together to edit. The /attach
	// lines sent just before each piece go with it (the client re-attaches when the text is sent again).
	// Returns "" when none is waiting. Nudges, late tool results and slash commands stay queued.
	private string RetractNewestText()
	{
		List<string> taken = new List<string>();
		lock (_pendingLock)
		{
			List<string> lines = new List<string>();
			while (_pending.TryDequeue(out string? line))
			{
				lines.Add(line);
			}

			List<string> kept     = new List<string>();
			List<string> attaches = new List<string>();
			int          next     = 0;
			foreach (string line in lines)
			{
				if (line.StartsWith("/attach ", StringComparison.Ordinal))
				{
					attaches.Add(line);
				}
				else if (next < _clientTexts.Count && ReferenceEquals(line, _clientTexts[next]))
				{
					// The user's text: it and the attachments staged for it come back to the client.
					taken.Add(line);
					attaches.Clear();
					next++;
				}
				else
				{
					kept.AddRange(attaches);
					attaches.Clear();
					kept.Add(line);
				}
			}
			kept.AddRange(attaches);

			_clientTexts.Clear();
			foreach (string line in kept)
			{
				_pending.Enqueue(line);
			}
		}

		return string.Join("\n", taken);
	}

	// Returns a snapshot of everything currently in the pending queue without consuming any items.
	public string[] PeekAllPending()
	{
		return _pending.ToArray();
	}

	public void AddChild(Session child)
	{
		_children[child.Id] = child;

		// A subagent started by the last tool round of a paused parent waits with it.
		if (_paused)
		{
			child.Pause();
		}
	}

	// Routes incoming text to the correct session by ID.
	// - If targetId matches this session (targetId == _data.Id):
	//     /cancel is special: it interrupts the session immediately instead of being queued.
	//     /pause, /resume and /unqueue act immediately too. Text from the user also ends a pause: they have
	//     just asked for an answer.
	//     Everything else (plain text and slash commands alike) goes to the pending queue
	//     in arrival order, to be drained at the next turn boundary or mid-turn checkpoint.
	// - If targetId is a descendant (targetId.StartsWith(_data.Id + "_", ...)):
	//     ALL inputs are forwarded through unchanged to the child subtree. The only special
	//     casing for /cancel happens at the target session itself — when the recursion lands
	//     on the session whose Id == targetId, the targetId == _data.Id branch above handles
	//     /cancel by calling Interrupt() on that (sub)session. No filtering is applied here.
	public void Deliver(string targetId, string text)
	{
		if (targetId == _data.Id)
		{
			if (text.Equals("/cancel", StringComparison.OrdinalIgnoreCase))
			{
				Interrupt();
			}
			else if (text.Equals("/pause", StringComparison.OrdinalIgnoreCase))
			{
				Pause();
			}
			else if (text.Equals("/resume", StringComparison.OrdinalIgnoreCase))
			{
				Resume();
			}
			else if (text.Equals("/unqueue", StringComparison.OrdinalIgnoreCase))
			{
				// The client wants its newest unconsumed message back to edit. It gets the text (or "" when the
				// handler already took it) and the queue as it now stands.
				_transport.Unqueued(_data.Id, RetractNewestText());
				_transport.PendingQueue(_data.Id, PeekAllPending());
			}
			else if (text.StartsWith("/"))
			{
				Enqueue(text);
				Signal();
			}
			else
			{
				SetPaused(false);
				_interruptedAndWaiting = false;
				EnqueueClientText(text);
				Signal();
			}
			return;
		}
		if (!targetId.StartsWith(_data.Id + "_", StringComparison.Ordinal))
		{
			return;
		}

		foreach (Session child in _children.Values)
		{
			child.Deliver(targetId, text);
		}
	}

	// Enqueues plain user text, clears the interrupted-wait state, and wakes the idle loop.
	public void AddUserMessage(string text)
	{
		_interruptedAndWaiting = false;
		Enqueue(text);
		Signal();
	}

	// Signals the idle loop that there is work to do. Capped at 1 so rapid calls do not
	// accumulate; the loop consumes exactly one permit per iteration and re-evaluates state.
	// Concurrent producers (transport thread + runner thread) can race past the count check,
	// so an over-release is swallowed — the permit is already pending either way.
	private void Signal()
	{
		if (_inputSignal.CurrentCount == 0)
		{
			try
			{
				_inputSignal.Release();
			}
			catch (SemaphoreFullException)
			{
			}
		}
	}

	// Returns a task that completes when input or a command arrives, or when ct is cancelled.
	// Used by SessionRunner to break out of the inter-turn delay early.
	public Task WaitForInputAsync(CancellationToken ct)
	{
		return _inputSignal.WaitAsync(ct);
	}

	// Files the client staged for the next user message, held here rather than on the handler so
	// EVERY consumer of the pending queue can see them. When they lived on the handler this flush
	// silently bypassed them: the drain would take the /attach line, then this would commit the
	// text with no media, and the orphaned attachment rode along with the NEXT message instead.
	private readonly List<string> _pendingAttachments = new List<string>();

	// Media files inspect_media has already reported as large to this conversation. Lives here
	// rather than on the tool because the toolset is rebuilt every turn; the model's consent to
	// send a big file must outlast that.
	private readonly HashSet<string> _largeMediaSeen = new HashSet<string>(StringComparer.Ordinal);

	// True the first time a path is reported, false once the model has already been told.
	public bool MarkLargeMediaSeen(string fullPath)
	{
		lock (_largeMediaSeen)
		{
			return _largeMediaSeen.Add(fullPath);
		}
	}

	public bool HasPendingAttachments
	{
		get
		{
			lock (_pendingAttachments)
			{
				return _pendingAttachments.Count > 0;
			}
		}
	}

	public void AddPendingAttachment(string entry)
	{
		lock (_pendingAttachments)
		{
			_pendingAttachments.Add(entry);
		}
	}

	// Hands over the staged files and clears them, so they can only ever be applied to one message.
	public List<string> TakePendingAttachments()
	{
		lock (_pendingAttachments)
		{
			List<string> taken = new List<string>(_pendingAttachments);
			_pendingAttachments.Clear();
			return taken;
		}
	}

	// Drains leading plain-text lines from the pending queue into the bundle, stopping at the first
	// queued slash command (left for the boundary drain to apply in order). Call before saving a
	// session that had AddUserMessage() called outside of a running turn.
	public void FlushPendingMessages()
	{
		lock (_pendingLock)
		{
			while (_pending.TryPeek(out string? line))
			{
				if (line!.StartsWith("/", StringComparison.Ordinal))
				{
					break;
				}

				// Media is waiting for this line. Only the handler's drain can resolve it (reading the
				// staged file, checking the model's modalities), so leave the text queued for it rather
				// than committing a message whose image would then attach itself to the next one.
				if (HasPendingAttachments)
				{
					break;
				}

				_pending.TryDequeue(out string? _);
				ForgetConsumedClientText(line);
				ForgetConsumedNotice(line);
				_bundle.OnUserMessage(line);
			}
		}
	}

	// ---- Pop ----

	// Removes the last count user messages and everything after the earliest of them, so the conversation goes on from
	// before it. False, with nothing removed, when count is below 1 or the conversation holds fewer user messages. The
	// protocol is dropped because a CLI-driven one keeps its own copy of the history; the next turn rehydrates from canonical.
	public bool PopUserTurns(int count)
	{
		List<CanonicalMessage> messages = _data.Messages;
		int                    cut      = -1;
		int                    seen     = 0;
		for (int i = messages.Count - 1; i >= 0 && cut < 0 && count > 0; i--)
		{
			if (messages[i] is UserMessage)
			{
				seen++;
				if (seen == count)
				{
					cut = i;
				}
			}
		}

		if (cut >= 0)
		{
			messages.RemoveRange(cut, messages.Count - cut);
			_bundle.InvalidateProtocol();
		}

		return cut >= 0;
	}

	// ---- Replay / hydration ----

	// Hydrates the conversation from a list of stored exchanges (used when building a compacted
	// session and when adopting a fork's result). System messages are skipped — they are already
	// applied in the constructor. toClient=false writes only the canonical record: used when the
	// client already watched the same content stream in under this session's ID via a fork.
	public void ReplayExchanges(IReadOnlyList<CanonicalMessage> exchanges, bool toClient)
	{
		foreach (CanonicalMessage msg in exchanges)
		{
			if (msg is UserMessage um)
			{
				if (toClient)
				{
					_bundle.OnUserMessage(um.Text);
				}
				else
				{
					_bundle.Canonical.OnUserMessage(um.Text);
				}
			}
			else if (msg is AssistantMessage am)
			{
				if (toClient)
				{
					_bundle.OnAssistantTurn(am.Text, am.Thinking, am.ToolCalls);
				}
				else
				{
					_bundle.Canonical.OnAssistantTurn(am.Text, am.Thinking, am.ToolCalls);
				}
			}
			else if (msg is ToolResultMessage tr)
			{
				ToolResult replayed = new ToolResult(tr.ToolCallId, tr.Content, string.Empty, 0, 0, tr.Media ?? new List<MediaFile>());
				if (toClient)
				{
					_bundle.OnToolResult(replayed);
				}
				else
				{
					_bundle.Canonical.OnToolResult(replayed);
				}
			}
		}
	}

	// Sends the full conversation history to the transport (for display on client reconnect).
	public void ReplayToTransport()
	{
		string id = _data.Id;
		foreach (CanonicalMessage msg in _data.Messages)
		{
			if (msg is SystemMessage sm)
			{
				if (!string.IsNullOrEmpty(sm.Text))
				{
					_transport.System(id, sm.Text);
				}
			}
			else if (msg is UserMessage um)
			{
				if (!string.IsNullOrEmpty(um.Text))
				{
					_transport.User(id, um.Text);
				}
			}
			else if (msg is AssistantMessage am)
			{
				if (!string.IsNullOrWhiteSpace(am.Thinking))
				{
					_transport.Thinking(id, am.Thinking);
				}
				// Skip whitespace-only assistant text so replaying history never reproduces a blank output
				// block for a turn that was really just thinking plus a tool call.
				if (!string.IsNullOrWhiteSpace(am.Text))
				{
					_transport.Output(id, am.Text);
				}

				foreach (SemanticToolCall tc in am.ToolCalls)
				{
					_transport.ToolCallWithId(id, tc.Id, tc.Name + "(" + tc.ArgumentsJson + ")");
				}
			}
			else if (msg is ToolResultMessage tr)
			{
				if (!string.IsNullOrEmpty(tr.Content))
				{
					_transport.ToolResponseWithId(id, new ToolResult(tr.ToolCallId, tr.Content, string.Empty, 0, 0));
				}
			}
		}
	}

	// ---- Turn lifecycle ----

	// The conversation bundle — passed to LlmService by SessionRunner so it can read/write history.
	public ListenerBundle Bundle
	{
		get
		{
			return _bundle;
		}
	}

	// The message that started this session, for a job whose tool needs what it was seeded with. Empty when
	// compaction has dropped it.
	public string FirstUserText()
	{
		string text = string.Empty;
		foreach (CanonicalMessage msg in _data.Messages)
		{
			if (msg is UserMessage um)
			{
				text = um.Text ?? string.Empty;
				break;
			}
		}
		return text;
	}

	// Names a root agent session after its role once it has a first user message, if not already set.
	// Subagent and helper sessions set their own name at creation, so this only ever names a root. The
	// root keeps the plain role name until its first assign_work, when the Summarizer names it from the
	// conversation (AgentOrchestrator.NameRootAsync).
	// Returns true if the name was newly assigned (so the caller can announce it to the client).
	public bool InferDisplayName()
	{
		if (!string.IsNullOrEmpty(_data.DisplayName))
		{
			return false;
		}

		foreach (CanonicalMessage msg in _data.Messages)
		{
			if (msg is UserMessage um && !string.IsNullOrWhiteSpace(um.Text))
			{
				_data.DisplayName = string.IsNullOrEmpty(_data.Role) ? "Default" : _data.Role;
				return true;
			}
		}
		return false;
	}

	// True while a root still carries the plain role name it was given before any work was assigned.
	public bool AwaitsName
	{
		get
		{
			return !_isSubagent && _data.DisplayName == (string.IsNullOrEmpty(_data.Role) ? "Default" : _data.Role);
		}
	}

	// Prepares for a new LLM turn: repairs dangling tool calls, flushes pending messages, and
	// arms the per-turn CTS. Returns the turn-specific cancellation token; always pair with
	// EndTurn. The handler drains pending input between tool rounds to pick up mid-turn steering.
	public CancellationToken BeginTurn()
	{
		// Repair before flushing so synthesized results land directly after their assistant
		// turn, ahead of any newly queued user text.
		CompleteDanglingToolCalls();
		FlushPendingMessages();
		CancellationTokenSource fresh = new CancellationTokenSource();
		lock (_ctsLock)
		{
			_turnCts = fresh;
		}

		return fresh.Token;
	}

	// Synthesizes an error result for any assistant tool call that never received one — the turn
	// was interrupted mid-round, or the app shut down and the session was reloaded. Without this
	// the next request would carry tool calls with no matching tool results, which providers
	// reject or models misread. Public so the handler can also run it immediately before a request,
	// which covers unwind paths that never reach BeginTurn.
	public void CompleteDanglingToolCalls()
	{
		System.Collections.Generic.HashSet<string> satisfiedIds = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
		foreach (CanonicalMessage msg in _data.Messages)
		{
			if (msg is ToolResultMessage tr)
			{
				satisfiedIds.Add(tr.ToolCallId);
			}
		}

		// Collect first: OnToolResult appends to the list being scanned.
		System.Collections.Generic.List<string> danglingIds = new System.Collections.Generic.List<string>();
		foreach (CanonicalMessage msg in _data.Messages)
		{
			if (msg is AssistantMessage am)
			{
				foreach (SemanticToolCall tc in am.ToolCalls)
				{
					if (!satisfiedIds.Contains(tc.Id))
					{
						danglingIds.Add(tc.Id);
					}
				}
			}
		}

		foreach (string id in danglingIds)
		{
			_bundle.OnToolResult(new ToolResult(id, string.Empty, "[interrupted by user]", 1, 0));
		}
	}

	// Cleans up after a turn. If interrupted, sets the wait state so NeedsAttention() stays
	// false until new user text arrives via AddUserMessage. The source is detached under the
	// CTS lock and disposed outside it: once detached, no Interrupt can reach it, and an
	// Interrupt already inside the lock finishes cancelling before the detach proceeds.
	public void EndTurn(bool interrupted)
	{
		CancellationTokenSource? finished;
		lock (_ctsLock)
		{
			finished = _turnCts;
			_turnCts = null;
		}
		finished?.Dispose();
		if (interrupted)
		{
			_interruptedAndWaiting = true;
		}
	}

	// Creates an independent ephemeral copy of this session from this exact point in history.
	// The fork keeps this session's ID, so everything it streams renders in this session's
	// client view as if this session were running the turn — forks are never announced, saved,
	// or added to the session tree. The fork shares no mutable conversation state with the
	// original; messages are immutable so a shallow list copy suffices. System prompt is
	// already in the forked message list; do not re-inject it.
	public Session Fork()
	{
		List<CanonicalMessage> forkedMessages = new List<CanonicalMessage>(_data.Messages);
		BeastSession           forked         = new BeastSession(
			_data.Id,
			_data.DisplayName,
			_data.Model,
			_data.Role,
			_data.TerminatorName,
			forkedMessages,
			_data.LastTokenUsage,
			_data.TotalCost,
			_data.CumulativeInputTokens,
			_data.CumulativeOutputTokens,
			_data.CurrentContextSize,
			true);
		Session fork = new Session(forked, string.Empty, _transport, _isSubagent);
		return fork;
	}

	// Serializes cancellation against source disposal. Interrupt runs on the transport thread
	// while EndTurn/ResetScope dispose on the handler thread; without the lock, Cancel() could
	// land on a just-disposed source and the ObjectDisposedException would kill the input loop.
	private readonly object _ctsLock = new object();

	// Cancels the in-progress turn, if any. Both scopes are cancelled: _turnCts catches an LLM call that is
	// streaming right now, and _dispatchCts catches a tool that is running between LLM calls (when _turnCts is
	// null). Either may be null; cancelling both makes /cancel take effect immediately whatever is in flight.
	public void Interrupt()
	{
		lock (_ctsLock)
		{
			try
			{
				_turnCts?.Cancel();
			}
			catch (ObjectDisposedException)
			{
			}
			try
			{
				_dispatchCts?.Cancel();
			}
			catch (ObjectDisposedException)
			{
			}
		}
	}

	// Registers (or clears) the runner's whole-turn cancellation scope so Interrupt can reach a
	// running tool. Under the CTS lock so the handler's clear-then-dispose sequence can never
	// dispose a source an in-flight Interrupt is about to cancel.
	public void SetDispatchScope(CancellationTokenSource? cts)
	{
		lock (_ctsLock)
		{
			_dispatchCts = cts;
		}
	}

	// Marks the turn interrupted so the loop idles until new user text arrives. Used when a /cancel lands
	// during tool dispatch (no LLM call is active to run EndTurn).
	public void MarkInterrupted()
	{
		_interruptedAndWaiting = true;
	}

	// Set once by MarkDeleted when the user deletes this session; never cleared. The handler loop
	// exits on it, and SaveSession refuses to write — a late save would resurrect the files
	// delete-session just removed.
	private volatile bool _deleted;

	public bool Deleted
	{
		get
		{
			return _deleted;
		}
	}

	// Marks the session deleted and wakes whatever its handler is doing — an in-flight turn is
	// interrupted, and the input wait is released — so the handler observes the flag and exits.
	public void MarkDeleted()
	{
		_deleted = true;
		Interrupt();
		Signal();
		SessionProcesses.End(Id);
	}

	// ---- Private logic ----

	private bool NeedsLlmAttention()
	{
		IReadOnlyList<CanonicalMessage> messages = _data.Messages;
		if (messages.Count == 0)
		{
			return false;
		}

		if (messages[messages.Count - 1] is UserMessage)
		{
			return true;
		}

		// Collect all tool result IDs present.
		System.Collections.Generic.HashSet<string> satisfiedIds = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
		foreach (CanonicalMessage msg in messages)
		{
			if (msg is ToolResultMessage tr)
			{
				satisfiedIds.Add(tr.ToolCallId);
			}
		}

		// Check if any assistant tool call lacks a result.
		foreach (CanonicalMessage msg in messages)
		{
			if (msg is AssistantMessage am)
			{
				foreach (SemanticToolCall tc in am.ToolCalls)
				{
					if (!satisfiedIds.Contains(tc.Id))
					{
						return true;
					}
				}
			}
		}

		return false;
	}

	// Splits a display name into the conversation's name and the "(N) " compaction number in front of it,
	// 0 when there is none. Successors written by earlier builds carry the number themselves.
	internal static (string Name, int Number) SplitCompactionNumber(string displayName)
	{
		string name   = displayName;
		int    number = 0;
		if (displayName.Length > 3 && displayName[0] == '(')
		{
			int close = displayName.IndexOf(')');
			if (close > 1 && int.TryParse(displayName.Substring(1, close - 1), out int n))
			{
				number = n;
				name   = displayName.Substring(close + 1).TrimStart();
			}
		}

		return (name, number);
	}

	// The name a compacted-away session is left with: its compaction number in front of the plain name,
	// so the chain reads "(01) hello", "(02) hello" and the live conversation is always just "hello".
	internal static string CompactedName(string name, int number)
	{
		return $"({number:D2}) {name}";
	}
}