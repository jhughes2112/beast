using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;


// IDisplay implementation that builds a frame by compositing independent layer Screens:
//   BlockRenderer   → per-message BlockLayers; StackLayout lays them out and renders the visible window
//   SeparatorLayer  → the horizontal rule row with busy-animation overlay
//   InputLayer      → multi-row input text area + slash-command completion popup
//   StatusBarLayer  → left/center/right status bar
//   SessionTreeLayer → F10 session tree overlay (optional, on top of everything else)
// Each Blit call in Redraw is the "enable/disable" switch for that layer.
public class DisplayScreen : IDisplay
{
	private const string HelpText     = "Commands: /compact, /clear, /config, /role, /reload, /model <id>, /effort <level>, /finish, /verbose, /test, /quit  ·  Alt+V pastes images and files";
	private const int    MaxInputRows = 10;

	// Slash verbs forwarded to the agent; anything else is refused locally. The orchestrator's own
	// global-command set is folded in rather than copied, so a command added there can never be
	// silently dropped here — that mistake bit the /config wire commands twice, and it presents as
	// an unexplained hang because the request never leaves this process.
	private static readonly HashSet<string> AgentVerbs = BuildAgentVerbs();

	private static HashSet<string> BuildAgentVerbs()
	{
		// Per-session verbs, handled by the session's own command loop rather than the orchestrator.
		HashSet<string> verbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"compact", "model", "effort", "cancel", "attach", "pause", "resume", "unqueue"
		};
		foreach (string verb in AgentOrchestrator.GlobalCommands)
		{
			verbs.Add(verb);
		}

		return verbs;
	}

	internal static class Palette
	{
		// A restrained dark theme: accents are desaturated rather than primary, and the "colored"
		// backgrounds are dark neutral slates with only a hint of hue so text stays legible on them.
		public static readonly Rgb InputFg       = new Rgb(232, 232, 234); // crisp text on the input line
		public static readonly Rgb InputBg       = new Rgb( 34,  34,  38); // near-neutral dark input strip
		public static readonly Rgb Silver        = new Rgb(206, 206, 210); // primary body text (lifted for legibility)
		public static readonly Rgb BrightUser    = new Rgb(244, 244, 246); // user message text — bright but not pure white
		public static readonly Rgb UserBg        = new Rgb( 48,  50,  56); // dark slate behind user messages (was a too-bright grey)
		public static readonly Rgb MedGrey       = new Rgb(146, 146, 150); // secondary/muted text
		public static readonly Rgb ThinkingFg    = new Rgb(128, 128, 132); // dim, but a touch brighter than before
		public static readonly Rgb GhostFg       = new Rgb(116, 116, 120); // ghost-text dim version of InputFg
		public static readonly Rgb CopyIconFg    = new Rgb(130, 184, 222); // floating "copy block" affordance glyph
		public static readonly Rgb CopyIconBg    = new Rgb( 40,  40,  44); // small contrasting chip behind the copy glyph
		public static readonly Rgb PopupSelBg    = new Rgb( 66,  68,  74); // selected row in completion popup
		public static readonly Rgb Red           = new Rgb(214, 102, 102); // softened error red (was pure 255,0,0)
		public static readonly Rgb AlertFg       = new Rgb(255, 235, 235); // near-white on the alert band — maximum contrast
		public static readonly Rgb AlertBg       = new Rgb(128,  26,  26); // strong red band; nothing else on screen uses a full red background
		public static readonly Rgb Blue          = new Rgb( 98, 158, 204); // softened accent blue
		public static readonly Rgb Orange        = new Rgb(204, 140,  82); // softened amber (system)
		public static readonly Rgb Yellow        = new Rgb(206, 182, 112); // softened gold
		public static readonly Rgb HostFg        = new Rgb(255, 224,  64); // bright yellow: a command running on the user's own machine
		public static readonly Rgb HostOutputFg  = new Rgb(232, 214, 150); // its output, a step softer than the HOST: line
		public static readonly Rgb BrightWhite   = new Rgb(232, 232, 234);
		public static readonly Rgb ToolCallFg    = new Rgb(126, 192, 196); // calm teal header (was harsh cyan)
		public static readonly Rgb ToolCallBg    = new Rgb( 40,  48,  72); // dark blue-slate tool block; kept brighter than the response body so the call header reads as distinct
		public static readonly Rgb ToolCallErrFg = new Rgb(240, 208, 208); // pale red text on the error first line
		public static readonly Rgb ToolCallErrBg = new Rgb( 94,  50,  50); // muted red background for the error first line
		public static readonly Rgb ToolRespFg    = new Rgb(128, 174, 176); // muted teal
		public static readonly Rgb ToolRespBg    = new Rgb( 22,  30,  44); // same dark slate as FileBodyBg
		public static readonly Rgb FileBodyBg    = new Rgb( 22,  30,  44); // dark neutral slate (faint blue) for read/write file content
		public static readonly Rgb FileBodyFg    = new Rgb(206, 212, 222); // soft off-white text on the file body
		public static readonly Rgb FileErrBodyBg = new Rgb( 52,  32,  32); // muted dark red for the body of an errored tool call
		public static readonly Rgb FileErrBodyFg = new Rgb(238, 198, 198);
		public static readonly Rgb ScrollThumb   = new Rgb( 84,  84,  88); // 240
		public static readonly Rgb ScrollTrack   = new Rgb( 20,  20,  22); // 233
		public static readonly Rgb HoverBar      = new Rgb(124, 124, 128); // 244
		public static readonly Rgb SelectionTint = new Rgb( 70, 110, 170); // a dragged rectangle, about to be or just copied
		public static readonly Rgb Background    = new Rgb(  0,   0,   0);

		// Pre-built SGR strings derived from the palette above.
		public static readonly string BodyAnsi      = $"\x1b[38;2;{FileBodyFg.R};{FileBodyFg.G};{FileBodyFg.B}m\x1b[48;2;{FileBodyBg.R};{FileBodyBg.G};{FileBodyBg.B}m";
		public static readonly string ErrBodyAnsi   = $"\x1b[38;2;{FileErrBodyFg.R};{FileErrBodyFg.G};{FileErrBodyFg.B}m\x1b[48;2;{FileErrBodyBg.R};{FileErrBodyBg.G};{FileErrBodyBg.B}m";
		public static readonly string BodyBgAnsi    = $"\x1b[48;2;{FileBodyBg.R};{FileBodyBg.G};{FileBodyBg.B}m";
		public static readonly string ErrBodyBgAnsi = $"\x1b[48;2;{FileErrBodyBg.R};{FileErrBodyBg.G};{FileErrBodyBg.B}m";
		public static readonly string CallBgAnsi    = $"\x1b[48;2;{ToolCallBg.R};{ToolCallBg.G};{ToolCallBg.B}m";
		public static readonly string FileNameAnsi  = "\x1b[38;2;212;182;120m"; // soft gold filename highlight
		public static readonly string ResetAnsi     = "\x1b[39m";               // reset foreground only

		// Diff rows for the edit_file echo. Added lines use a soft dark blue (no green); removed lines a
		// muted dark red. The *HiBg variants are the slightly brighter background marking the intra-line
		// changed span. Each *Ansi sets both fg and the tinted row bg.
		public static readonly Rgb DiffAddFg   = new Rgb(198, 212, 232); // soft light text on the blue add row
		public static readonly Rgb DiffAddBg   = new Rgb( 30,  46,  76); // soft dark blue add row (a step up from the slate body)
		public static readonly Rgb DiffAddHiBg = new Rgb( 46,  74, 116); // brighter blue for the changed span
		public static readonly Rgb DiffDelFg   = new Rgb(216, 188, 188); // muted text on the red remove row
		public static readonly Rgb DiffDelBg   = new Rgb( 54,  32,  32); // muted dark red remove row background
		public static readonly Rgb DiffDelHiBg = new Rgb( 94,  54,  54); // brighter red for the changed span

		public static readonly string DiffAddAnsi   = $"\x1b[38;2;{DiffAddFg.R};{DiffAddFg.G};{DiffAddFg.B}m\x1b[48;2;{DiffAddBg.R};{DiffAddBg.G};{DiffAddBg.B}m";
		public static readonly string DiffAddHiAnsi = $"\x1b[48;2;{DiffAddHiBg.R};{DiffAddHiBg.G};{DiffAddHiBg.B}m";
		public static readonly string DiffDelAnsi   = $"\x1b[38;2;{DiffDelFg.R};{DiffDelFg.G};{DiffDelFg.B}m\x1b[48;2;{DiffDelBg.R};{DiffDelBg.G};{DiffDelBg.B}m";
		public static readonly string DiffDelHiAnsi = $"\x1b[48;2;{DiffDelHiBg.R};{DiffDelHiBg.G};{DiffDelHiBg.B}m";
	}

	// Collapse mode applied to each attached model; starts at the launch mode and follows Ctrl+O
	// cycling so session switches don't reset the user's chosen verbosity.
	private CollapseMode                _currentMode;
	private ConversationModel?          _model;
	private Func<string, Task>?         _sendAsync;
	private Func<string, string, Task>? _sendToAsync;
	private Action?                     _requestExit;
	private CancellationTokenSource?    _runCts;
	private Action?                     _frameDrain;

	// While the input loop drains inbound frames, Redraw only marks itself pending; the loop paints once
	// after the drain. Painting per streamed token re-parses the whole growing message each time, and once
	// that outpaces a fast model the drain never empties and input is starved.
	private bool _draining;
	private bool _redrawPending;

	private Action<string>? _sessionSwitchCallback;
	private Action<string>? _sessionDeleteCallback;

	// Session tree overlay state. Open from launch; F10 toggles it away and back.
	private bool _sessionTreeOpen = true;

	// /config modal overlay; created on first open so it can capture SendAsync.
	private ConfigOverlay? _configOverlay;

	// /role modal overlay: model preference order per role.
	private RoleOverlay? _roleOverlay;

	// HallMonitor's calibration progress for a new decision model; shown only while one runs or just ended.
	private readonly CalibrationPopup _calibrationPopup = new CalibrationPopup();
	// Whether the last frame showed it, so the tick loop redraws once when it should disappear.
	private bool _calibrationPopupDrawn;

	// Questions waiting for the user, asked one at a time, the first on screen and modal: a host_command
	// HallMonitor was unsure about, or what to do with the worktree on exit (AskChoice).
	private readonly List<ChoicePopup> _choices = new List<ChoicePopup>();
	// Whether the last frame showed the question's answers greyed out, so the tick loop redraws once they arm.
	private bool _choiceDrawnArming;

	// Host path of the session's agent state folder (bound at /root/.beast-state): dropped files are
	// staged in its attachments so the agent can read them and they go when the session is deleted.
	// Empty until the launcher supplies it.
	private string _agentStateDir = string.Empty;

	// Serializes submissions so an /attach and the text it belongs to always reach the agent as an
	// unbroken pair.
	private readonly SemaphoreSlim _sendGate            = new SemaphoreSlim(1, 1);
	private          int           _sessionTreeSelected = 0;
	// Sessions the user marked with Delete in the F10 tree; Enter asks before deleting them.
	private readonly HashSet<string>          _sessionMarked     = new HashSet<string>(StringComparer.Ordinal);
	private          int                      _sessionTreeScroll = 0;
	private          int                      _sessionActive     = 0;
	private          int                      _sessionTotal      = 0;
	private readonly List<SessionDisplayInfo> _sessionList       = new List<SessionDisplayInfo>();
	private          string                   _sessionActiveId   = "";
	// Any session in the list engaged, not just the one on screen. Drives the title bar animation.
	private          bool            _anySessionEngaged = false;
	private readonly HashSet<string> _waitingSessions   = new HashSet<string>(StringComparer.Ordinal);
	// The screen row of the F10 panel's Pause/Play button, for clicks.
	private int _treeButtonRow = -1;

	// Until when a second Ctrl+C or Ctrl+D leaves although an agent is still at work; 0 when not armed.
	private const int  ExitConfirmMs   = 3000;
	private       long _exitArmedUntil = 0;

	// A left press waits for its release: let go on the same cell it is a click, dragged to another cell it
	// selects the rectangle between the two, which is copied as the plain text on screen when let go. The
	// copied rectangle stays highlighted until the next press or key.
	private ConsoleInputEvent _pressEvent;
	private bool              _pressPending;
	private bool              _replayClick;
	private bool              _selecting;
	private bool              _selectionShown;
	private int               _selAnchorRow;
	private int               _selAnchorCol;
	private int               _selEndRow;
	private int               _selEndCol;
	// Where the calibration box was last drawn, so a click on it stays on it. Empty when it is not up.
	private Rect _calibrationPopupRect = new Rect(0, 0, 0, 0);

	private readonly List<string> _completions = new List<string> { "/verbose" };
	private readonly object       _consoleLock = new object();

	private string _currentInputText   = "";
	private int    _currentInputCursor = 0;

	// The first wrapped input line on screen when the input is taller than its rows. It follows the cursor
	// until the wheel scrolls the input, and follows again at the next edit or cursor move.
	private int  _inputTop           = 0;
	private bool _inputFollowsCursor = true;
	// Where the input rows were last drawn, so the wheel over them scrolls the input instead of the history.
	private int _inputStartRow  = -1;
	private int _inputRowsShown = 0;
	// Plain-text submissions that have been sent to the agent but not yet echoed back as a user
	// message — the agent decides when to consume them mid-turn. Shown as a dim ghost overlay just
	// above the input separator. Keyed by session id so each session keeps its own pending text: a
	// steer can sit queued a long time, and switching sessions must swap which pending text is shown.
	// Submissions accumulate per session and clear together when that session echoes a User frame
	// (ClearPendingGhost). Up on an empty input line asks the agent for the newest one back (/unqueue);
	// /cancel, which tears down the whole turn, removes them all. Guarded by _consoleLock.
	private readonly Dictionary<string, List<string>> _pendingGhost = new Dictionary<string, List<string>>();

	// Text the agent handed back for /unqueue, waiting for the input loop to put it in the input line.
	// Null when nothing is waiting. Guarded by _consoleLock.
	private string? _unqueuedText = null;

	// The session a question pulled the view away from while the user had text typed; the view goes back
	// there once every question is answered, since the typed text belongs to it. "" when none.
	private string _draftReturnId = "";
	private string _statusText    = "";
	// Status bar is laid out as three segments: left (path + mode), center (token/cost metrics),
	// right (model name). They're stored separately so each can be positioned independently.
	// The center segment is composed at draw time rather than stored as text, because the active
	// duration in it ticks between stats frames.
	private int     _statsCached     = 0;
	private int     _statsInput      = 0;
	private int     _statsOutput     = 0;
	private decimal _statsCost       = 0m;
	private int     _statsMaxContext = 0;
	private bool    _statsHaveTokens = false;
	// Time the viewed session has spent working, accumulated over its finished turns. The turn in
	// flight is added at draw time from the busy tick, so the figure ticks live and then stays put.
	private long   _statsActiveMs  = 0;
	private string _statsModelName = "";
	// Role of the most recent stats frame; shown in yellow at the right end of the separator line.
	private string _currentRole = "";

	// Bottom-left of the status bar is normally the rooted client path Beast was launched from.
	// SetStatus messages are transient: they replace the path for TransientStatusMs then revert.
	private       string _baseStatusText       = "";
	private       long   _transientStatusUntil = 0;
	private const int    TransientStatusMs     = 4000;

	// Optimistic override for the model name shown on the right side of the status bar. When the user
	// submits /model <id>, we set this immediately so the change is visible before the agent's next Stats
	// frame arrives. Cleared whenever a real Stats frame is received.
	private string _modelOverride = "";

	private float _historyScrollOffset = 0f;
	private float _scrollTarget        = 0f;
	private int   _lastWidth           = 0;
	private int   _lastHeight          = 0;

	private const float ScrollAlpha = 0.22f;

	// Auto-follow gating: following the active session is re-enabled only after the view has stayed
	// pinned to the bottom continuously for FollowDelayMs with no new output in the viewed session.
	// _followReadyTick holds the tick when that stable state began (0 = not stable). Output in the
	// viewed session, leaving the bottom, or any scroll/click gesture resets it. The F10 overlay
	// being open does not block it.
	private       long _followReadyTick = 0;
	private const int  FollowDelayMs    = 5000;

	private int _streamingSlot = -1;


	// Per-slot cached BlockLayer (collapsed + expanded Screens). Invalidated on width change or message update.
	private readonly Dictionary<int, BlockLayer> _blockCache = new Dictionary<int, BlockLayer>();
	// Per-slot render of each markdown message, kept across updates so new content is pushed, not re-parsed.
	private readonly Dictionary<int, MarkdownBlock> _markdownBlocks = new Dictionary<int, MarkdownBlock>();
	private          int _renderedWidth = 0;

	// Effective width of the history area (full terminal width, minus the session-tree panel when open).
	// Set every Redraw; used by mouse hit-testing so column math matches the reflowed layout.
	private int _historyWidth = 0;

	// Width text is laid out in: the history area less the scrollbar gutter. Horizontal panning of a
	// wide block is measured against this, since that is the width the viewport actually shows.
	private int _layoutWidth = 0;

	private const int ScrollbarGutter = 2;

	// The cached block composition — the session log as a StackLayout of pre-rendered block Screens.
	// It survives across frames untouched: a content update that keeps a block's height (the common case
	// for a streamed token) is patched in place via _dirtySlots, and the layout is rebuilt only when a
	// block appears, disappears, or changes height (or the width reflows, signaled by nulling this).
	// Mouse handlers also use it to map row→slot. _lastViewTop is the last rendered window offset (rows
	// from the top of the stack); anchoring and hit-testing are valid only while _stack is non-null.
	private          StackLayout? _stack;
	private readonly HashSet<int> _dirtySlots        = new HashSet<int>();
	private          int          _lastViewTop       = 0;
	private          int          _lastHistoryHeight = 0;

	private int _scrollbarTopRow    = 0;
	private int _scrollbarHeight    = 0;
	private int _scrollbarMaxOffset = 0;

	private int _hoverSlot = -1;
	// An event read while catching up on mouse moves, handled on the next pass of the input loop.
	private ConsoleInputEvent? _stashedInput;
	private long               _scrollbarShowUntil = 0;

	// A click-toggle (collapse/expand) requests that the toggled block stay pinned under the cursor through
	// the height change rather than letting the view jump. -1 means no pending request; _pendingToggleRow is
	// the terminal row the block's top should land on once the new layout is built.
	private int _pendingToggleSlot = -1;
	private int _pendingToggleRow  = 0;

	// Per-slot horizontal scroll offset (columns), for blocks whose wide code/tables extend past the viewport.
	// Absent / zero means the block sits at its left edge. Driven by horizontal wheel, Shift+wheel and
	// Alt/Shift+arrows over the hovered block.
	private readonly Dictionary<int, int> _blockHScroll    = new Dictionary<int, int>();
	private const    int                  HScrollWheelStep = 8;
	private const    int                  HScrollKeyStep   = 6;

	// Last known mouse position in terminal cell coordinates. -1 means "no mouse event seen yet" and
	// suppresses the cursor glow until the user actually moves the mouse over the window.
	private int _mouseRow = -1;
	private int _mouseCol = -1;

	// Cursor glow: a small radial brightening centered on the mouse position, applied as a final
	// overlay on the composited frame. Purely cosmetic; never alters cell characters or style.
	private const float CursorGlowRadius   = 6f;
	private const float CursorGlowStrength = 0.45f;

	// Completion popup state. Active whenever the input begins with '/' and at least one completion matches.
	private readonly List<string> _completionMatches     = new List<string>();
	private          int          _completionIndex       = 0;
	private          bool         _completionActive      = false;
	private const    int          CompletionPopupMaxRows = 5;
	private const    int          ScrollbarShowMs        = 1000;
	private const    int          ScrollbarFadeMs        = 350;

	private readonly StringBuilder _drawBuf = new StringBuilder(65536);
	private          StreamWriter? _bufferedOut;
	private          bool          _needsErase = true;

	// The previously emitted frame — what the terminal currently shows. Redraw diffs the new frame against
	// it and emits only the changed cells, which is what makes per-tick redraws (busy spinner, elapsed time,
	// cursor glow) affordable. Null (or a size mismatch) forces a full write.
	private Screen? _lastFrame;

	// Agent busy animation: driven by SeparatorLayer. State fields wired up here; arrays live in SeparatorLayer.
	private bool _agentBusy     = false;
	private long _busyStartTick = 0;
	private int  _processCount  = 0;
	// Incremented each time a new block type arrives (StreamStart or ToolCall) so the word changes per activity, not per clock tick.
	private int _busyWordIndex = 0;

	private int _currentAnimationIndex = 0;

	// An unattended run (beast -p): nobody is at the keyboard. Every key and mouse event is dropped but Ctrl+C,
	// a question takes its default answer, and a host command HallMonitor was unsure about is refused.
	private readonly bool _unattended;

	public DisplayScreen(CollapseMode initialMode, bool unattended = false)
	{
		_currentMode = initialMode;
		_unattended  = unattended;
	}

	public void Attach(ConversationModel model)
	{
		if (_model != null)
		{
			_model.MessageUpdated -= OnMessageUpdated;
		}

		_model                 = model;
		_model.Mode            = _currentMode;
		_model.MessageUpdated += OnMessageUpdated;
		lock (_consoleLock)
		{
			_blockCache.Clear();
			_markdownBlocks.Clear();
			_historyScrollOffset = 0f;
			_scrollTarget        = 0f;
			// Viewing a new session restarts the follow timer from scratch.
			_followReadyTick = 0;
			_needsErase      = true;
			// New conversation model — the previous composition and anchoring basis are invalid.
			_stack = null;
			_dirtySlots.Clear();
			if (_runCts != null)
			{
				Redraw();
			}
		}
	}

	public void SetStatus(string text)
	{
		lock (_consoleLock)
		{
			_statusText           = text;
			_transientStatusUntil = Environment.TickCount64 + TransientStatusMs;
			Redraw();
		}
	}

	public void SetStatsInfo(string model, string role, int promptTokens, int completionTokens, decimal totalCost, int maxContext, int contextTokens, int cachedTokens)
	{
		lock (_consoleLock)
		{
			_statsCached     = cachedTokens;
			_statsInput      = promptTokens;
			_statsOutput     = completionTokens;
			_statsCost       = totalCost;
			_statsMaxContext = maxContext;
			_statsHaveTokens = promptTokens > 0 || completionTokens > 0 || cachedTokens > 0;
			_statsModelName  = model;
			_currentRole     = role;
			// A real stats frame supersedes any optimistic /model override.
			_modelOverride = "";
			Redraw();
		}
	}

	// The viewed session's working time, as the agent counts it: time sending to and receiving from its
	// model, plus what its tools and child sessions report, and not time waiting at the gateway. Pushed with
	// its stats and whenever the viewed session changes, so a reloaded session shows what it has done.
	public void SetActiveTime(long activeMs)
	{
		lock (_consoleLock)
		{
			_statsActiveMs = activeMs;
			Redraw();
		}
	}

	// The center status segment: [duration] [cached] [input] [output] [%/total] [cost]. The three
	// token counts are a partition of the current context — cached prompt, fresh prompt, and what
	// the model has produced into it — so the fullness is summed from those same three numbers
	// rather than taken from the frame's own occupancy figure. Displaying a percentage the visible
	// counts could not account for is the whole complaint this layout exists to answer. Cost is the
	// lifetime, child-inclusive figure and trails the group.
	private string BuildStatsMetrics()
	{
		string metrics = "";
		if (_statsHaveTokens)
		{
			string duration = FormatActive(_statsActiveMs);
			int    used     = _statsCached + _statsInput + _statsOutput;
			string context  = _statsMaxContext > 0 && used > 0
				? $"  {(int)((double)used / _statsMaxContext * 100)}%/{_statsMaxContext}"
				: "";
			metrics = $"{duration} c:{_statsCached} i:{_statsInput} o:{_statsOutput}{context}  ${_statsCost:F4}";
		}
		return metrics;
	}

	// Compact, non-jittering duration: seconds under a minute, m:ss under an hour, h:mm:ss beyond.
	private static string FormatActive(long ms)
	{
		TimeSpan ts = TimeSpan.FromMilliseconds(ms);
		string   text;
		if (ts.TotalHours >= 1)
		{
			text = $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}";
		}
		else if (ts.TotalMinutes >= 1)
		{
			text = $"{ts.Minutes}:{ts.Seconds:D2}";
		}
		else
		{
			text = $"{(int)ts.TotalSeconds}s";
		}

		return text;
	}

	public void SetCompletions(IReadOnlyList<string> completions)
	{
		lock (_consoleLock)
		{
			_completions.Clear();
			_completions.Add("/verbose");
			foreach (string c in completions)
			{
				_completions.Add(c);
			}

			Redraw();
		}
	}

	// Entering/leaving the streaming state changes the slot's forced-expanded rendering even when its
	// content hasn't changed, so the slot is marked dirty here as well as on content updates.
	public void OnStreamStart(int streamIndex, FrameType type) { lock (_consoleLock) { _streamingSlot = streamIndex; _dirtySlots.Add(streamIndex); _busyWordIndex++; _followReadyTick = 0; } }
	public void OnStreamChunk(string chunk)
	{
		lock (_consoleLock)
		{
			_followReadyTick = 0;
		}
	}
	public void OnStreamEnd() { lock (_consoleLock) { if (_streamingSlot >= 0) { _dirtySlots.Add(_streamingSlot); } _streamingSlot = -1; } }

	public void SetProcessCount(int processes)
	{
		lock (_consoleLock)
		{
			_processCount = processes;
		}
	}

	public void SetAgentBusy(bool busy, long startTick)
	{
		lock (_consoleLock)
		{
			if (busy)
			{
				if (!_agentBusy)
				{
					_agentBusy = true;
					_busyWordIndex++;
					_currentAnimationIndex = Random.Shared.Next(SeparatorLayer.AnimationCount);
				}
				else if (startTick != _busyStartTick)
				{
					// A new stretch of work while the label never went down (processes kept it up between
					// turns): a fresh animation, as a label coming up would get.
					_busyWordIndex++;
					_currentAnimationIndex = Random.Shared.Next(SeparatorLayer.AnimationCount);
				}
				else
				{
					// New activity while already busy — advance the word.
					_busyWordIndex++;
				}
				// Always adopt the viewed session's turn-start tick so the duration tracks that
				// session, even when switching directly between two busy sessions.
				_busyStartTick = startTick;
			}
			else
			{
				_agentBusy = false;
				if (_streamingSlot >= 0)
				{
					_dirtySlots.Add(_streamingSlot);
				}

				_streamingSlot = -1;
				Redraw();
			}
		}
	}

	public void SetSendAsync(Func<string, Task> sendAsync) { _sendAsync = sendAsync; }

	// Session-pinned send, used by multi-part submissions so every part reaches the same session.
	public void SetSendToAsync(Func<string, string, Task> sendToAsync) { _sendToAsync = sendToAsync; }

	// The host folder holding the session's agent state, so dropped files can be staged where the agent sees them.
	public void SetAgentStateDir(string stateDir) { _agentStateDir = stateDir; }

	// Opens the /config picker (invoked when the user submits "/config").
	private void OpenConfigOverlay()
	{
		lock (_consoleLock)
		{
			if (_configOverlay == null)
			{
				_configOverlay = new ConfigOverlay(cmd => { _ = SendAsync(cmd); });
			}

			_configOverlay.Open();
		}
		Redraw();
	}

	// Opens the /role editor (invoked when the user submits "/role").
	private void OpenRoleOverlay()
	{
		lock (_consoleLock)
		{
			if (_roleOverlay == null)
			{
				_roleOverlay = new RoleOverlay(cmd => { _ = SendAsync(cmd); });
			}

			_roleOverlay.Open();
		}
		Redraw();
	}

	// Feeds a Config frame from the transport into whichever overlay it belongs to.
	public void OnConfigFrame(string json)
	{
		// The agent's startup no-models notice opens the picker proactively: with nothing
		// configured, no other part of the UI can do anything useful yet.
		if (json.Contains("\"kind\":\"no-models\"", StringComparison.Ordinal))
		{
			SetStatus("No models configured — pick an endpoint and enable some models.");
			OpenConfigOverlay();
			return;
		}

		bool consumed;
		lock (_consoleLock)
		{
			// The calibration popup and the role editor each claim only their own payload and decline
			// everything else, so all of them can share the one frame type.
			consumed = _calibrationPopup.OnConfigFrame(json);
			if (!consumed)
			{
				consumed = OnHostAskFrame(json);
			}

			if (!consumed)
			{
				consumed = _roleOverlay != null && _roleOverlay.OnConfigFrame(json);
			}

			if (!consumed)
			{
				consumed = _configOverlay != null && _configOverlay.OnConfigFrame(json);
			}
		}
		if (consumed)
		{
			Redraw();
		}
	}

	// Shows an agent error in the overlay's status line while it is open (no-op otherwise).
	public void OnConfigError(string text)
	{
		bool consumed;
		lock (_consoleLock)
		{
			consumed = _configOverlay != null && _configOverlay.ShowAgentError(text);
		}

		if (consumed)
		{
			Redraw();
		}
	}
	public void SetRequestExit(Action requestExit) { _requestExit = requestExit; }

	public void AskChoice(string title, List<string> lines, List<string> labels, int defaultIndex, int escapeIndex, Action<int> onChoice)
	{
		if (_unattended)
		{
			onChoice(defaultIndex);
			return;
		}
		List<ChoiceLine> text = new List<ChoiceLine>();
		foreach (string line in lines)
		{
			text.Add(new ChoiceLine(line, null, false));
		}

		lock (_consoleLock)
		{
			_choices.Add(new ChoicePopup(string.Empty, string.Empty, title, new Rgb(130, 150, 190), text, labels, defaultIndex, escapeIndex, 0, onChoice));
		}

		Redraw();
	}

	// The answers offered for a host command HallMonitor was unsure about, in this order; they go back to
	// the agent as /host-answer. Always and Never are remembered there, in ~/.beast/decisions.json.
	private static readonly string[] HostAnswers = { "always", "yes", "no", "never" };

	// A host command HallMonitor was unsure about, put to the user (host-ask), or taken back because its
	// tool call went away (host-ask-cancel). Called under the console lock. No is preselected and keys are
	// ignored for a moment, so a keystroke meant for the input line cannot approve a command.
	private bool OnHostAskFrame(string json)
	{
		bool claimed = false;
		if (json.Contains("\"host-ask", StringComparison.Ordinal))
		{
			System.Text.Json.Nodes.JsonNode? root = System.Text.Json.Nodes.JsonNode.Parse(json);
			string kind = root?["kind"]?.GetValue<string>() ?? string.Empty;
			string id   = root?["id"]?.GetValue<string>() ?? string.Empty;
			if (kind == "host-ask" && id.Length > 0 && _unattended)
			{
				// Nobody to ask: No, which the model sees as a refusal and works around.
				if (_sendAsync != null)
				{
					_ = _sendAsync($"/host-answer {id} no");
				}

				claimed = true;
			}
			else if (kind == "host-ask" && id.Length > 0)
			{
				string           shell   = root?["shell"]?.GetValue<string>() ?? string.Empty;
				string           command = root?["command"]?.GetValue<string>() ?? string.Empty;
				string           reason  = root?["reason"]?.GetValue<string>() ?? string.Empty;
				string           asker   = root?["sessionId"]?.GetValue<string>() ?? string.Empty;
				List<ChoiceLine> lines   = new List<ChoiceLine>
				{
					new ChoiceLine($"Run this {shell} command on your computer?", null, false),
					new ChoiceLine(string.Empty,           null, false),
					new ChoiceLine(     command, Palette.HostFg,  true)
				};
				if (reason.Length > 0)
				{
					lines.Add(new ChoiceLine(string.Empty, null, false));
					lines.Add(new ChoiceLine("HallMonitor is unsure: " + reason, Palette.MedGrey, false));
				}
				List<string> labels = new List<string> { "&Always", "&Yes", "&No", "Ne&ver" };
				_choices.Add(new ChoicePopup(id, asker, "HOST command", Palette.HostFg, lines, labels, 2, 2, 700, choice =>
				{
					if (_sendAsync != null)
					{
						_ = _sendAsync($"/host-answer {id} {HostAnswers[choice]}");
					}
				}));
				RefreshSessionActivity();
				claimed = true;
			}
			else if (kind == "host-ask-cancel")
			{
				for (int i = _choices.Count - 1; i >= 0; i--)
				{
					if (_choices[i].Id == id)
					{
						_choices.RemoveAt(i);
					}
				}
				RefreshSessionActivity();
				claimed = true;
			}
		}
		return claimed;
	}
	// Asks before deleting the sessions marked in the F10 tree (each with its descendants, from memory and
	// disk). A session still running is left alone. Deleting the root tears its whole tree down and the agent
	// starts a fresh session in its place. Called under the console lock; No is preselected.
	private void AskDeleteMarked()
	{
		List<string> ids   = new List<string>();
		List<string> lines = new List<string>();
		int          busy  = 0;
		foreach (SessionDisplayInfo s in _sessionList)
		{
			if (!_sessionMarked.Contains(s.Id))
			{
				continue;
			}

			if (s.IsBusy)
			{
				busy++;
			}
			else
			{
				ids.Add(s.Id);
				lines.Add("  " + s.Name);
			}
		}
		if (busy > 0)
		{
			lines.Add($"({busy} marked session(s) still running will be kept.)");
		}

		List<ChoiceLine> text = new List<ChoiceLine> { new ChoiceLine($"Delete {ids.Count} session(s) and everything under them?", null, false), new ChoiceLine(string.Empty, null, false) };
		foreach (string line in lines)
		{
			text.Add(new ChoiceLine(line, null, false));
		}

		List<string> labels = new List<string> { "&Delete", "&Cancel" };
		_choices.Add(new ChoicePopup(string.Empty, string.Empty, "Delete sessions", new Rgb(230, 90, 90), text, labels, 1, 1, 0, choice =>
		{
			lock (_consoleLock)
			{
				if (choice == 0)
				{
					// Each callback rebuilds the list via SetSessionList; clamp afterward, then preview whatever
					// now sits at the selection so the view follows.
					foreach (string id in ids)
					{
						_sessionDeleteCallback?.Invoke(id);
					}

					if (_sessionTreeSelected >= _sessionList.Count)
					{
						_sessionTreeSelected = Math.Max(0, _sessionList.Count - 1);
					}

					PreviewSelectedSession();
				}
				_sessionMarked.Clear();
				Redraw();
			}
		}));
		Redraw();
	}

	// The title bar animates while any session is engaged, and reads !! once nothing is and a host command
	// is waiting on the user. Called under the console lock.
	private void UpdateConsoleChrome()
	{
		ConsoleChrome.Update(_anySessionEngaged, _waitingSessions.Count > 0);
	}

	// Recomputes who is held up by a question and whether anything is still running. Costs a walk of the tree
	// per session, so it runs when those change rather than every tick. Called under the console lock.
	private void RefreshSessionActivity()
	{
		_waitingSessions.Clear();
		foreach (string id in ChoicePopup.WaitingSessions(_choices))
		{
			_waitingSessions.Add(id);
		}

		_anySessionEngaged = SessionTree.AnyEngaged(_sessionList, _waitingSessions);
	}

	// Keeps the view on the session whose approval comes up first, so the question on screen is read beside
	// the conversation that asked it. Run from the tick and not as frames arrive: a frame being processed
	// is routed by the session on view, which must not change under it. Called under the console lock.
	private void SnapToWaitingSession()
	{
		if (_waitingSessions.Count > 0)
		{
			string first = ChoicePopup.WaitingSessions(_choices)[0];
			if (!string.Equals(first, _sessionActiveId, StringComparison.Ordinal))
			{
				if (_currentInputText.Length > 0 && _draftReturnId.Length == 0)
				{
					_draftReturnId = _sessionActiveId;
				}

				_sessionSwitchCallback?.Invoke(first);
			}
		}
		else if (_draftReturnId.Length > 0)
		{
			// Every question is answered: take the view back to the session the typed text was meant for.
			string back    = _draftReturnId;
			_draftReturnId = "";
			bool known     = false;
			foreach (SessionDisplayInfo s in _sessionList)
			{
				known = known || string.Equals(s.Id, back, StringComparison.Ordinal);
			}

			if (known && !string.Equals(back, _sessionActiveId, StringComparison.Ordinal))
			{
				_sessionSwitchCallback?.Invoke(back);
			}
		}
	}

	// Pauses or plays every agent, from the orchestrator down: the agent walks the tree, whichever session
	// the command is sent from. A pause stops at once: streams and tools in flight are interrupted, and a
	// running command is killed. A tree with nothing for F9 to do is left alone. Called under the console lock.
	private void TogglePause()
	{
		PlayAction action = SessionTreeLayer.TreeAction(_sessionList);
		if (action != PlayAction.None)
		{
			_ = SendToAsync(_sessionActiveId, action == PlayAction.Pause ? "/pause" : "/resume");
		}
	}

	// Ctrl+C and Ctrl+D leave only while no agent is at work, so a stray press cannot drop a running session;
	// /quit still leaves at once. While something works, the status line says how to stop it first, and a
	// second press within ExitConfirmMs leaves anyway, so an agent that will not stop can never trap the user.
	private void RequestExitUnlessBusy()
	{
		bool busy;
		bool confirmed;
		lock (_consoleLock)
		{
			_followReadyTick = 0;
			// An agent loop at work, not the busy animation: that stays up while any process runs, and a
			// leftover one (a build server lingering after dotnet build) must not keep the user from leaving.
			busy            = SessionTreeLayer.TreeAction(_sessionList) == PlayAction.Pause;
			confirmed       = Environment.TickCount64 < _exitArmedUntil;
			_exitArmedUntil = busy && !confirmed ? Environment.TickCount64 + ExitConfirmMs : 0;
		}

		if (busy && !confirmed)
		{
			SetStatus("Agent is busy, stop it with F9  (press again to exit anyway)");
		}
		else
		{
			_requestExit?.Invoke();
		}
	}

	// Whether a window is over this cell, so the mouse must not reach what is behind it. /config, /role and a
	// question are modal and own the whole screen; the calibration box only covers its own corner.
	private bool MouseBlockedByWindow(int row, int col)
	{
		bool modal   = _choices.Count > 0 || (_configOverlay != null && _configOverlay.IsOpen) || (_roleOverlay != null && _roleOverlay.IsOpen);
		Rect box     = _calibrationPopupRect;
		bool overBox = col >= box.X && col < box.X + box.W && row >= box.Y && row < box.Y + box.H;
		return modal || overBox;
	}

	public void SetFrameDrain           (Action drain)                 { _frameDrain = drain; }
	public void SetSessionSwitchCallback(Action<string> switchTo)      { _sessionSwitchCallback = switchTo; }
	public void SetSessionDeleteCallback(Action<string> deleteSession) { _sessionDeleteCallback = deleteSession; }

	public void ClearPendingGhost(string sessionId)
	{
		lock (_consoleLock)
		{
			if (!_pendingGhost.TryGetValue(sessionId, out List<string>? queued) || queued.Count == 0)
			{
				return;
			}

			_pendingGhost.Remove(sessionId);
			// Only the viewed session's ghost is on screen, so a redraw is needed only for it.
			if (string.Equals(sessionId, _sessionActiveId, StringComparison.Ordinal))
			{
				Redraw();
			}
		}
	}

	public void SetPendingGhost(string sessionId, string[] lines)
	{
		lock (_consoleLock)
		{
			if (lines.Length == 0)
			{
				_pendingGhost.Remove(sessionId);
			}
			else
			{
				_pendingGhost[sessionId] = new List<string>(lines);
			}

			if (string.Equals(sessionId, _sessionActiveId, StringComparison.Ordinal))
			{
				Redraw();
			}
		}
	}

	// Whether the session on screen shows sent text the agent has not echoed back yet.
	private bool HasPendingGhost()
	{
		lock (_consoleLock)
		{
			bool pending = _pendingGhost.TryGetValue(_sessionActiveId, out List<string>? queued) && queued.Count > 0;
			return pending;
		}
	}

	public void OnUnqueued(string text)
	{
		lock (_consoleLock)
		{
			if (text.Length > 0)
			{
				_unqueuedText = _unqueuedText == null ? text : $"{_unqueuedText}\n{text}";
			}
			else
			{
				SetStatus("Too late: the agent already took that message");
			}
		}
	}

	public bool IsAutoTrackSuppressed()
	{
		lock (_consoleLock)
		{
			// Following is allowed once the view has sat pinned to the bottom (same threshold as
			// ApplyLayoutAnchoring) with no new output in the viewed session and no user input for the
			// full delay. The viewed session being busy does NOT block following — a session that is
			// working but producing nothing is exactly when the user wants to drift to live output.
			// Output in the viewed session, scrolling, clicking, or leaving the bottom resets the timer.
			// The F10 overlay being open does not suppress following. A waiting approval does: the view
			// belongs to the session that asked until the user has answered.
			if (_waitingSessions.Count > 0)
			{
				return true;
			}

			// Text in the input line is addressed to the session on screen: the view never leaves it on its own.
			if (_currentInputText.Length > 0)
			{
				return true;
			}

			if (_scrollTarget >= 0.5f)
			{
				return true;
			}

			if (_followReadyTick == 0)
			{
				return true;
			}

			return Environment.TickCount64 - _followReadyTick < FollowDelayMs;
		}
	}

	// Maintains the auto-follow timer: starts it when the view is pinned to the bottom, clears it the
	// instant that breaks. Viewed-session output resets it separately (see OnMessageUpdated). Called
	// every input tick under the lock.
	private void UpdateFollowTimer()
	{
		bool stable = _scrollTarget < 0.5f;
		if (stable)
		{
			if (_followReadyTick == 0)
			{
				_followReadyTick = Environment.TickCount64;
			}
		}
		else
		{
			_followReadyTick = 0;
		}
	}

	public void SetSessionCounts(int active, int total)
	{
		lock (_consoleLock)
		{
			_sessionActive = active;
			_sessionTotal  = total;
			Redraw();
		}
	}

	public void SetSessionList(IReadOnlyList<SessionDisplayInfo> sessions, string activeId)
	{
		lock (_consoleLock)
		{
			_sessionList.Clear();
			foreach (SessionDisplayInfo s in sessions)
			{
				_sessionList.Add(s);
			}

			_sessionActiveId = activeId;
			RefreshSessionActivity();

			// A marked session that has gone away is no longer marked.
			List<string> gone = new List<string>();
			foreach (string id in _sessionMarked)
			{
				bool present = false;
				foreach (SessionDisplayInfo s in _sessionList)
				{
					present = present || string.Equals(s.Id, id, StringComparison.Ordinal);
				}

				if (!present)
				{
					gone.Add(id);
				}
			}
			foreach (string id in gone)
			{
				_sessionMarked.Remove(id);
			}

			// The F10 selection drives the view, so it must always point at the session currently
			// being viewed. When the view changes on its own (auto-track follows a subagent) or the
			// tree is reordered, snap the cursor to the active session so the highlight and the view
			// stay in sync rather than pointing at a stale row.
			for (int i = 0; i < _sessionList.Count; i++)
			{
				if (string.Equals(_sessionList[i].Id, activeId, StringComparison.Ordinal))
				{
					_sessionTreeSelected = i;
					break;
				}
			}

			// Clamp selection to valid range.
			if (_sessionTreeSelected >= _sessionList.Count)
			{
				_sessionTreeSelected = Math.Max(0, _sessionList.Count - 1);
			}

			// Keep the selected row scrolled into view after a reorder.
			int visRows = Math.Max(1, _lastHeight - 6);
			if (_sessionTreeSelected < _sessionTreeScroll)
			{
				_sessionTreeScroll = _sessionTreeSelected;
			}
			else if (_sessionTreeSelected >= _sessionTreeScroll + visRows)
			{
				_sessionTreeScroll = _sessionTreeSelected - visRows + 1;
			}

			Redraw();
		}
	}

	public Task RunAsync(CancellationToken cancellationToken)
	{
		_runCts         = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		_baseStatusText = Path.GetFullPath(Directory.GetCurrentDirectory());
		_statusText     = _baseStatusText;

		Console.OutputEncoding = new UTF8Encoding(false);
		Console.InputEncoding  = new UTF8Encoding(false);
		Platform.Current.EnterTerminalModes();
		Platform.Current.ReapplyTerminalModes();

		_bufferedOut = new StreamWriter(
		Console.OpenStandardOutput(131072),
		new UTF8Encoding(false),
		131072,
		false);
		_bufferedOut.AutoFlush = false;
		Console.SetOut(_bufferedOut);

		_lastWidth  = Console.WindowWidth;
		_lastHeight = Console.WindowHeight;

		Console.Write("\x1b[?1049h"); // EnterAltScreen
		Console.Write("\x1b[?7l");    // DisableWrap
		Console.CursorVisible = false;

		// Measure real glyph widths on the live terminal now, while the probe owns the input stream:
		// mouse reporting is still off and the input loop hasn't started, so the only input records are
		// the probe's own CPR replies. The first Redraw below erases the probe's scratch row.
		lock (_consoleLock)
		{
			CharWidth.InitialProbe();
		}

		Console.Write("\x1b[?1000h\x1b[?1003h\x1b[?1006h"); // EnableMouse

		lock (_consoleLock)
		{
			Redraw();
		}

		InputLoop(_runCts.Token);

		RestoreTerminal();
		Platform.Current.RestoreTerminalModes();

		if (_bufferedOut != null)
		{
			StreamWriter restore = new StreamWriter(
				Console.OpenStandardOutput(),
				new UTF8Encoding(false));
			restore.AutoFlush = true;
			Console.SetOut(restore);
			_bufferedOut.Dispose();
			_bufferedOut = null;
		}
		return Task.CompletedTask;
	}

	// Emits the escape sequences that return the terminal to its normal state: disable mouse reporting,
	// re-enable line wrap, leave the alt screen, show the cursor. Idempotent — safe to call after RunAsync
	// already restored, or on a failure path where RunAsync never ran (the worktree chooser left the alt
	// screen up to show "Launching Sandbox…" and the sandbox then failed to start).
	public void RestoreTerminal()
	{
		Console.Write("\x1b[?1006l\x1b[?1003l\x1b[?1000l"); // DisableMouse
		Console.Write("\x1b[?7h");    // EnableWrap
		Console.Write("\x1b[?1049l"); // ExitAltScreen
		Console.Out.Flush();
		Console.CursorVisible = true;
	}

	private void OnMessageUpdated(DisplayMessage msg)
	{
		lock (_consoleLock)
		{
			// New output in the viewed session — the user is watching something happen here, so
			// restart the follow delay rather than drifting away to another active session.
			_followReadyTick = 0;
			_blockCache.Remove(msg.Index);
			_dirtySlots.Add(msg.Index);
			Redraw();
		}
	}

	// ------------------------------------------------------------------------------------------------------
	// Frame composition
	// ------------------------------------------------------------------------------------------------------

	private void Redraw()
	{
		if (_draining)
		{
			_redrawPending = true;
			return;
		}
		_redrawPending = false;

		int w = Console.WindowWidth;
		int h = Console.WindowHeight;
		if (w < 10 || h < 5)
		{
			return;
		}

		// When the session tree panel is open it claims the right edge, so the history reflows into the
		// remaining width rather than being painted over. Every width-dependent step below (block layout,
		// the rendered window, the scrollbar, hover/copy hit-testing) works in historyW, not the full w.
		int panelW   = _sessionTreeOpen ? Math.Min(52, Math.Max(36, w / 3)) : 0;
		int historyW = w - panelW;

		// Text is laid out across the whole history area. The scrollbar paints over its last ScrollbarGutter
		// columns only while it shows (it fades out a moment after scrolling stops), and dims only their
		// background, so text running under it stays readable and no column is given up to it.
		int layoutW   = Math.Max(1, historyW);
		_layoutWidth  = layoutW;
		_historyWidth = historyW;

		if (layoutW != _renderedWidth)
		{
			_blockCache.Clear();
			_markdownBlocks.Clear();
			// Block widths change with the viewport, so horizontal offsets no longer mean the same thing.
			_blockHScroll.Clear();
			_renderedWidth = layoutW;
			// Reflow changes every block height; the previous composition and anchoring basis are invalid.
			_stack = null;
		}

		if (w != _lastWidth || h != _lastHeight)
		{
			_lastWidth  = w;
			_lastHeight = h;
			_needsErase = true;
		}

		int rawInputRows = InputLayer.ComputeInputRows(_currentInputText, w);
		int inputRows    = Math.Min(rawInputRows, Math.Min(MaxInputRows, Math.Max(1, h / 3)));
		int skip         = InputTopFor(rawInputRows, inputRows, w);

		int statusRow    = h - 1;
		int inputEndRow  = h - 2;
		int inputStart   = inputEndRow - inputRows + 1;
		int separatorRow = inputStart - 1;
		_inputStartRow   = inputStart;
		_inputRowsShown  = inputRows;

		// Recompute completion matches each frame so the popup stays in sync with the buffer.
		RecomputeCompletions();
		int popupRows = _completionActive ? Math.Min(CompletionPopupMaxRows, _completionMatches.Count) : 0;
		int popupTop  = separatorRow - popupRows;

		// Calculate how many rows the pending ghost needs, so we can reserve dedicated layout space.
		int ghostRows = 0;
		lock (_consoleLock)
		{
			if (_pendingGhost.TryGetValue(_sessionActiveId, out List<string>? queued) && queued.Count > 0)
			{
				const string marker = "⧗ ";
				int          textWidth = Math.Max(1, layoutW - marker.Length);
				List<string> wrapped   = new List<string>();
				bool         first     = true;
				foreach (string entry in queued)
				{
					foreach (string raw in entry.Split('\n'))
					{
						string remaining = raw;
						do
						{
							string slice = remaining.Length > textWidth ? remaining.Substring(0, textWidth) : remaining;
							wrapped.Add((first ? marker : "  ") + slice);
							first     = false;
							remaining = remaining.Length > textWidth ? remaining.Substring(textWidth) : string.Empty;
						}
						while (remaining.Length > 0);
					}
				}
				ghostRows = Math.Min(MaxGhostRows, wrapped.Count);
			}
		}

		int historyH = Math.Max(0, popupTop - ghostRows);

		// 1. Bring the cached composition up to date. Dirty slots whose blocks kept their height are
		// patched into the existing layout in place — a streamed token that doesn't add a row re-renders
		// only its own block and moves nothing. Anything structural (a block appearing, hiding, or
		// changing height) rebuilds the layout: one BlockLayer per visible message, placements only —
		// no full-history Screen is ever built. SpacerRows=1 gives every block one row of breathing room
		// beneath it without making the spacer part of the block (so toggle/hover math stays clean).
		StackLayout? oldStack = _stack;
		bool         rebuilt  = false;
		if (_stack == null || (_dirtySlots.Count > 0 && !PatchDirtyBlocks(_stack, layoutW)))
		{
			_stack  = BuildStack(layoutW);
			rebuilt = true;
		}
		_dirtySlots.Clear();
		StackLayout stack = _stack;

		Cell bgCell = new Cell(' ', null, Palette.Background, CellStyle.None);

		int totalRows = stack.TotalRows;
		int maxOffset = Math.Max(0, totalRows - historyH);

		// 2. On a rebuild, re-anchor against the previous layout so block height changes (collapse,
		// expand, streaming growth, blocks appearing or hiding) keep the on-screen content stable,
		// then clamp the animation values into the new valid range. A click-toggle pins its own block
		// under the cursor and takes precedence over the generic frame-to-frame anchoring — except when
		// pinned to the bottom, where following new content is the right behavior. An in-place patch
		// moves nothing, so it never needs anchoring.
		if (rebuilt)
		{
			if (_pendingToggleSlot >= 0 && _scrollTarget >= 0.5f)
			{
				ResolvePendingToggleAnchor(stack, totalRows, historyH, maxOffset);
			}
			else
			{
				ApplyLayoutAnchoring(oldStack, stack);
			}
		}
		_pendingToggleSlot = -1;

		if (_scrollTarget > maxOffset)
		{
			_scrollTarget = maxOffset;
		}

		if (_scrollTarget < 0f)
		{
			_scrollTarget = 0f;
		}

		if (_historyScrollOffset > maxOffset)
		{
			_historyScrollOffset = maxOffset;
		}

		if (_historyScrollOffset < 0f)
		{
			_historyScrollOffset = 0f;
		}

		_scrollbarTopRow    = 0;
		_scrollbarHeight    = historyH;
		_scrollbarMaxOffset = maxOffset;

		// Scroll offset is "rows from the bottom"; convert to "rows from the top" of the stack.
		int viewOffsetFromTop = totalRows - historyH - (int)Math.Round(_historyScrollOffset);
		if (viewOffsetFromTop < 0)
		{
			viewOffsetFromTop = 0;
		}

		// Render only the visible window directly — cost scales with what is on screen, not history size.
		// The window is a fresh composite of the cached block Screens; the effects below (hover,
		// scrollbar, glow) apply to this copy, never to the cached content itself.
		Screen historyView = stack.RenderWindow(historyH, viewOffsetFromTop, bgCell, _blockHScroll);

		_lastViewTop       = viewOffsetFromTop;
		_lastHistoryHeight = historyH;

		// 3. Hover effect: brightens the whole hovered-block rectangle.
		if (_hoverSlot >= 0)
		{
			BlockPlacement? p = stack.PlacementOfSlot(_hoverSlot);
			if (p.HasValue)
			{
				BlockPlacement bp           = p.Value;
				int            topInView    = bp.Top - viewOffsetFromTop;
				int            bottomInView = bp.Bottom - viewOffsetFromTop;
				int            clipTop      = Math.Max(       0,    topInView);
				int            clipBottom   = Math.Min(historyH, bottomInView);
				if (clipBottom > clipTop)
				{
					Rect hoverRect = new Rect(0, clipTop, layoutW, clipBottom - clipTop);
					new ChannelBrightnessEffect(fgFactor: 1.3f, bgFactor: 1.075f).Apply(historyView, hoverRect);
					// Small lerp-to-white on the background so the highlight is still visible when
					// the underlying cell bg is true black (where multiplicative scaling does nothing).
					new BackgroundTintEffect(Rgb.White, 0.03f).Apply(historyView, hoverRect);
				}
			}
		}

		// The history window is the full history width; the composite is made first and the scrollbar is
		// tinted onto the frame over its last columns.
		Screen frame = new Screen(w, h, bgCell);
		frame.Blit(historyView, 0, 0, BlendMode.Normal, null);

		// 4. Scrollbar overlay (the gutter columns). Time-based opacity fades in/out.
		const float ScrollbarMaxOpacity = 0.5f;
		float scrollbarOpacity = ComputeScrollbarOpacity() * ScrollbarMaxOpacity;
		int   thumbH           = 0;
		int   thumbTop         = 0;

		// Background only, so the gutter's text keeps its characters and colors and a line running under
		// the scrollbar stays readable. The dim track stays whenever there is anything to scroll; only the
		// thumb fades in while scrolling and out a moment after.
		if (maxOffset > 0)
		{
			Rect trackRect = new Rect(historyW - ScrollbarGutter, 0, ScrollbarGutter, historyH);
			new BackgroundTintEffect(Palette.ScrollTrack, ScrollbarMaxOpacity).Apply(frame, trackRect);
		}

		if (maxOffset > 0 && scrollbarOpacity > 0.01f)
		{
			thumbH   = Math.Max(1, (int)Math.Round((double)historyH * historyH / Math.Max(1, totalRows)));
			thumbTop = (int)Math.Round((double)(maxOffset - _historyScrollOffset) / maxOffset * (historyH - thumbH));
			thumbTop = Math.Max(0, Math.Min(historyH - thumbH, thumbTop));

			if (thumbH > 0)
			{
				Rect thumbRect = new Rect(historyW - ScrollbarGutter, thumbTop, ScrollbarGutter, thumbH);
				new BackgroundTintEffect(Palette.ScrollThumb, scrollbarOpacity).Apply(frame, thumbRect);
			}
		}

		// 5. Composite the remaining layers onto the full-frame Screen.

		// Separator layer. Carries the "{Role} F10(N/T)" status at its right end.
		Screen sep = SeparatorLayer.Build(w, _agentBusy, _busyStartTick, _busyWordIndex, _currentAnimationIndex, _currentRole, _sessionActive, _sessionTotal, _processCount);
		frame.Blit(sep, 0, separatorRow, BlendMode.Normal, null);

		// The console tab title/icon is kept current by the tick loop (UpdateConsoleChrome): it follows every
		// session, so it has to move even while nothing on screen needs a redraw.

		// Input layer.
		string ghostSuffix = ComputeGhostSuffix();
		Screen inputScreen = InputLayer.Build(_currentInputText, w, inputRows, skip, ghostSuffix);
		frame.Blit(inputScreen, 0, inputStart, BlendMode.Normal, null);

		// Completion popup layer.
		if (popupRows > 0)
		{
			Screen popupScreen = InputLayer.BuildCompletionPopup(w, popupRows, _completionMatches, _completionIndex);
			frame.Blit(popupScreen, 0, popupTop, BlendMode.Normal, null);
		}

		// Pending-input ghost: a dim strip sitting at the bottom of the history area (between
		// history and the popup/separator), showing steering text already sent but not yet
		// consumed by the agent. Renders in the reserved ghostRows space.
		if (ghostRows > 0)
		{
			RenderPendingGhost(frame, w, layoutW, historyH, ghostRows);
		}

		// Status bar layer.
		if (_transientStatusUntil > 0 && Environment.TickCount64 >= _transientStatusUntil)
		{
			_transientStatusUntil = 0;
			_statusText           = _baseStatusText;
		}
		string modeName     = _model != null ? _model.Mode.ToString() : "";
		string left         = string.IsNullOrEmpty(modeName) ? _statusText : $"{_statusText}  {modeName}";
		string right        = !string.IsNullOrEmpty(_modelOverride) ? _modelOverride : _statsModelName;
		string center       = BuildStatsMetrics();
		Screen statusScreen = StatusBarLayer.Build(left, center, right, w);
		frame.Blit(statusScreen, 0, statusRow, BlendMode.Normal, null);

		// Session tree overlay layer (optional): narrow right-side panel so agent output stays visible.
		// The history was already laid out in historyW (= w - panelW), so the panel sits flush beside it
		// rather than on top of it.
		if (_sessionTreeOpen)
		{
			Screen treeOverlay = SessionTreeLayer.Build(_sessionList, _sessionTreeSelected, _sessionTreeScroll, panelW, historyH, _sessionActiveId, _sessionMarked, _waitingSessions);
			_treeButtonRow     = historyH - 1;
			// Replace (opaque) so underline/italic in the content behind the panel does not bleed through.
			frame.Blit(treeOverlay, historyW, 0, BlendMode.Replace, null);
		}

		// /config and /role overlays: centered modals above everything except the cursor glow.
		if (_configOverlay != null && _configOverlay.IsOpen)
		{
			Screen cfg = _configOverlay.Build(w, h);
			frame.Blit(cfg, Math.Max(0, (w - cfg.W) / 2), Math.Max(0, (h - cfg.H) / 2), BlendMode.Replace, null);
		}
		if (_roleOverlay != null && _roleOverlay.IsOpen)
		{
			Screen roleScreen = _roleOverlay.Build(w, h);
			frame.Blit(roleScreen, Math.Max(0, (w - roleScreen.W) / 2), Math.Max(0, (h - roleScreen.H) / 2), BlendMode.Replace, null);
		}

		// HallMonitor calibration progress: a small box in the top-right corner, above the history.
		_calibrationPopupDrawn = _calibrationPopup.Visible;
		if (_calibrationPopupDrawn)
		{
			Screen popup          = _calibrationPopup.Build(w);
			_calibrationPopupRect = new Rect(Math.Max(0, w - popup.W - 2), 1, popup.W, popup.H);
			frame.Blit(popup, _calibrationPopupRect.X, 1, BlendMode.Replace, null);
		}
		else
		{
			_calibrationPopupRect = new Rect(0, 0, 0, 0);
		}

		// A question waiting for the user: centered above everything else.
		_choiceDrawnArming = _choices.Count > 0 && _choices[0].Arming;
		if (_choices.Count > 0)
		{
			Screen question = _choices[0].Build(w, h, _choices.Count - 1);
			frame.Blit(question, Math.Max(0, (w - question.W) / 2), Math.Max(0, (h - question.H) / 2), BlendMode.Replace, null);
		}

		// Cursor glow layer (applied last so it lifts all underlying layers).
		if (_mouseRow >= 0 && _mouseCol >= 0)
		{
			int  rad      = (int)Math.Ceiling(CursorGlowRadius);
			Rect glowRect = new Rect(_mouseCol - rad, _mouseRow - rad, rad * 2 + 1, rad * 2 + 1);
			new CursorGlowEffect(_mouseCol, _mouseRow, CursorGlowRadius, CursorGlowStrength).Apply(frame, glowRect);
		}

		// Copy affordance: a two-cell "copy block" glyph on the mouse's row, six columns left of the
		// scrollbar (so clicking it never lands on the scrollbar and scrolls). ⧉ is narrow in terminals
		// (cursor advance of 1), so a trailing space is appended to make both cells share CopyIconBg. Shown whenever the mouse is
		// over a copyable block in the history area — including while the F10 panel is open, where it tracks
		// the narrowed history width and sits just left of the moved scrollbar rather than hiding under the
		// panel. Drawn after the glow (and after the panel) so it stays crisp. Clicking it copies that block
		// (Shift+click appends) — handled in the MouseClick branch.
		// Not while a rectangle is selected: the glyph would be copied with the text under it.
		bool selecting = _selecting || _selectionShown;
		if (!selecting && _mouseRow >= 0 && _mouseRow < historyH && _mouseCol >= 0 && _mouseCol < historyW && SlotAtTerminalRow(_mouseRow).HasValue)
		{
			frame.WriteText(historyW - 6, _mouseRow, "⧉ ", Palette.CopyIconFg, Palette.CopyIconBg, CellStyle.Bold);
		}

		// A dragged rectangle: only the background is tinted, so the characters copied are the ones drawn.
		if (selecting)
		{
			new BackgroundTintEffect(Palette.SelectionTint, 0.55f).Apply(frame, SelectionRect());
		}

		// 6. Emit. With a matching previous frame only the changed cells are written; a first frame,
		// resize, or explicit erase falls back to a full write.
		_drawBuf.Clear();
		_drawBuf.Append("\x1b[?25l"); // HideCursor
		if (_needsErase || _lastFrame == null || _lastFrame.W != w || _lastFrame.H != h)
		{
			if (_needsErase)
			{
				_drawBuf.Append("\x1b[2J");
				_needsErase = false;
			}
			ScreenAnsiWriter.Write(_drawBuf, frame, startRow: 1, startCol: 1);
		}
		else
		{
			ScreenAnsiWriter.WriteDiff(_drawBuf, frame, _lastFrame, startRow: 1, startCol: 1);
		}
		_lastFrame = frame;

		// The cursor's line may be scrolled out of the input's rows by the wheel: then no cursor is shown.
		(int curRow, int curCol) = GetCursorScreenPos(inputStart, skip, w);
		if (curRow >= inputStart && curRow < inputStart + inputRows)
		{
			_drawBuf.Append("\x1b[").Append(Math.Max(1, Math.Min(h, curRow + 1))).Append(';').Append(Math.Max(1, curCol + 1)).Append('H');
			_drawBuf.Append("\x1b[?25h");
		}
		else
		{
			_drawBuf.Append("\x1b[?25l");
		}

		Console.Write(_drawBuf);
		Console.Out.Flush();
	}

	// Builds a fresh composition: one BlockLayer per visible message, in order.
	private StackLayout BuildStack(int w)
	{
		StackLayout stack = new StackLayout(w, spacerRows: 1);
		if (_model != null)
		{
			foreach (DisplayMessage msg in _model.Messages)
			{
				if (ConversationModel.ShouldHide(msg.Type, _model.Mode))
				{
					continue;
				}

				if (msg.Length == 0)
				{
					continue;
				}

				stack.Add(BuildLayerFor(msg, w));
			}
		}
		return stack;
	}

	// Builds (or pulls from cache) the BlockLayer for one visible message. Both the collapsed and the
	// expanded Screens are pre-rendered so toggles and copies swap between them without re-rendering.
	private BlockLayer BuildLayerFor(DisplayMessage msg, int w)
	{
		BlockLayer built = MarkdownBlock.Handles(msg.Type) ? MarkdownLayer(msg, w) : PlainLayer(msg, w);
		// Force the streaming slot fully expanded so the user always sees content as it arrives. Once
		// streaming ends the normal collapsed state takes over. This picks a view only; it never changes
		// how the block renders.
		bool expanded = !msg.Collapsed || msg.Index == _streamingSlot;
		return new BlockLayer(msg.Index, built.Collapsed, built.Expanded, expanded);
	}

	// A markdown message keeps one MarkdownBlock per slot: content that only grew is pushed onto it, so a
	// streaming message re-parses just its open block and a finished one is never re-parsed at all.
	private BlockLayer MarkdownLayer(DisplayMessage msg, int w)
	{
		if (!_markdownBlocks.TryGetValue(msg.Index, out MarkdownBlock? block) || !block.Follows(msg, w))
		{
			block                      = new MarkdownBlock(msg, w);
			_markdownBlocks[msg.Index] = block;
		}
		return block.Build(msg);
	}

	// Any other message is rebuilt after it changes (OnMessageUpdated drops its cached layer) and reused
	// until then.
	private BlockLayer PlainLayer(DisplayMessage msg, int w)
	{
		if (!_blockCache.TryGetValue(msg.Index, out BlockLayer? layer))
		{
			layer                  = BlockRenderer.Build(msg, w);
			_blockCache[msg.Index] = layer;
		}
		return layer;
	}

	// Applies dirty-slot updates to the cached composition in place. Returns false when any change is
	// structural — a block appeared, disappeared, or changed height — and the layout must be rebuilt.
	// Replacements applied before a failure are harmless: they kept their heights, and the rebuild that
	// follows re-pulls every layer from the block cache anyway.
	private bool PatchDirtyBlocks(StackLayout stack, int w)
	{
		bool patched = _model != null;
		if (_model != null)
		{
			foreach (int slot in _dirtySlots)
			{
				if (slot < 0 || slot >= _model.Messages.Count)
				{
					continue;
				}

				DisplayMessage msg     = _model.Messages[slot];
				bool           visible = !ConversationModel.ShouldHide(msg.Type, _model.Mode) && msg.Length > 0;
				bool           present = stack.PlacementOfSlot(slot).HasValue;
				if (visible != present)
				{
					patched = false;
					break;
				}
				if (visible && !stack.TryReplaceBlock(BuildLayerFor(msg, w)))
				{
					patched = false;
					break;
				}
			}
		}
		return patched;
	}

	// Re-anchors the scroll offset so on-screen content stays put when the block layout changes
	// (collapse/expand toggles, streaming growth, blocks appearing or hiding). The offset is measured
	// in rows from the bottom, which already follows content through changes entirely above the view
	// top, so only blocks at or below the view top need an explicit correction. Walks the new layout
	// against the previous frame's layout and sums the required correction per changed block.
	// Pins the just-toggled block so its top lands on the requested terminal row in the newly built layout.
	// Sets the scroll offset directly (rows-from-bottom), clamped into the valid range, so collapsing a block
	// that filled the viewport leaves it visible under the cursor instead of snapping the view to the top.
	private void ResolvePendingToggleAnchor(StackLayout stack, int totalRows, int historyH, int maxOffset)
	{
		BlockPlacement? tp = stack.PlacementOfSlot(_pendingToggleSlot);
		if (!tp.HasValue)
		{
			return;
		}

		int   desiredViewTop = tp.Value.Top - _pendingToggleRow;
		float offset         = totalRows - historyH - desiredViewTop;
		if (offset < 0f)
		{
			offset = 0f;
		}

		if (offset > maxOffset)
		{
			offset = maxOffset;
		}

		_historyScrollOffset = offset;
		_scrollTarget        = offset;
	}

	// Pans the block currently under the cursor by delta columns (positive = right). Clamped so it never
	// scrolls past the block's content; a block no wider than the viewport ignores the gesture. Called under
	// _consoleLock. Returns true if a scrollable block absorbed the gesture.
	private bool ScrollHoveredBlockHorizontally(int delta)
	{
		if (_hoverSlot < 0 || _stack == null)
		{
			return false;
		}

		int blockW = _stack.BlockWidthOfSlot(_hoverSlot);
		int maxOff = blockW - _layoutWidth;
		if (maxOff <= 0)
		{
			return false; // nothing hidden to the side
		}

		int cur  = _blockHScroll.TryGetValue(_hoverSlot, out int v) ? v : 0;
		int next = cur + delta;
		if (next < 0)
		{
			next = 0;
		}

		if (next > maxOff)
		{
			next = maxOff;
		}

		if (next == 0)
		{
			_blockHScroll.Remove(_hoverSlot);
		}
		else
		{
			_blockHScroll[_hoverSlot] = next;
		}

		Redraw();
		return true;
	}

	private void ApplyLayoutAnchoring(StackLayout? oldStack, StackLayout stack)
	{
		if (oldStack == null)
		{
			return;
		}
		// Pinned to the bottom: follow new content instead of anchoring (the normal streaming case).
		if (_scrollTarget < 0.5f)
		{
			return;
		}

		int oldViewTop = _lastViewTop;
		IReadOnlyList<BlockPlacement> oldP = oldStack.Placements;
		IReadOnlyList<BlockPlacement> newP = stack.Placements;
		int spacer = stack.SpacerRows;

		int shift    = 0; // correction to apply to the from-bottom offsets
		int cumDelta = 0; // total height delta walked so far, for mapping new coordinates to old
		int iOld     = 0;
		int iNew     = 0;
		while (iOld < oldP.Count || iNew < newP.Count)
		{
			bool haveOld = iOld < oldP.Count;
			bool haveNew = iNew < newP.Count;
			bool takeOld = haveOld && (!haveNew || oldP[iOld].SlotIndex <= newP[iNew].SlotIndex);
			bool takeNew = haveNew && (!haveOld || newP[iNew].SlotIndex <= oldP[iOld].SlotIndex);

			if (takeOld && takeNew)
			{
				// Slot present in both frames: a plain height change.
				BlockPlacement op = oldP[iOld++];
				BlockPlacement np = newP[iNew++];
				int            d  = np.Height - op.Height;
				if (d != 0)
				{
					shift    += ClassifyShift(op.Top, op.Bottom, oldViewTop, d);
					cumDelta += d;
				}
			}
			else if (takeOld)
			{
				// Block disappeared (hidden or cleared); its spacer row goes with it.
				BlockPlacement op = oldP[iOld++];
				int            d  = -(op.Height + spacer);
				shift            += ClassifyShift(op.Top, op.Bottom, oldViewTop, d);
				cumDelta         += d;
			}
			else
			{
				// Block appeared. Map its new top back into the previous frame's coordinates so it
				// can be classified against the old view top like everything else.
				BlockPlacement np     = newP[iNew++];
				int            d      = np.Height + spacer;
				int            effTop = np.Top - cumDelta;
				shift                += ClassifyShift(effTop, effTop + d, oldViewTop, d);
				cumDelta             += d;
			}
		}

		if (shift != 0)
		{
			_historyScrollOffset += shift;
			_scrollTarget        += shift;
		}
	}

	// How much of a block's height delta must be applied to the from-bottom scroll offset:
	//   entirely above the view top → 0 (from-bottom offsets follow content above automatically)
	//   at or below the view top    → d (keeps the view's top row on the same content)
	//   straddling the view top     → growth keeps the visible rows fixed (d); shrink leaves the
	//                                 bottom of the screen anchored (0)
	private static int ClassifyShift(int top, int bottom, int viewTop, int d)
	{
		int result;
		if (bottom <= viewTop)
		{
			result = 0;
		}
		else if (top >= viewTop)
		{
			result = d;
		}
		else
		{
			result = d > 0 ? d : 0;
		}

		return result;
	}

	// ------------------------------------------------------------------------------------------------------
	// Input utilities (instance wrappers over InputLayer static methods)
	// ------------------------------------------------------------------------------------------------------

	private (int Row, int Col) GetCursorScreenPos(int inputStartRow, int skip, int w)
	{
		(int lineIdx, int col) = InputLayer.CursorInInputLines(_currentInputText, _currentInputCursor, w);
		return (inputStartRow + lineIdx - skip, col);
	}

	// The dragged rectangle, corners inclusive, whichever way the drag went.
	private Rect SelectionRect()
	{
		int left = Math.Min(_selAnchorCol, _selEndCol);
		int top  = Math.Min(_selAnchorRow, _selEndRow);
		return new Rect(left, top, Math.Abs(_selEndCol - _selAnchorCol) + 1, Math.Abs(_selEndRow - _selAnchorRow) + 1);
	}

	// The characters drawn in a rectangle of the screen, one line per row with its trailing spaces dropped:
	// no colors or styles, and a wide glyph's reserved second cell is not repeated as a space.
	internal static string TextInRect(Screen screen, Rect rect)
	{
		Rect          r     = rect.Intersect(screen.Bounds);
		List<string>  lines = new List<string>();
		StringBuilder line  = new StringBuilder();
		for (int y = r.Y; y < r.Bottom; y++)
		{
			line.Clear();
			for (int x = r.X; x < r.Right; x++)
			{
				char ch = screen.Get(x, y).Ch;
				line.Append(ch == '\0' ? ' ' : ch);
				if (CharWidth.Of(ch) == 2)
				{
					x++;
				}
			}
			lines.Add(line.ToString().TrimEnd());
		}
		return string.Join("\n", lines);
	}

	// Copies what the drag covered, as drawn in the last frame, and keeps it highlighted. Called under the console lock.
	private void CopySelection()
	{
		Rect rect       = SelectionRect();
		_selecting      = false;
		_selectionShown = true;
		if (_lastFrame != null)
		{
			Platform.Current.SetClipboardText(TextInRect(_lastFrame, rect));
			SetStatus(rect.H == 1 ? "Copied 1 line" : $"Copied {rect.H} lines");
		}
	}

	// The first input line to draw: scrolled by the wheel, or moved just enough to keep the cursor's line in
	// view, and never past either end of the text.
	private int InputTopFor(int rawInputRows, int inputRows, int w)
	{
		if (_inputFollowsCursor)
		{
			(int lineIdx, int _) = InputLayer.CursorInInputLines(_currentInputText, _currentInputCursor, w);
			if (lineIdx < _inputTop)
			{
				_inputTop = lineIdx;
			}
			else if (lineIdx >= _inputTop + inputRows)
			{
				_inputTop = lineIdx - inputRows + 1;
			}
		}

		_inputTop = Math.Clamp(_inputTop, 0, rawInputRows - inputRows);
		return _inputTop;
	}

	private float ComputeScrollbarOpacity()
	{
		long now = Environment.TickCount64;
		if (_scrollbarShowUntil == 0 || now >= _scrollbarShowUntil)
		{
			return 0f;
		}

		long remaining = _scrollbarShowUntil - now;
		if (remaining >= ScrollbarFadeMs)
		{
			return 1f;
		}

		return (float)remaining / ScrollbarFadeMs;
	}

	// Refresh _completionMatches/_completionIndex/_completionActive based on the current input buffer.
	// Active only when the buffer starts with '/' and at least one completion is a prefix match.
	private void RecomputeCompletions()
	{
		_completionMatches.Clear();
		if (string.IsNullOrEmpty(_currentInputText) || _currentInputText[0] != '/')
		{
			_completionActive = false;
			_completionIndex  = 0;
			return;
		}
		foreach (string c in _completions)
		{
			if (c.StartsWith(_currentInputText, StringComparison.OrdinalIgnoreCase) && c.Length > _currentInputText.Length)
			{
				_completionMatches.Add(c);
			}
		}
		if (_completionMatches.Count == 0)
		{
			_completionActive = false;
			_completionIndex  = 0;
			return;
		}
		_completionActive = true;
		if (_completionIndex < 0 || _completionIndex >= _completionMatches.Count)
		{
			_completionIndex = 0;
		}
	}

	// Returns the substring that would be appended if Tab were pressed right now, or empty if no popup.
	private string ComputeGhostSuffix()
	{
		if (!_completionActive || _completionMatches.Count == 0)
		{
			return string.Empty;
		}

		string pick = _completionMatches[_completionIndex];
		if (pick.Length <= _currentInputText.Length)
		{
			return string.Empty;
		}

		return pick.Substring(_currentInputText.Length);
	}

	private const int MaxGhostRows = 5;

	// Renders the pending-input ghost as a dim, full-width strip in the reserved ghostRows space.
	// The ghost occupies rows [ghostTop, ghostTop + ghostRows - 1], where ghostTop is the first row
	// below the history view. Submissions are flattened and wrapped to the history width; when they
	// exceed MaxGhostRows only the most recent rows are shown.
	private void RenderPendingGhost(Screen frame, int w, int historyW, int ghostTop, int ghostRows)
	{
		if (ghostTop < 0 || w <= 0 || historyW <= 0 || ghostRows <= 0)
		{
			return;
		}

		List<string> entries;
		lock (_consoleLock)
		{
			if (!_pendingGhost.TryGetValue(_sessionActiveId, out List<string>? queued) || queued.Count == 0)
			{
				return;
			}

			entries = new List<string>(queued);
		}

		const string marker = "⧗ ";
		const string indent = "  ";
		// Use historyW (the history area width) for wrapping so the reserved rows match.
		int textWidth = Math.Max(1, historyW - marker.Length);

		// Flatten every submission to raw lines, then hard-wrap each to the available width. The very
		// first row carries the queued marker; all others are indented to align beneath it.
		List<string> wrapped = new List<string>();
		bool         first   = true;
		foreach (string entry in entries)
		{
			foreach (string raw in entry.Split('\n'))
			{
				string remaining = raw;
				do
				{
					string slice = remaining.Length > textWidth ? remaining.Substring(0, textWidth) : remaining;
					wrapped.Add((first ? marker : indent) + slice);
					first     = false;
					remaining = remaining.Length > textWidth ? remaining.Substring(textWidth) : string.Empty;
				}
				while (remaining.Length > 0);
			}
		}

		if (wrapped.Count == 0)
		{
			return;
		}

		// Keep the most recent rows when the queue is taller than the cap.
		int show       = Math.Min(ghostRows, wrapped.Count);
		int firstIndex = wrapped.Count - show;

		for (int i = 0; i < show; i++)
		{
			int    row  = ghostTop + i;
			string line = wrapped[firstIndex + i];
			// Full-width strip so it reads as a floating object over the history beneath it.
			frame.WriteText(0, row, line.PadRight(w), Palette.GhostFg, Palette.InputBg, CellStyle.None);
		}
	}

	private void SetInput(string text, int cursor)
	{
		lock (_consoleLock)
		{
			_currentInputText   = text;
			_currentInputCursor = cursor;
			_inputFollowsCursor = true;
			Redraw();
		}
	}

	// Switches the display to the overlay's highlighted session so its contents are visible behind
	// the panel while navigating. Called with _consoleLock held; the switch callback re-enters
	// Attach on this thread, which is safe because the lock is reentrant.
	private void PreviewSelectedSession()
	{
		if (_sessionTreeSelected >= 0 && _sessionTreeSelected < _sessionList.Count)
		{
			_sessionSwitchCallback?.Invoke(_sessionList[_sessionTreeSelected].Id);
		}
	}

	private int? SlotAtTerminalRow(int row)
	{
		if (_stack == null)
		{
			return null;
		}

		if (row < 0 || row >= _lastHistoryHeight)
		{
			return null;
		}

		int sourceRow = row + _lastViewTop;
		return _stack.SlotAtRow(sourceRow);
	}

	// Copies the block under the given terminal row to the clipboard, replacing its contents — or appending
	// when add is true (Shift+click). Returns true when a block was found and copied. Called under _consoleLock.
	private bool CopyBlockAtRow(int row, bool add)
	{
		int? slot = SlotAtTerminalRow(row);
		if (!slot.HasValue || _model == null || slot.Value < 0 || slot.Value >= _model.Messages.Count)
		{
			return false;
		}

		string text = BlockCopyText(_model.Messages[slot.Value]);
		if (string.IsNullOrEmpty(text))
		{
			return false;
		}

		if (add)
		{
			string existing = Platform.Current.GetClipboardText();
			Platform.Current.SetClipboardText(existing.Length == 0 ? text : existing + "\n\n" + text);
			SetStatus("Added block to clipboard");
		}
		else
		{
			Platform.Current.SetClipboardText(text);
			SetStatus("Copied block to clipboard");
		}
		return true;
	}

	// Returns the plain text to copy for a block. Tool-call blocks copy as readable text — the tool
	// name, scalar arguments inline, string arguments and the paired response as plain text — never
	// the raw JSON call, which would duplicate every text argument in escaped form.
	private static string BlockCopyText(DisplayMessage msg)
	{
		string text;
		if (msg.Type == FrameType.ToolCall)
		{
			StringBuilder sb = new StringBuilder();
			AppendToolCallCopyText(sb, msg.Content);
			if (!string.IsNullOrEmpty(msg.PairedResponseContent))
			{
				if (sb.Length > 0)
				{
					sb.Append('\n');
				}

				sb.Append(msg.PairedResponseContent);
			}
			if (!string.IsNullOrEmpty(msg.PairedResponseError))
			{
				if (sb.Length > 0)
				{
					sb.Append('\n');
				}

				sb.Append(msg.PairedResponseError);
			}
			text = sb.ToString();
		}
		else
		{
			text = msg.Content;
		}
		return text;
	}

	// Renders a tool call as copy-friendly plain text. The stored content is "name({...json...})";
	// emit the name with short scalar arguments on the header line, then each multi-line/long string
	// argument's value as plain text (markdown formatting kept, JSON escaping gone). Unparseable
	// arguments fall back to the raw text so nothing is silently dropped.
	private static void AppendToolCallCopyText(StringBuilder sb, string content)
	{
		int    paren    = content.IndexOf('(');
		string name     = paren >= 0 ? content.Substring(0, paren).Trim() : content;
		string argsJson = paren >= 0 ? content.Substring(paren + 1) : string.Empty;
		if (argsJson.Length > 0 && argsJson[argsJson.Length - 1] == ')')
		{
			argsJson = argsJson.Substring(0, argsJson.Length - 1);
		}

		sb.Append(name);
		if (!string.IsNullOrWhiteSpace(argsJson))
		{
			try
			{
				using JsonDocument doc = JsonDocument.Parse(argsJson);
				// EnumerateObject throws on a valid non-object root (array, string, number) —
				// copy such arguments raw instead of crashing the copy action.
				if (doc.RootElement.ValueKind != JsonValueKind.Object)
				{
					sb.Append(' ').Append(argsJson);
					return;
				}
				List<string> inlineArgs = new List<string>();
				List<string> blockArgs  = new List<string>();
				foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
				{
					// GetString() already decodes JSON escapes — no further unescaping, or a literal
					// backslash-n in a regex/shell argument would be corrupted into a real newline.
					string val = prop.Value.ValueKind == JsonValueKind.String
						? prop.Value.GetString() ?? string.Empty
						: prop.Value.ToString();
					if (val.IndexOf('\n') >= 0 || val.Length > 120)
					{
						blockArgs.Add(val);
					}
					else
					{
						inlineArgs.Add($"{prop.Name}: {val}");
					}
				}
				if (inlineArgs.Count > 0)
				{
					sb.Append("  ").Append(string.Join("  ", inlineArgs));
				}

				foreach (string block in blockArgs)
				{
					sb.Append('\n').Append(block);
				}
			}
			catch (JsonException)
			{
				sb.Append(' ').Append(argsJson);
			}
		}
	}

	// ------------------------------------------------------------------------------------------------------
	// Input loop
	// ------------------------------------------------------------------------------------------------------

	private void InputLoop(CancellationToken token)
	{
		StringBuilder inputBuffer       = new StringBuilder();
		int           cursorPos         = 0;
		int           matchIndex        = 0;
		List<string>  matches           = new List<string>();
		bool          inCompletion      = false;
		List<string>  history           = new List<string>();
		int           historyIndex      = -1;
		string        historySavedDraft = "";

		// Large clipboard pastes are replaced in the input line with a short placeholder key;
		// the full content is held here and substituted back in when the line is committed.
		Dictionary<string, string> pasteBuffers = new Dictionary<string, string>();
		int                        pasteSeq     = 0;

		SetInput("", 0);

		while (!token.IsCancellationRequested)
		{
			{
				bool needRedraw = false;
				lock (_consoleLock)
				{
					// Update the follow timer before draining frames so the suppression check the
					// drained frames trigger sees the current idle/at-bottom state.
					UpdateFollowTimer();

					_draining = true;
					try
					{
						_frameDrain?.Invoke();
					}
					finally
					{
						_draining = false;
					}
					if (_redrawPending)
					{
						needRedraw = true;
					}

					int curW = Console.WindowWidth;
					int curH = Console.WindowHeight;
					if (curW != _lastWidth || curH != _lastHeight)
					{
						// Reflow immediately on resize instead of waiting for a mouse/key event. Redraw
						// notices the size change itself: a width change invalidates the composition and
						// block caches, a height-only change just renders a different window.
						needRedraw = true;
					}
					float remaining = _scrollTarget - _historyScrollOffset;
					if (Math.Abs(remaining) >= 0.5f)
					{
						_historyScrollOffset += remaining * ScrollAlpha;
						needRedraw            = true;
					}
					else if (_historyScrollOffset != _scrollTarget)
					{
						_historyScrollOffset = Math.Max(0f, _scrollTarget);
						needRedraw           = true;
					}
					if (_scrollbarShowUntil > 0)
					{
						if (Environment.TickCount64 >= _scrollbarShowUntil)
						{
							_scrollbarShowUntil = 0;
							needRedraw          = true;
						}
						else
						{
							// Keep redrawing while the scrollbar is visible so the fade animates smoothly.
							needRedraw = true;
						}
					}
					if (_transientStatusUntil > 0 && Environment.TickCount64 >= _transientStatusUntil)
					{
						// Transient status expired — Redraw will revert to the base (rooted path).
						needRedraw = true;
					}
					if (_calibrationPopupDrawn && !_calibrationPopup.Visible)
					{
						// A finished calibration's outcome has been up long enough; take it down.
						needRedraw = true;
					}
					if (_choiceDrawnArming && (_choices.Count == 0 || !_choices[0].Arming))
					{
						// A question's answers light up once keys start counting.
						needRedraw = true;
					}
					SnapToWaitingSession();
					UpdateConsoleChrome();
					if (_agentBusy)
					{
						// The spinner frames and elapsed-time label are clock-driven, so redraw every
						// tick while busy. Frame diffing keeps the emit down to the handful of separator
						// cells that actually changed.
						needRedraw = true;
					}
					if (needRedraw)
					{
						Redraw();
					}
				}
			}

			// A message taken back with /unqueue goes into the input line for editing, ahead of anything
			// typed since.
			string? unqueued;
			lock (_consoleLock)
			{
				unqueued      = _unqueuedText;
				_unqueuedText = null;
			}
			if (unqueued != null)
			{
				if (inputBuffer.Length > 0)
				{
					inputBuffer.Insert(0, '\n');
				}

				inputBuffer.Insert(0, unqueued);
				cursorPos         = unqueued.Length;
				inCompletion      = false;
				historyIndex      = -1;
				historySavedDraft = "";
				SetInput(inputBuffer.ToString(), cursorPos);
			}

			// Poll faster only while something is animating (busy spinner, scroll glide, scrollbar fade,
			// transient status); an idle screen just needs to notice the next keystroke.
			int pollTimeout;
			lock (_consoleLock)
			{
				bool animating = _agentBusy || _scrollbarShowUntil > 0 || _transientStatusUntil > 0 || _historyScrollOffset != _scrollTarget;
				pollTimeout    = animating ? 16 : 32;
			}

			ConsoleInputEvent? evOpt = _stashedInput ?? Platform.Current.ReadInput(pollTimeout);
			_stashedInput            = null;
			if (evOpt == null)
			{
				continue;
			}

			ConsoleInputEvent inputEv = evOpt.Value;

			// Unattended: nothing typed or clicked reaches the run, but Ctrl+C still stops it.
			if (_unattended)
			{
				if (inputEv.Type == InputEventType.Key && inputEv.Key.Key == ConsoleKey.C && inputEv.Key.Modifiers.HasFlag(ConsoleModifiers.Control))
				{
					_requestExit?.Invoke();
				}

				continue;
			}

			if (inputEv.Type == InputEventType.MouseMove)
			{
				// The terminal reports a move for every cell the pointer crosses, faster than a frame can be
				// drawn, so drawing each one let a backlog build and the highlight trail the pointer. Only the
				// newest position matters: take every move already waiting, and keep any other event for the
				// next pass so clicks and keys still arrive in order.
				while (true)
				{
					ConsoleInputEvent? next = Platform.Current.ReadInput(0);
					if (next == null)
					{
						break;
					}

					if (next.Value.Type != InputEventType.MouseMove)
					{
						_stashedInput = next;
						break;
					}
					inputEv = next.Value;
				}

				lock (_consoleLock)
				{
					_followReadyTick = 0;
					_mouseRow        = inputEv.Row;
					_mouseCol        = inputEv.Col;

					// Dragging off the pressed cell turns the press into a selection.
					bool movedOff = inputEv.Row != _pressEvent.Row || inputEv.Col != _pressEvent.Col;
					if (_pressPending && inputEv.LeftHeld && (_selecting || movedOff))
					{
						_selecting = true;
						_selEndRow = inputEv.Row;
						_selEndCol = inputEv.Col;
					}

					// Over the session-tree panel there is no history block to highlight.
					bool overPanel = MouseBlockedByWindow(inputEv.Row, inputEv.Col) || (_sessionTreeOpen && inputEv.Col >= _historyWidth);
					int? slot      = overPanel ? null : SlotAtTerminalRow(inputEv.Row);
					_hoverSlot     = slot ?? -1;
					// The cursor glow and copy affordance track the mouse cell-by-cell, so every move
					// redraws; frame diffing keeps the emit to the small region around the cursor.
					Redraw();
				}
				continue;
			}

			if (inputEv.Type == InputEventType.MouseWheel)
			{
				lock (_consoleLock)
				{
					_mouseRow = inputEv.Row;
					_mouseCol = inputEv.Col;

					// A window is on top: the history behind it does not scroll.
					if (MouseBlockedByWindow(inputEv.Row, inputEv.Col))
					{
						continue;
					}

					// Over an input taller than its rows the wheel scrolls the input. The cursor stays where it was,
					// and the next edit or cursor move brings its line back into view.
					bool overInput = inputEv.Row >= _inputStartRow && inputEv.Row < _inputStartRow + _inputRowsShown;
					if (overInput && InputLayer.ComputeInputRows(_currentInputText, _lastWidth) > _inputRowsShown)
					{
						_inputFollowsCursor = false;
						_inputTop          += inputEv.WheelDelta > 0 ? -3 : 3;
						Redraw();
						continue;
					}

					// Re-resolve the block under the cursor: it's the wheel target, and on a vertical scroll the
					// content moves under a stationary mouse so the highlight should track it.
					bool wheelOverPanel = _sessionTreeOpen && inputEv.Col >= _historyWidth;
					_hoverSlot          = wheelOverPanel ? -1 : (SlotAtTerminalRow(inputEv.Row) ?? -1);

					// Over the F10 panel the wheel scrolls its list (its header and button take a row each); the
					// selection stays where it is, and the history behind does not move.
					if (wheelOverPanel)
					{
						int rows           = Math.Max(1,    _lastHistoryHeight - 2);
						int most           = Math.Max(0, _sessionList.Count - rows);
						_sessionTreeScroll = Math.Clamp(_sessionTreeScroll + (inputEv.WheelDelta > 0 ? -3 : 3), 0, most);
						Redraw();
						continue;
					}

					// A horizontal wheel (tilt / trackpad) or Shift+wheel pans the hovered block sideways;
					// positive delta scrolls right. If the block has nothing hidden to the side, fall through
					// to vertical scrolling so the gesture is never swallowed.
					if (inputEv.Horizontal || inputEv.Shift)
					{
						int hDelta = inputEv.WheelDelta > 0 ? HScrollWheelStep : -HScrollWheelStep;
						if (ScrollHoveredBlockHorizontally(hDelta))
						{
							continue;
						}
					}

					_scrollbarShowUntil = Environment.TickCount64 + ScrollbarShowMs;
					// Any scroll gesture resets the follow timer, even one that lands back at the bottom.
					_followReadyTick = 0;
					_scrollTarget    = Math.Max(0, _scrollTarget + (inputEv.WheelDelta > 0 ? 3 : -3));
				}
				continue;
			}

			// Right-click pastes, the way it does in most terminals. Handled before the left-click
			// logic so it never toggles a block or moves the selection.
			if (inputEv.Type == InputEventType.MouseClick && inputEv.Right)
			{
				// Under a modal the chat input is hidden, so text pasted into it would be lost from view
				// and sent with the next message. A password or API key must not end up there.
				bool blocked;
				lock (_consoleLock)
				{
					blocked = MouseBlockedByWindow(inputEv.Row, inputEv.Col);
				}

				if (blocked)
				{
					continue;
				}

				string pasted = PasteFromClipboard(inputBuffer, ref cursorPos, pasteBuffers, ref pasteSeq);
				if (pasted.Length > 0)
				{
					inCompletion = false;
				}

				continue;
			}

			// Letting go of the left button: the end of a drag copies its rectangle, anything else was a click,
			// which is handled now by passing the press round again.
			if (inputEv.Type == InputEventType.MouseUp)
			{
				lock (_consoleLock)
				{
					if (_selecting)
					{
						_selEndRow = inputEv.Row;
						_selEndCol = inputEv.Col;
						CopySelection();
						Redraw();
					}
					else if (_pressPending)
					{
						_replayClick  = true;
						_stashedInput = _pressEvent;
					}
					_pressPending = false;
				}
				continue;
			}

			// A left press only marks where a drag would start; the click itself waits for the release.
			if (inputEv.Type == InputEventType.MouseClick && !_replayClick)
			{
				lock (_consoleLock)
				{
					_pressEvent   = inputEv;
					_pressPending = !MouseBlockedByWindow(inputEv.Row, inputEv.Col);
					_selecting    = false;
					_selAnchorRow = inputEv.Row;
					_selAnchorCol = inputEv.Col;
					_selEndRow    = inputEv.Row;
					_selEndCol    = inputEv.Col;
					if (_selectionShown)
					{
						_selectionShown = false;
						Redraw();
					}
				}
				continue;
			}

			if (inputEv.Type == InputEventType.MouseClick)
			{
				_replayClick = false;
				lock (_consoleLock)
				{
					_mouseRow     = inputEv.Row;
					_mouseCol     = inputEv.Col;
					int scrollCol = _historyWidth - 2;

					// A click on a window stays on that window: nothing behind it may toggle or scroll.
					if (MouseBlockedByWindow(inputEv.Row, inputEv.Col))
					{
						continue;
					}

					// A click inside the session-tree panel is the panel's, not the history's — never toggle a
					// block underneath it. Its one clickable thing is the Pause/Play button.
					if (_sessionTreeOpen && inputEv.Col >= _historyWidth)
					{
						if (inputEv.Row == _treeButtonRow)
						{
							TogglePause();
						}

						continue;
					}

					// Copy-block affordance sits three columns left of the scrollbar on the mouse's row. A click
					// there copies that block to the clipboard; Shift+click appends instead of replacing. The
					// panel-area guard above already excluded clicks over the F10 panel, so this works whether
					// the panel is open or closed.
					if ((inputEv.Col == _historyWidth - 6 || inputEv.Col == _historyWidth - 5) && CopyBlockAtRow(inputEv.Row, inputEv.Shift))
					{
						continue;
					}

					if (inputEv.Col >= scrollCol && _scrollbarMaxOffset > 0
						&& inputEv.Row >= _scrollbarTopRow
						&& inputEv.Row < _scrollbarTopRow + _scrollbarHeight)
					{
						_scrollbarShowUntil = Environment.TickCount64 + ScrollbarShowMs;
						_followReadyTick    = 0;
						float fraction      = (float)(inputEv.Row - _scrollbarTopRow) / Math.Max(1, _scrollbarHeight - 1);
						_scrollTarget       = (1f - fraction) * _scrollbarMaxOffset;
						_scrollTarget       = Math.Max(0f, Math.Min(_scrollbarMaxOffset, _scrollTarget));
					}
					else
					{
						int? slot = SlotAtTerminalRow(inputEv.Row);
						if (slot.HasValue)
						{
							// Decide where the toggled block's top should land after the height change so the
							// view stays put under the cursor. If the block's header is currently on-screen,
							// keep it on the same row; otherwise (a block taller than the viewport, whose top
							// is scrolled off above) drop its top to the clicked row so the collapsed block
							// sits directly under the mouse and can be toggled back open.
							int             desiredRow = inputEv.Row;
							BlockPlacement? op         = _stack?.PlacementOfSlot(slot.Value);
							if (op.HasValue)
							{
								int topRow = op.Value.Top - _lastViewTop;
								if (topRow >= 0 && topRow < _lastHistoryHeight)
								{
									desiredRow = topRow;
								}
							}
							_pendingToggleSlot = slot.Value;
							_pendingToggleRow  = desiredRow;

							// Redraw's pending-toggle anchoring keeps the block stable through the height change.
							_model?.ToggleCollapsed(slot.Value);
							// Keep hover indicator after the click — mouse is still over the block.
							_hoverSlot       = slot.Value;
							_followReadyTick = 0;
						}
					}
				}
				continue;
			}

			if (inputEv.Type == InputEventType.Paste)
			{
				// While the /config overlay is open it owns the paste: an API key pasted into the
				// key prompt must land there, never in the chat input hidden behind the modal.
				bool configPaste;
				lock (_consoleLock)
				{
					configPaste = _configOverlay != null && _configOverlay.IsOpen && _configOverlay.HandlePaste(inputEv.Text);
				}

				if (configPaste)
				{
					Redraw();
					continue;
				}

				// The pasted TEXT is the whole truth here and the clipboard must not be consulted:
				// dragging a file onto the terminal arrives as exactly this event, carrying the
				// dropped path, while the clipboard may still hold something else entirely from an
				// earlier copy. Preferring the clipboard attached the wrong file.
				lock (_consoleLock)
				{
					_followReadyTick = 0;
					inCompletion     = false;
					string insert    = InputLayer.BuildPasteInsert(inputEv.Text, pasteBuffers, ref pasteSeq);
					inputBuffer.Insert(cursorPos, insert);
					cursorPos += insert.Length;
					SetInput(inputBuffer.ToString(), cursorPos);
				}
				continue;
			}

			ConsoleKeyInfo key   = inputEv.Key;
			bool           ctrl  = key.Modifiers.HasFlag(ConsoleModifiers.Control);
			bool           alt   = key.Modifiers.HasFlag(ConsoleModifiers.Alt);
			bool           shift = key.Modifiers.HasFlag(ConsoleModifiers.Shift);

			// A key ends the copied rectangle's highlight.
			lock (_consoleLock)
			{
				if (_selectionShown)
				{
					_selectionShown = false;
					Redraw();
				}
			}

			// Ctrl+C asks to leave whatever is open, as it did when it was a console signal; the exit path
			// keeps a second press from stacking another question.
			if (key.Key == ConsoleKey.C && ctrl)
			{
				RequestExitUnlessBusy();
				continue;
			}

			// The /config and /role overlays are modal: while one is open it consumes every key. A question
			// waiting for the user comes first of all: whoever asked it is blocked on the answer.
			bool         configOpen;
			bool         roleOpen;
			ChoicePopup? question;
			lock (_consoleLock)
			{
				configOpen = _configOverlay != null && _configOverlay.IsOpen;
				roleOpen   = _roleOverlay != null && _roleOverlay.IsOpen;
				question   = _choices.Count > 0 ? _choices[0] : null;
			}
			if (question != null)
			{
				int chosen = question.HandleKey(key);
				if (chosen >= 0)
				{
					lock (_consoleLock)
					{
						_choices.Remove(question);
						RefreshSessionActivity();
					}
					question.Choose(chosen);
				}
				Redraw();
				continue;
			}
			if (roleOpen)
			{
				lock (_consoleLock)
				{
					_roleOverlay!.HandleKey(key);
				}

				Redraw();
				continue;
			}
			if (configOpen)
			{
				lock (_consoleLock)
				{
					_configOverlay!.HandleKey(key);
				}

				Redraw();
				continue;
			}

			// The session-tree panel is non-modal: it stays open beside the input line without blocking
			// typing. It has its own keys, F7 (up) and F8 (down), so the arrows always belong to the input
			// line and nothing typed there can move the view to another session. Delete drops a session
			// only when the input line is empty. Every other key falls through to normal handling below.
			// Navigation previews live.
			if (_sessionTreeOpen)
			{
				bool treeHandled = false;
				lock (_consoleLock)
				{
					_followReadyTick = 0;
					if (key.Key == ConsoleKey.F7)
					{
						if (_sessionTreeSelected > 0)
						{
							_sessionTreeSelected--;
							if (_sessionTreeSelected < _sessionTreeScroll)
							{
								_sessionTreeScroll = _sessionTreeSelected;
							}
							// Live preview: show the highlighted session behind the panel immediately.
							PreviewSelectedSession();
						}
						Redraw();
						treeHandled = true;
					}
					else if (key.Key == ConsoleKey.F8)
					{
						if (_sessionTreeSelected < _sessionList.Count - 1)
						{
							_sessionTreeSelected++;
							int visRows = Math.Max(1, _lastHeight - 6);
							if (_sessionTreeSelected >= _sessionTreeScroll + visRows)
							{
								_sessionTreeScroll = _sessionTreeSelected - visRows + 1;
							}

							PreviewSelectedSession();
						}
						Redraw();
						treeHandled = true;
					}
					else if (key.Key == ConsoleKey.Delete && inputBuffer.Length == 0)
					{
						// Delete only marks (or unmarks) the selected session; nothing is deleted until Enter is
						// answered. Holding Delete to clear the input line therefore cannot run on into deleting
						// the session once the line is empty.
						if (_sessionTreeSelected >= 0 && _sessionTreeSelected < _sessionList.Count)
						{
							string id = _sessionList[_sessionTreeSelected].Id;
							if (!_sessionMarked.Remove(id))
							{
								_sessionMarked.Add(id);
							}

							Redraw();
						}
						treeHandled = true;
					}
					else if (key.Key == ConsoleKey.Enter && inputBuffer.Length == 0 && _sessionMarked.Count > 0 && !shift && !alt)
					{
						AskDeleteMarked();
						treeHandled = true;
					}
				}
				if (treeHandled)
				{
					continue;
				}
			}

			if (key.Key == ConsoleKey.Enter && !shift && !alt)
			{
				// If a completion popup is active, accept the highlighted entry first.
				bool    popupActive;
				string? accept = null;
				lock (_consoleLock)
				{
					_followReadyTick = 0;
					popupActive      = _completionActive && _completionMatches.Count > 0;
					if (popupActive)
					{
						accept = _completionMatches[_completionIndex];
					}
				}
				if (popupActive && accept != null)
				{
					inputBuffer.Clear();
					inputBuffer.Append(accept);
					cursorPos    = inputBuffer.Length;
					inCompletion = false;
				}

				string text = inputBuffer.ToString().TrimEnd('\n');
				foreach ((string placeholder, string content) in pasteBuffers)
				{
					text = text.Replace(placeholder, content);
				}
				pasteBuffers.Clear();
				inputBuffer.Clear();
				cursorPos  = 0;
				matchIndex = 0;
				matches.Clear();
				inCompletion      = false;
				historyIndex      = -1;
				historySavedDraft = "";

				// /config and /role never go to the chat: they open local overlays.
				if (string.Equals(text, "/config", StringComparison.OrdinalIgnoreCase))
				{
					SetInput("", 0);
					OpenConfigOverlay();
					continue;
				}
				if (string.Equals(text, "/role", StringComparison.OrdinalIgnoreCase))
				{
					SetInput("", 0);
					OpenRoleOverlay();
					continue;
				}

				if (text.Length > 0)
				{
					if (history.Count == 0 || history[history.Count - 1] != text)
					{
						history.Add(text);
					}
					// Ghost all submitted text (including slash commands) so the user sees what was sent.
					// Keyed by the session being viewed — which is exactly the session the text is sent to.
					lock (_consoleLock)
					{
						if (!_pendingGhost.TryGetValue(_sessionActiveId, out List<string>? queued))
						{
							queued = new List<string>();
							_pendingGhost[_sessionActiveId] = queued;
						}
						queued.Add(text);
					}
					_ = SendWithAttachmentsAsync(text);
				}

				lock (_consoleLock)
				{
					_scrollTarget = 0f;
				}

				SetInput("", 0);
			}
			else if ((key.Key == ConsoleKey.Enter && (shift || alt)) || (key.Key == ConsoleKey.J && ctrl))
			{
				lock (_consoleLock)
				{
					_followReadyTick = 0;
				}

				inCompletion = false;
				inputBuffer.Insert(cursorPos, '\n');
				cursorPos++;
				SetInput(inputBuffer.ToString(), cursorPos);
			}
			else if (key.Key == ConsoleKey.Tab)
			{
				// If the completion popup is up, Tab accepts the highlighted entry; otherwise cycle inline.
				bool    popupActive;
				string? accept = null;
				lock (_consoleLock)
				{
					_followReadyTick = 0;
					popupActive      = _completionActive && _completionMatches.Count > 0;
					if (popupActive)
					{
						accept = _completionMatches[_completionIndex];
					}
				}

				if (popupActive && accept != null)
				{
					inputBuffer.Clear();
					inputBuffer.Append(accept);
					cursorPos    = inputBuffer.Length;
					inCompletion = false;
					SetInput(inputBuffer.ToString(), cursorPos);
				}
				else
				{
					List<string> completionsCopy;
					lock (_consoleLock)
					{
						completionsCopy = new List<string>(_completions);
					}

					InputLayer.UpdateMatches(inputBuffer.ToString(), matches, completionsCopy);
					if (matches.Count > 0)
					{
						matchIndex        = inCompletion ? (matchIndex + 1) % matches.Count : 0;
						inCompletion      = true;
						string completion = matches[matchIndex];
						inputBuffer.Clear();
						inputBuffer.Append(completion);
						cursorPos = completion.Length;
						SetInput(inputBuffer.ToString(), cursorPos);
					}
				}
			}
			else if ((key.Key == ConsoleKey.Backspace && ctrl) || (key.Key == ConsoleKey.W && ctrl))
			{
				lock (_consoleLock)
				{
					_followReadyTick = 0;
				}

				inCompletion = false;
				int newPos   = InputLayer.WordStartBefore(inputBuffer.ToString(), cursorPos);
				inputBuffer.Remove(newPos, cursorPos - newPos);
				cursorPos = newPos;
				SetInput(inputBuffer.ToString(), cursorPos);
			}
			else if (key.Key == ConsoleKey.Backspace)
			{
				lock (_consoleLock)
				{
					_followReadyTick = 0;
				}

				inCompletion = false;
				if (cursorPos > 0)
				{
					inputBuffer.Remove(cursorPos - 1, 1);
					cursorPos--;
					SetInput(inputBuffer.ToString(), cursorPos);
				}
			}
			else if (key.Key == ConsoleKey.Delete && ctrl)
			{
				lock (_consoleLock)
				{
					_followReadyTick = 0;
				}

				inCompletion = false;
				int newPos   = InputLayer.WordEndAfter(inputBuffer.ToString(), cursorPos);
				inputBuffer.Remove(cursorPos, newPos - cursorPos);
				SetInput(inputBuffer.ToString(), cursorPos);
			}
			else if (key.Key == ConsoleKey.Delete)
			{
				lock (_consoleLock)
				{
					_followReadyTick = 0;
				}

				inCompletion = false;
				if (cursorPos < inputBuffer.Length)
				{
					inputBuffer.Remove(cursorPos, 1);
					SetInput(inputBuffer.ToString(), cursorPos);
				}
			}
			else if ((key.Key == ConsoleKey.LeftArrow || key.Key == ConsoleKey.RightArrow) && (alt || shift))
			{
				// Alt/Shift + Left/Right pans the block under the cursor sideways instead of moving the text
				// caret. It is dedicated to block scrolling — with no hovered scrollable block it is a no-op
				// rather than caret motion, so it never disturbs the input line.
				int dir = key.Key == ConsoleKey.RightArrow ? HScrollKeyStep : -HScrollKeyStep;
				lock (_consoleLock)
				{
					_followReadyTick = 0;
					ScrollHoveredBlockHorizontally(dir);
				}
			}
			else if ((key.Key == ConsoleKey.UpArrow || key.Key == ConsoleKey.DownArrow) && alt)
			{
				// Alt + Up/Down nudges the history scroll one row, the vertical counterpart to Alt + Left/Right.
				// Kept distinct from the bare arrows so it never disturbs the input caret or history recall.
				lock (_consoleLock)
				{
					_scrollbarShowUntil = Environment.TickCount64 + ScrollbarShowMs;
					_followReadyTick    = 0;
					if (key.Key == ConsoleKey.UpArrow)
					{
						_scrollTarget += 1;
					}
					else
					{
						_scrollTarget = Math.Max(0f, _scrollTarget - 1);
					}
				}
			}
			else if (key.Key == ConsoleKey.LeftArrow && ctrl)
			{
				lock (_consoleLock)
				{
					_followReadyTick = 0;
				}

				cursorPos = InputLayer.WordStartBefore(inputBuffer.ToString(), cursorPos);
				SetInput(inputBuffer.ToString(), cursorPos);
			}
			else if (key.Key == ConsoleKey.LeftArrow)
			{
				lock (_consoleLock)
				{
					_followReadyTick = 0;
				}

				if (cursorPos > 0)
				{ cursorPos--; SetInput(inputBuffer.ToString(), cursorPos); }
			}
			else if (key.Key == ConsoleKey.RightArrow && ctrl)
			{
				lock (_consoleLock)
				{
					_followReadyTick = 0;
				}

				cursorPos = InputLayer.WordEndAfter(inputBuffer.ToString(), cursorPos);
				SetInput(inputBuffer.ToString(), cursorPos);
			}
			else if (key.Key == ConsoleKey.RightArrow)
			{
				lock (_consoleLock)
				{
					_followReadyTick = 0;
				}

				if (cursorPos < inputBuffer.Length)
				{ cursorPos++; SetInput(inputBuffer.ToString(), cursorPos); }
			}
			else if (key.Key == ConsoleKey.Home)
			{
				lock (_consoleLock)
				{
					_followReadyTick = 0;
				}

				cursorPos = 0;
				SetInput(inputBuffer.ToString(), cursorPos);
			}
			else if (key.Key == ConsoleKey.End)
			{
				lock (_consoleLock)
				{
					_followReadyTick = 0;
				}

				cursorPos = inputBuffer.Length;
				SetInput(inputBuffer.ToString(), cursorPos);
			}
			else if (key.Key == ConsoleKey.UpArrow)
			{
				bool popupActive;
				lock (_consoleLock)
				{
					_followReadyTick = 0;
					popupActive      = _completionActive && _completionMatches.Count > 0;
				}
				if (popupActive)
				{
					lock (_consoleLock)
					{
						_completionIndex--;
						if (_completionIndex < 0)
						{
							_completionIndex = _completionMatches.Count - 1;
						}

						Redraw();
					}
					continue;
				}
				if (inputBuffer.Length > 0)
				{
					int upW = Console.WindowWidth;
					if (upW < 1)
					{
						upW = 80;
					}

					(int upLine, int upCol) = InputLayer.CursorInInputLines(inputBuffer.ToString(), cursorPos, upW);
					cursorPos               = InputLayer.CharFromInputLines(inputBuffer.ToString(), upLine - 1, upCol, upW);
					SetInput(inputBuffer.ToString(), cursorPos);
				}
				else if (historyIndex == -1 && HasPendingGhost())
				{
					// A sent message the agent has not taken yet: ask for it back. The reply (OnUnqueued)
					// puts it in the input line; one already consumed just reports so.
					string target;
					lock (_consoleLock)
					{
						target = _sessionActiveId;
					}

					_ = SendToAsync(target, "/unqueue");
				}
				else if (history.Count > 0)
				{
					if (historyIndex == -1)
					{ historySavedDraft = inputBuffer.ToString(); historyIndex = history.Count - 1; }
					else if (historyIndex > 0)
					{
						historyIndex--;
					}

					string entry = history[historyIndex];
					inputBuffer.Clear();
					inputBuffer.Append(entry);
					cursorPos = inputBuffer.Length;
					SetInput(inputBuffer.ToString(), cursorPos);
				}
			}
			else if (key.Key == ConsoleKey.DownArrow)
			{
				bool popupActive;
				lock (_consoleLock)
				{
					_followReadyTick = 0;
					popupActive      = _completionActive && _completionMatches.Count > 0;
				}
				if (popupActive)
				{
					lock (_consoleLock)
					{
						_completionIndex++;
						if (_completionIndex >= _completionMatches.Count)
						{
							_completionIndex = 0;
						}

						Redraw();
					}
					continue;
				}
				if (inputBuffer.Length > 0)
				{
					int downW = Console.WindowWidth;
					if (downW < 1)
					{
						downW = 80;
					}

					(int downLine, int downCol) = InputLayer.CursorInInputLines(inputBuffer.ToString(), cursorPos, downW);
					int totalLines              = InputLayer.WrapInput(inputBuffer.ToString(), downW).Count;
					if (downLine < totalLines - 1)
					{
						cursorPos = InputLayer.CharFromInputLines(inputBuffer.ToString(), downLine + 1, downCol, downW);
						SetInput(inputBuffer.ToString(), cursorPos);
					}
				}
				else if (historyIndex >= 0)
				{
					historyIndex++;
					string entry;
					if (historyIndex >= history.Count)
					{ historyIndex = -1; entry = historySavedDraft; }
					else
					{
						entry = history[historyIndex];
					}

					inputBuffer.Clear();
					inputBuffer.Append(entry);
					cursorPos = inputBuffer.Length;
					SetInput(inputBuffer.ToString(), cursorPos);
				}
			}
			else if (key.Key == ConsoleKey.PageUp)
			{
				lock (_consoleLock)
				{
					_scrollbarShowUntil = Environment.TickCount64 + ScrollbarShowMs;
					_followReadyTick    = 0;
					int pageH           = Math.Max(1, Console.WindowHeight - 3 - InputLayer.ComputeInputRows(_currentInputText, Console.WindowWidth));
					_scrollTarget      += Math.Max(1, pageH - 1);
				}
				continue;
			}
			else if (key.Key == ConsoleKey.PageDown)
			{
				lock (_consoleLock)
				{
					_scrollbarShowUntil = Environment.TickCount64 + ScrollbarShowMs;
					_followReadyTick    = 0;
					int pageH           = Math.Max(1, Console.WindowHeight - 3 - InputLayer.ComputeInputRows(_currentInputText, Console.WindowWidth));
					_scrollTarget       = Math.Max(0f, _scrollTarget - Math.Max(1, pageH - 1));
				}
				continue;
			}
			else if (key.Key == ConsoleKey.Escape)
			{
				lock (_consoleLock)
				{
					_followReadyTick = 0;
				}

				if (inputBuffer.Length > 0)
				{
					inputBuffer.Clear();
					cursorPos    = 0;
					inCompletion = false;
					matches.Clear();
					historyIndex      = -1;
					historySavedDraft = "";
					SetInput("", 0);
				}
			}
			else if (key.Key == ConsoleKey.F9)
			{
				lock (_consoleLock)
				{
					TogglePause();
				}
			}
			else if (key.Key == ConsoleKey.F10)
			{
				lock (_consoleLock)
				{
					_followReadyTick = 0;
					if (_sessionList.Count > 0)
					{
						_sessionTreeOpen = !_sessionTreeOpen;
						_sessionMarked.Clear();
						if (_sessionTreeOpen)
						{
							// Pre-select the currently active session.
							_sessionTreeSelected = 0;
							for (int i = 0; i < _sessionList.Count; i++)
							{
								if (string.Equals(_sessionList[i].Id, _sessionActiveId, StringComparison.Ordinal))
								{
									_sessionTreeSelected = i;
									break;
								}
							}
							// Scroll the pre-selected row into view.
							_sessionTreeScroll = 0;
							int visRows        = Math.Max(1, _lastHeight - 6);
							if (_sessionTreeSelected >= visRows)
							{
								_sessionTreeScroll = _sessionTreeSelected - visRows + 1;
							}
						}
						Redraw();
					}
				}
			}
			else if (key.Key == ConsoleKey.A && ctrl)
			{
				lock (_consoleLock)
				{
					_followReadyTick = 0;
				}

				cursorPos = 0;
				SetInput(inputBuffer.ToString(), cursorPos);
			}
			else if (key.Key == ConsoleKey.E && ctrl)
			{
				lock (_consoleLock)
				{
					_followReadyTick = 0;
				}

				cursorPos = inputBuffer.Length;
				SetInput(inputBuffer.ToString(), cursorPos);
			}
			// Ctrl+V AND Alt+V both paste. Alt+V exists because Windows Terminal binds Ctrl+V to its
			// own paste, which sends the clipboard's TEXT as a bracketed paste — so an image-only
			// clipboard sends nothing at all and this handler never runs. Alt+V is unbound there and
			// reaches us, making it the reliable way to paste a screenshot.
			else if (key.Key == ConsoleKey.V && (ctrl || alt))
			{
				if (PasteFromClipboard(inputBuffer, ref cursorPos, pasteBuffers, ref pasteSeq).Length > 0)
				{
					inCompletion = false;
				}
			}
			else if (key.Key == ConsoleKey.X && ctrl)
			{
				lock (_consoleLock)
				{
					_followReadyTick = 0;
				}

				if (inputBuffer.Length > 0)
				{
					Platform.Current.SetClipboardText(inputBuffer.ToString());
					inputBuffer.Clear();
					cursorPos    = 0;
					inCompletion = false;
					SetInput("", 0);
				}
			}
			else if (key.Key == ConsoleKey.D && ctrl)
			{
				RequestExitUnlessBusy();
			}
			else if (key.Key == ConsoleKey.O && ctrl)
			{
				lock (_consoleLock)
				{
					_followReadyTick = 0;
				}

				CycleCollapseMode();
			}
			else if (!char.IsControl(key.KeyChar))
			{
				lock (_consoleLock)
				{
					_followReadyTick = 0;
				}

				inCompletion = false;
				inputBuffer.Insert(cursorPos, key.KeyChar);
				cursorPos++;
				SetInput(inputBuffer.ToString(), cursorPos);
			}
		}
	}

	// Sends a submitted line, staging any "[ path ... ]" markers first. Each dropped file is copied
	// into the attachments folder of the session's agent state — bound into the agent's container —
	// and announced with /attach, so a file dragged from anywhere on this machine is readable by an
	// agent that cannot otherwise see the host filesystem. The sends are awaited in order so every /attach
	// lands before the text it belongs to.
	private async Task SendWithAttachmentsAsync(string text)
	{
		// The target session is captured ONCE, at submit time — BEFORE the gate wait, which is the
		// method's first await and therefore still runs synchronously on the submitting keystroke.
		// The plain send delegate resolves the active session per call, and this method suspends
		// both at the gate (behind an earlier submission) and between the /attach lines and the
		// text — a session switch (manual F10, or the auto-follow) during either wait would land
		// the parts on the newly active session while the pending ghost was already recorded
		// under the one the user actually submitted to.
		string target;
		lock (_consoleLock)
		{
			target = _sessionActiveId;
		}

		// Serialized: each submission is fired and forgotten, so two in quick succession would
		// otherwise interleave on the wire — /attach(A), /attach(B), text(B), text(A) — and the
		// agent, which pairs attachments with the next text line, would hang A's image onto B's
		// message and leave A's with none. The whole announce-then-send sequence is one unit.
		await _sendGate.WaitAsync();
		try
		{
			List<string> paths = InputLayer.ExtractPathMarkers(text);
			foreach (string path in paths)
			{
				string staged = StageAttachment(path);
				if (staged.Length > 0)
				{
					await SendToAsync(target, $"/attach {staged}\x01{path}");
				}
				else
				{
					SetStatus($"Could not attach {path}");
				}
			}
			await SendToAsync(target, text);
		}
		finally
		{
			_sendGate.Release();
		}
	}

	// Builds path markers for anything non-textual on the clipboard: files copied in Explorer, or
	// raw bitmap data from a screenshot. A screenshot has no file of its own, so it is written into
	// the staging folder here and the marker points at that copy. Empty when the clipboard holds
	// neither, which sends the caller to the text path.
	// The one paste implementation behind every trigger — right-click, Ctrl+V, and Alt+V. Media on
	// the clipboard wins over text, so a screenshot and a copied file both become path markers.
	// Returns what was inserted (empty when the clipboard had nothing usable).
	private string PasteFromClipboard(StringBuilder inputBuffer, ref int cursorPos, Dictionary<string, string> pasteBuffers, ref int pasteSeq)
	{
		lock (_consoleLock)
		{
			_followReadyTick = 0;
		}

		(string insert, string report) = PasteMediaMarkers();
		if (insert.Length == 0)
		{
			string clip = Platform.Current.GetClipboardText();
			if (!string.IsNullOrEmpty(clip))
			{
				insert = InputLayer.BuildPasteInsert(clip, pasteBuffers, ref pasteSeq);
			}
			else
			{
				SetStatus(report.Length > 0 ? report : "Clipboard is empty.");
			}
		}
		else if (report.Length > 0)
		{
			SetStatus(report);
		}

		if (insert.Length > 0)
		{
			inputBuffer.Insert(cursorPos, insert);
			cursorPos += insert.Length;
			SetInput(inputBuffer.ToString(), cursorPos);
		}
		return insert;
	}

	private (string Markers, string Report) PasteMediaMarkers()
	{
		if (_agentStateDir.Length == 0)
		{
			return (string.Empty, string.Empty);
		}

		StringBuilder markers   = new StringBuilder();
		int           fileCount = 0;
		foreach (string file in Platform.Current.GetClipboardFiles())
		{
			markers.Append($"[ path {file} ] ");
			fileCount++;
		}
		if (fileCount > 0)
		{
			return (markers.ToString(), fileCount == 1 ? "Attached 1 file from the clipboard." : $"Attached {fileCount} files from the clipboard.");
		}

		string image = Platform.Current.SaveClipboardImage(MediaIntake.EnsureStagingFolder(_agentStateDir));
		if (image.Length > 0)
		{
			return ($"[ path {image} ] ", "Attached the clipboard image.");
		}

		// Nothing usable. Say so rather than doing nothing visible — a silent no-op here reads as
		// a broken feature, and the most common cause (an image-only clipboard swallowed by the
		// terminal's own Ctrl+V) is invisible from the user's side.
		return (string.Empty, "Clipboard holds no image or files.");
	}

	// Copies one dropped file into the session's staging folder under a collision-proof name, and
	// returns that name. A file already sitting in the staging folder (a pasted screenshot) is used
	// where it lies rather than duplicated. Empty on failure — an unreadable file must not block
	// the message.
	private string StageAttachment(string path)
	{
		if (_agentStateDir.Length == 0)
		{
			return string.Empty;
		}

		try
		{
			string  folder = MediaIntake.EnsureStagingFolder(_agentStateDir);
			string? parent = Path.GetDirectoryName(Path.GetFullPath(path));
			if (parent != null && string.Equals(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar), parent.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
			{
				return Path.GetFileName(path);
			}

			string staged = $"{Guid.NewGuid():N}{Path.GetExtension(path)}";
			File.Copy(path, Path.Combine(folder, staged), true);
			return staged;
		}
		catch (Exception)
		{
			return string.Empty;
		}
	}

	private async Task SendAsync(string text)
	{
		await SendToAsync(null, text);
	}

	// targetSessionId pins the destination for a multi-part submission; null routes to whatever
	// session is active when the line actually goes out (the ordinary single-line case).
	private async Task SendToAsync(string? targetSessionId, string text)
	{
		if (text.StartsWith("/", StringComparison.Ordinal))
		{
			string trimmed  = text.Substring(1).Trim();
			int    spaceIdx = trimmed.IndexOf(' ');
			string verb     = spaceIdx >= 0 ? trimmed.Substring(0, spaceIdx) : trimmed;

			if (verb.Equals("verbose", StringComparison.OrdinalIgnoreCase))
			{
				CycleCollapseMode();
				return;
			}

			if (verb.Equals("help", StringComparison.OrdinalIgnoreCase))
			{
				SetStatus(HelpText);
				return;
			}

			// Leaving goes through the same path as Ctrl+C, which asks about the worktree first.
			if (verb.Equals("quit", StringComparison.OrdinalIgnoreCase) || verb.Equals("exit", StringComparison.OrdinalIgnoreCase))
			{
				_requestExit?.Invoke();
				return;
			}

			if (!AgentVerbs.Contains(verb))
			{
				// If the /config overlay sent this, it is now waiting on a reply that will never
				// come — surface the refusal inside the modal too, never only in the status bar.
				SetStatus($"Unknown command: /{verb}  —  {HelpText}");
				OnConfigError($"Unknown command: /{verb} (refused locally, never sent)");
				return;
			}


		}

		if (_sendToAsync == null && _sendAsync == null)
		{
			SetStatus("[not connected]");
			return;
		}

		try
		{
			if (targetSessionId != null && _sendToAsync != null)
			{
				await _sendToAsync(targetSessionId, text);
			}
			else
			{
				await _sendAsync!(text);
			}
		}
		catch (Exception ex)
		{
			SetStatus($"[send error] {ex}");
		}
	}

	private void CycleCollapseMode()
	{
		CollapseMode next = _model!.Mode switch
		{
			CollapseMode.Verbose   => CollapseMode.Minimized,
			CollapseMode.Minimized => CollapseMode.Quiet,
			_                      => CollapseMode.Verbose
		};
		_currentMode = next;
		// Redraw's layout anchoring keeps the view stable through the per-block height changes.
		_model.Mode = next;
	}
}