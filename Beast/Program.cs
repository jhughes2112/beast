using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;

// Beast CLI -- launches the Agent docker container and communicates with it over stdio.
public class Program
{
	// Held for the life of the process; see Main.
	private static PosixSignalRegistration? _ignoreSuspend;

	public static async Task<int> Main(string[] args)
	{
		long started = Stopwatch.GetTimestamp();

		// Beast is an app, not a shell job: Ctrl+Z never suspends it on macOS/Linux, where a stopped beast
		// would leave its agent waiting and its terminal modes half set. Windows has no such signal.
		if (!OperatingSystem.IsWindows())
		{
			_ignoreSuspend = PosixSignalRegistration.Create(PosixSignal.SIGTSTP, context => context.Cancel = true);
		}

		List<string> switches = new List<string>();
		string?      prompt   = null;

		// First pass: normalize all args into slash-prefixed switches and collect prompt.
		for (int i = 0; i < args.Length; i++)
		{
			string arg = args[i];

			// Normalize to /name by stripping leading dashes/slashes.
			string normalized = "/" + arg.TrimStart('/', '-');

			if (normalized == "/p" || normalized == "/prompt")
			{
				List<string> parts = new List<string>();
				for (int j = i + 1; j < args.Length; j++)
				{
					parts.Add(args[j]);
				}

				if (parts.Count > 0)
				{
					prompt = string.Join(" ", parts);
				}

				break;
			}
			else if (arg.StartsWith("/") || arg.StartsWith("-"))
			{
				switches.Add(normalized);
			}
			else if (switches.Count > 0)
			{
				// Bare word following a switch: append as its value.
				switches[switches.Count - 1] = $"{switches[switches.Count - 1]} {arg}";
			}
		}

		// Second pass: check for switches that need special Beast-side handling.
		bool showHelp      = switches.Contains("/help") || switches.Contains("/h");
		bool runBeastTests = switches.Contains("/test");

		// A prompt makes the run unattended (beast -p): no screen, no questions, and stdout holds only the answer,
		// so a harness can read it. --verbose reports the whole run on stderr, and only then: on the TUI's
		// screen it would scribble over the display.
		bool unattended = prompt != null;
		bool verbose    = unattended && switches.Contains("/verbose");

		// --stats ends an unattended run with one line of totals on stderr, whatever the exit code (see Finish).
		_stats   = unattended && switches.Contains("/stats");
		_started = started;

		// --worktree <name> selects (or creates) the worktree without showing the menu. Beast-only.
		string? worktreeArg = null;
		foreach (string sw in switches)
		{
			if (sw == "/worktree" || sw.StartsWith("/worktree ", StringComparison.Ordinal))
			{
				int sp      = sw.IndexOf(' ');
				worktreeArg = sp >= 0 ? sw.Substring(sp + 1).Trim() : null;
			}
		}

		// --model <id> forces every run in this agent onto that model, with no fallback (the agent's /force-model),
		// rather than switching the first conversation's model as a typed /model would.
		string forcedModel = string.Empty;
		foreach (string sw in switches)
		{
			if (sw.StartsWith("/model ", StringComparison.Ordinal))
			{
				forcedModel = sw.Substring("/model ".Length).Trim();
			}
		}

		// --seed <n> makes every conversation sample under that seed, where its protocol takes one (the agent's /force-seed).
		long? forcedSeed = null;
		foreach (string sw in switches)
		{
			if (sw == "/seed" || sw.StartsWith("/seed ", StringComparison.Ordinal))
			{
				string value = sw.Length > "/seed".Length ? sw.Substring("/seed ".Length).Trim() : string.Empty;
				if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
				{
					Console.Error.WriteLine($"--seed needs a whole number, not '{value}'.");
					return Finish(1);
				}
				forcedSeed = parsed;
			}
		}

		// /role is the TUI's model order editor; it means nothing on the command line.
		foreach (string sw in switches)
		{
			if (sw == "/role" || sw.StartsWith("/role ", StringComparison.Ordinal))
			{
				Console.Error.WriteLine("--role is not a command-line option. Use --model <id> to run on one model.");
				return Finish(1);
			}
		}

		// Agent receives all switches except Beast-only ones.
		List<string> agentSwitches = new List<string>();
		foreach (string sw in switches)
		{
			bool beastOnly = sw == "/help" || sw == "/h" || sw == "/verbose" || sw == "/stats" || sw == "/debug"
				|| sw == "/worktree" || sw.StartsWith("/worktree ", StringComparison.Ordinal)
				|| sw == "/model" || sw.StartsWith("/model ", StringComparison.Ordinal)
				|| sw == "/seed" || sw.StartsWith("/seed ", StringComparison.Ordinal);
			if (!beastOnly)
			{
				agentSwitches.Add(sw);
			}
		}

		if (showHelp)
		{
			PrintHelp();
			return 0;
		}

		if (runBeastTests)
		{
			Console.WriteLine("=== Running Beast Tests ===");
			TestContext ctx = new TestContext(new TransportClientConsole());
			TransportTests.Test(ctx);
			CharWidthTests.Test(ctx);
			CharWidthTests.TestPathMarkers(ctx);
			HostCommandRunnerTests.Test(ctx);
			SessionTests.Test(ctx);
			MarkdownBlockTests.Test(ctx);
			ConfigOverlayTests.Test(ctx);
			TitleBarTests.Test(ctx);
			VtKeysTests.Test(ctx);
			ContainerCliTests.Test(ctx);
			DisplayPrintTests.Test(ctx);
			Console.WriteLine($"=== Beast Tests: {ctx.Passed} passed, {ctx.Failed} failed ===");
			return ctx.Failed > 0 ? 1 : 0;
		}

		// The switches, then the prompt, go to the conversation the session shows first: the one last on screen.
		// An unattended run ends by itself once nothing is left running.
		List<string> messages = new List<string>(agentSwitches);
		if (prompt != null)
		{
			messages.Add(prompt);
		}

		ClientLog log = new ClientLog(verbose);
		IDisplay  display;
		if (unattended)
		{
			display = new DisplayPrint(log);
		}
		else
		{
			display = new DisplayScreen(CollapseMode.Minimized);
		}

		// /debug — connect to an already-running agent on port 13131 (start Agent separately in VS).
		bool useDebug = switches.Contains("/debug");

		ILauncher      agentContext;
		string         agentName;
		SessionRecord? session = null;
		if (useDebug)
		{
			agentContext = new LaunchDebug();
			agentName    = "beast_debug";
		}
		else
		{
			string cwd = Directory.GetCurrentDirectory();

			try
			{
				// Preflight: construct SettingsService and RoleService here on the host, before the session
				// menu takes over the screen. The services handle config errors forgivingly (log warning
				// and use defaults), and create defaults if files don't exist. Any warnings about
				// malformed config files appear on the host terminal before the Docker container starts.
				_ = new SettingsService();
				_ = new RoleService(cwd);
			}
			catch (ConfigException)
			{
				return Finish(1);
			}

			// A -p run makes a new session, so it needs only the container names its own must avoid (one CLI call).
			List<LaunchDocker.AgentContainer> agents = unattended ? new List<LaunchDocker.AgentContainer>() : LaunchDocker.ListAgents(AgentImage);
			(SessionRecord? chosen, string error)    = ResolveSession(cwd, worktreeArg, unattended, agents);
			if (error.Length > 0)
			{
				// The session menu leaves its screen up for the launch to take over; the error prints on the normal screen.
				display.RestoreTerminal();
				Console.Error.WriteLine(error);
				return Finish(1);
			}
			if (chosen == null)
			{
				return Finish(0); // user left the session menu
			}

			// The menu may have stopped or deleted containers; pair the session with its container as it is now.
			// A -p session was just made, so it has none.
			LaunchDocker.AgentContainer? existing = null;
			if (!unattended)
			{
				agents   = LaunchDocker.ListAgents(AgentImage);
				existing = ContainerOf(chosen, agents);
			}

			if (existing != null && existing.Running)
			{
				display.RestoreTerminal();
				Console.Error.WriteLine($"Session '{chosen.Describe()}' of {chosen.Folder} is busy: its agent (container {existing.Name}) is running for another Beast window. Close that window, or stop the agent from the session menu.");
				return Finish(1);
			}
			SessionStore.Touch(chosen);
			session      = chosen;
			agentName    = existing != null ? existing.Name : chosen.ContainerName;
			agentContext = new LaunchDocker(AgentImage, log, chosen, existing, unattended);
		}

		int exitCode;
		await using (BeastApp app = new BeastApp(agentContext, messages, display, log, agentName, session, forcedModel, unattended, forcedSeed))
		{
			try
			{
				exitCode = await app.Run();
			}
			catch
			{
				// A run that throws still reports the work done before it failed; the exception then ends Beast as before.
				_toolCalls    = app.RunToolCalls;
				_outputTokens = app.RunOutputTokens;
				Finish(1);
				throw;
			}
			_toolCalls    = app.RunToolCalls;
			_outputTokens = app.RunOutputTokens;
		}

		// An unattended run's session was made for it alone: once the app has shut its agent down and removed the
		// container, its folder (record, conversations, logs) goes too, so nothing of the run is kept.
		if (unattended && session != null)
		{
			string error = SessionStore.DeleteDir(session);
			if (error.Length > 0)
			{
				log.Error($"Could not remove the -p session's folder {session.Dir}: {error}");
			}
		}

		return Finish(exitCode);
	}

	// The --stats state: whether the line is wanted, when the run began, and the agent's last reported totals.
	private static bool _stats;
	private static long _started;
	private static long _toolCalls;
	private static long _outputTokens;

	// Every return after the switches are read goes through here. With --stats the run ends with its stats line on
	// stderr, whatever the exit code: a run that fails part way (a provider 529 or 400) still reports the tokens it
	// decoded, and a run that fails before the agent starts reports zeros.
	private static int Finish(int exitCode)
	{
		if (_stats)
		{
			Console.Error.WriteLine(BeastApp.StatsLine(_toolCalls, _outputTokens, Stopwatch.GetElapsedTime(_started)));
		}
		return exitCode;
	}

	private const string AgentImage = "beastagent";

	// Menu values for the rows that are not an existing session. The colons can never survive
	// SanitizeWorktreeName, so they cannot collide with a typed session name.
	private const string BareChoice    = "::bare::";
	private const string SessionPrefix = "::session::";

	// Resolves which session this launch runs. Sessions live in SessionStore.Root and can be resumed from
	// anywhere; new ones are made for the folder Beast runs in: a named bare session (the agent works on the
	// folder in place), or, inside a git repository, a worktree session (the agent works on its own checkout
	// of the repository's root, on a branch of the worktree's name). Returns the session, null when the user
	// left the menu, or an error to print.
	//   - --worktree none: this folder's most recently used bare session, made if it has none.
	//   - --worktree <name>: that worktree session of this folder's repository, made if it does not exist.
	//   - An unattended run (-p): a new bare session of its own, which Main deletes when the run ends, so every
	//     run starts fresh and leaves no history. It cannot be combined with --worktree.
	//   - Otherwise the session menu, always.
	private static (SessionRecord? Session, string Error) ResolveSession(string cwd, string? nameArg, bool unattended, List<LaunchDocker.AgentContainer> agents)
	{
		List<SessionRecord> sessions = SessionStore.List();
		string              repo     = HostGit.RepoRoot(cwd);
		SessionRecord?      session  = null;
		string              error    = string.Empty;

		if (unattended && !string.IsNullOrWhiteSpace(nameArg))
		{
			error = "-p runs a fresh session that is deleted when it ends, so it cannot be combined with --worktree.";
		}
		else if (unattended)
		{
			(session, error) = BareSession(cwd, null, "-p", LaunchDocker.ContainerNames());
		}
		else if (string.Equals(nameArg, "none", StringComparison.OrdinalIgnoreCase))
		{
			(session, error) = BareSession(cwd, SessionStore.FindBare(sessions, cwd), string.Empty, ContainerNames(agents));
		}
		else if (!string.IsNullOrWhiteSpace(nameArg))
		{
			if (repo.Length == 0)
			{
				error = $"--worktree needs a git repository, and {cwd} is not in one.";
			}
			else
			{
				(session, error) = WorktreeSession(repo, nameArg, sessions, agents);
			}
		}
		else
		{
			SelectMenu.Result result = ShowSessionMenu(cwd, repo, AgentImage);
			if (!result.Cancelled)
			{
				sessions = SessionStore.List();
				if (result.IsNew && result.CreateRow == BareChoice)
				{
					string name      = SessionStore.SanitizeWorktreeName(result.Value);
					(session, error) = BareSession(cwd, SessionStore.FindBareNamed(sessions, cwd, name), name, ContainerNames(agents));
				}
				else if (result.IsNew)
				{
					(session, error) = WorktreeSession(repo, result.Value, sessions, agents);
				}
				else
				{
					string id = result.Value.Substring(SessionPrefix.Length);
					foreach (SessionRecord s in sessions)
					{
						if (s.Id == id)
						{
							session = s;
						}
					}
					if (session == null)
					{
						error = "That session is gone.";
					}
				}
			}
		}
		return (session, error);
	}

	// The bare session found, or a new one of that name when none was (refused for a folder that must not be handed over).
	private static (SessionRecord? Session, string Error) BareSession(string folder, SessionRecord? found, string name, HashSet<string> takenContainerNames)
	{
		SessionRecord? session = found;
		string         error   = string.Empty;
		if (session == null)
		{
			error = UnsafeWorkspaceReason(folder);
			if (error.Length == 0)
			{
				session = SessionStore.Create(folder, string.Empty, takenContainerNames, name);
			}
		}
		return (session, error);
	}

	// The repository's worktree session of that name, made when it does not exist yet.
	private static (SessionRecord? Session, string Error) WorktreeSession(string repo, string name, List<SessionRecord> sessions, List<LaunchDocker.AgentContainer> agents)
	{
		string         safe    = SessionStore.SanitizeWorktreeName(name);
		SessionRecord? session = SessionStore.FindWorktree(sessions, repo, safe);
		string         error   = string.Empty;
		if (session == null)
		{
			error = UnsafeWorkspaceReason(repo);
			if (error.Length == 0)
			{
				session = SessionStore.Create(repo, safe, ContainerNames(agents));
			}
		}
		return (session, error);
	}

	private static HashSet<string> ContainerNames(List<LaunchDocker.AgentContainer> agents)
	{
		HashSet<string> names = new HashSet<string>(StringComparer.Ordinal);
		foreach (LaunchDocker.AgentContainer agent in agents)
		{
			names.Add(agent.Name);
		}

		return names;
	}

	// The session's agent container, found by its session label, or null.
	private static LaunchDocker.AgentContainer? ContainerOf(SessionRecord session, List<LaunchDocker.AgentContainer> agents)
	{
		LaunchDocker.AgentContainer? found = null;
		foreach (LaunchDocker.AgentContainer agent in agents)
		{
			if (found == null && agent.SessionId == session.Id)
			{
				found = agent;
			}
		}
		return found;
	}

	// A session's state for the menu: busy (its agent is running, so a Beast window should be using it) or
	// stopped (nobody is working on it; starting it starts its agent again, or makes a fresh one).
	private static string SessionNote(SessionRecord session, List<LaunchDocker.AgentContainer> agents)
	{
		LaunchDocker.AgentContainer? agent = ContainerOf(session, agents);
		return agent == null ? "stopped, no agent" : agent.Running ? "busy" : "stopped";
	}

	// The session menu. This folder's sessions come first (the repository's worktree sessions and the folder's
	// bare sessions) with rows to make new ones, then every other session, which can be resumed from here
	// too, then any agent container that belongs to no session. Enter starts a stopped session; S stops a
	// busy one's agent (the Beast window using it loses its connection); Del deletes, asking first, and for
	// a worktree says what unfinished work it holds.
	private static SelectMenu.Result ShowSessionMenu(string cwd, string repo, string image)
	{
		List<SessionRecord>               sessions = SessionStore.List();
		List<LaunchDocker.AgentContainer> agents   = LaunchDocker.ListAgents(image);
		List<SelectMenu.Item>             items    = new List<SelectMenu.Item>();
		int initial = -1;

		items.Add(new SelectMenu.Item(repo.Length > 0 ? $"Here: {cwd}  (repository {repo})" : $"Here: {cwd}", string.Empty, string.Empty, true) { IsHeader = true });
		List<SessionRecord> elsewhere = new List<SessionRecord>();
		foreach (SessionRecord session in sessions)
		{
			bool here = session.IsBare ? SessionStore.SameFolder(session.Folder, cwd) : repo.Length > 0 && SessionStore.SameFolder(session.Folder, repo);
			if (here)
			{
				if (initial < 0)
				{
					initial = items.Count;
				}

				string label = !session.IsBare ? $"Worktree session: {session.Worktree}" : session.Name.Length > 0 ? $"Bare session: {session.Name}" : "Bare session (this folder, no worktree)";
				items.Add(SessionItem(session, label, agents));
			}
			else
			{
				elsewhere.Add(session);
			}
		}

		string repoRefusal = repo.Length > 0 ? UnsafeWhat(repo) : string.Empty;
		string cwdRefusal  = UnsafeWhat(cwd);
		if (repo.Length > 0 && repoRefusal.Length == 0)
		{
			if (initial < 0)
			{
				initial = items.Count;
			}

			items.Add(new SelectMenu.Item("New worktree session", string.Empty, string.Empty, false) { IsCreate = true, Suggestion = "work" });
		}
		if (cwdRefusal.Length == 0)
		{
			if (initial < 0)
			{
				initial = items.Count;
			}

			items.Add(new SelectMenu.Item("New bare session in this folder", BareChoice, string.Empty, false) { IsCreate = true, Suggestion = SessionStore.FreeBareName(sessions, cwd) });
		}
		if (repoRefusal.Length > 0 || cwdRefusal.Length > 0)
		{
			items.Add(new SelectMenu.Item("  No new session here: " + (repoRefusal.Length > 0 ? $"the repository is {repoRefusal}" : $"this folder is {cwdRefusal}"), string.Empty, string.Empty, true) { IsHeader = true });
		}

		if (elsewhere.Count > 0)
		{
			items.Add(new SelectMenu.Item(string.Empty, string.Empty, string.Empty, true) { IsHeader = true });
			items.Add(new SelectMenu.Item("Elsewhere", string.Empty, string.Empty, true) { IsHeader = true });
			foreach (SessionRecord session in elsewhere)
			{
				items.Add(SessionItem(session, $"{session.Folder}  ·  {session.Describe()}", agents));
			}
		}

		List<LaunchDocker.AgentContainer> strays = new List<LaunchDocker.AgentContainer>();
		foreach (LaunchDocker.AgentContainer agent in agents)
		{
			bool owned = false;
			foreach (SessionRecord session in sessions)
			{
				if (agent.SessionId == session.Id)
				{
					owned = true;
				}
			}
			if (!owned)
			{
				strays.Add(agent);
			}
		}
		if (strays.Count > 0)
		{
			items.Add(new SelectMenu.Item(string.Empty, string.Empty, string.Empty, true) { IsHeader = true });
			items.Add(new SelectMenu.Item("Agent containers that belong to no session", string.Empty, string.Empty, true) { IsHeader = true });
			foreach (LaunchDocker.AgentContainer agent in strays)
			{
				items.Add(new SelectMenu.Item($"container {agent.Name}", string.Empty, agent.Running ? "running" : "stopped", true) { Tag = agent });
			}
		}

		return SelectMenu.Choose("Beast — sessions", "↑/↓ select · Enter start · S stop a busy agent · Del delete · Esc quit",
			items, Math.Max(0, initial), LaunchNotes.Pick(), (item, key) => OnMenuKey(item, key, image));
	}

	private static SelectMenu.Item SessionItem(SessionRecord session, string label, List<LaunchDocker.AgentContainer> agents)
	{
		return new SelectMenu.Item(label, SessionPrefix + session.Id, SessionNote(session, agents), false) { Tag = session };
	}

	// Enter, S and Del on a session menu row. The container list is read fresh for each, since another Beast
	// window may have started or stopped an agent while the menu was up.
	private static SelectMenu.KeyResult? OnMenuKey(SelectMenu.Item item, ConsoleKeyInfo key, string image)
	{
		SelectMenu.KeyResult? result = null;
		// Letters are matched by character: with VT input on, Windows Terminal sends them as char records with no
		// virtual-key code, so key.Key is never ConsoleKey.S there (Del still arrives as a decoded sequence).
		bool stop   = key.Key == ConsoleKey.S || key.KeyChar == 's' || key.KeyChar == 'S';
		bool delete = key.Key == ConsoleKey.Delete;
		if (key.Key == ConsoleKey.Enter || stop || delete)
		{
			List<LaunchDocker.AgentContainer> agents = LaunchDocker.ListAgents(image);
			if (item.Tag is SessionRecord session)
			{
				LaunchDocker.AgentContainer? agent = ContainerOf(session, agents);
				item.Note = SessionNote(session, agents);
				if (key.Key == ConsoleKey.Enter && agent != null && agent.Running)
				{
					result = new SelectMenu.KeyResult($"'{session.Describe()}' is busy: a Beast window is using it. Press S to stop its agent.", true, false);
				}
				else if (stop)
				{
					result = StopFromMenu(agent, session.Describe(), item);
				}
				else if (delete)
				{
					result = DeleteSessionFromMenu(session, agent);
				}
			}
			else if (item.Tag is LaunchDocker.AgentContainer stray)
			{
				LaunchDocker.AgentContainer? now = null;
				foreach (LaunchDocker.AgentContainer agent in agents)
				{
					if (agent.Id == stray.Id)
					{
						now = agent;
					}
				}
				if (now == null)
				{
					result = new SelectMenu.KeyResult("That container is already gone.", false, true);
				}
				else if (stop)
				{
					result = StopFromMenu(now, $"container {now.Name}", item);
				}
				else if (delete && now.Running)
				{
					result = new SelectMenu.KeyResult("It is running; press S to stop it first.", true, false);
				}
				else if (delete)
				{
					result = Outcome(LaunchDocker.RemoveStopped(now), $"Deleted container {now.Name}.", true);
				}
				else
				{
					result = new SelectMenu.KeyResult("This container belongs to no session; Del deletes it.", true, false);
				}
			}
		}
		return result;
	}

	private static SelectMenu.KeyResult Outcome(string error, string done, bool remove)
	{
		return error.Length > 0 ? new SelectMenu.KeyResult(error, true, false) : new SelectMenu.KeyResult(done, false, remove);
	}

	// Stops a busy session's agent, after asking: the Beast window using it loses its connection.
	private static SelectMenu.KeyResult StopFromMenu(LaunchDocker.AgentContainer? agent, string what, SelectMenu.Item item)
	{
		SelectMenu.KeyResult result = new SelectMenu.KeyResult($"'{what}' is not running.", true, false);
		if (agent != null && agent.Running)
		{
			List<string> lines = new List<string>
			{
				$"Stop the agent of '{what}'?",
				string.Empty,
				"The Beast window using it loses its connection. Nothing is lost: the session can be started again."
			};
			result = new SelectMenu.KeyResult(string.Empty, false, false);
			if (SelectMenu.Ask("Stop agent", lines, new List<string> { "&Stop", "&Cancel" }, 1, 1) == 0)
			{
				SelectMenu.ShowStatus($"Stopping the agent of '{what}'…");
				string error = LaunchDocker.StopAgent(agent);
				result       = Outcome(error, $"Stopped the agent of '{what}'.", false);
				if (error.Length == 0)
				{
					item.Note = "stopped";
				}
			}
		}
		return result;
	}

	// Deletes a stopped session, asking how much: only its agent's container (the session stays, and its next
	// start makes a fresh agent), or everything, the worktree and its conversations included. For a worktree
	// the question says what unfinished work it holds, so nothing is thrown away blind.
	private static SelectMenu.KeyResult DeleteSessionFromMenu(SessionRecord session, LaunchDocker.AgentContainer? agent)
	{
		SelectMenu.KeyResult result = new SelectMenu.KeyResult(string.Empty, false, false);
		if (agent != null && agent.Running)
		{
			result = new SelectMenu.KeyResult($"'{session.Describe()}' is busy; press S to stop its agent first.", true, false);
		}
		else
		{
			List<string> lines = new List<string> { $"{session.Describe()} of {session.Folder}", string.Empty };
			if (session.IsBare)
			{
				lines.Add("The files in the folder are yours and are never touched.");
			}
			else
			{
				SelectMenu.ShowStatus("Reading the worktree's state…");
				lines.AddRange(HostGit.Status(session).Describe(session.Worktree));
			}
			lines.Add(string.Empty);
			if (agent != null)
			{
				lines.Add("Agent only: delete the agent's container (what was installed in it). The session stays, and starting it makes a fresh agent.");
			}

			lines.Add(session.IsBare
				? "Everything: also forget the session, its conversations and logs."
				: "Everything: also delete the worktree (uncommitted changes are lost), its conversations and logs, and its branch if merged. An unmerged branch is kept, so its commits are not lost.");

			List<string> labels    = agent != null ? new List<string> { "Delete &agent only", "Delete &everything", "&Cancel" } : new List<string> { "Delete &everything", "&Cancel" };
			int          cancel    = labels.Count - 1;
			int          choice    = SelectMenu.Ask("Delete session", lines, labels, cancel, cancel);
			bool         agentOnly = agent != null && choice == 0;
			bool         all       = choice == cancel - 1;
			if (agentOnly)
			{
				result = Outcome(LaunchDocker.RemoveStopped(agent!), $"Deleted the agent of '{session.Describe()}'; starting it makes a fresh one.", false);
			}
			else if (all)
			{
				string error = agent != null ? LaunchDocker.RemoveStopped(agent) : string.Empty;
				string note  = string.Empty;
				if (error.Length == 0 && !session.IsBare)
				{
					(note, error) = HostGit.RemoveWorktree(session);
				}

				if (error.Length == 0)
				{
					error = SessionStore.DeleteDir(session);
				}

				result = Outcome(error, $"Deleted '{session.Describe()}' of {session.Folder}{(note.Length > 0 ? "; " + note : string.Empty)}.", true);
			}
		}
		return result;
	}

	private static void PrintHelp()
	{
		Console.WriteLine("beast - CLI host for the Agent docker container");
		Console.WriteLine();
		Console.WriteLine("Usage:");
		Console.WriteLine("  beast [/command1 /command2 ...] [-p <prompt text>]");
		Console.WriteLine();
		Console.WriteLine("Options:");
		Console.WriteLine("  <switch>          Any command switch, sent to the conversation that was last on screen");
		Console.WriteLine("  -p <text>         Run unattended: everything after -p is the prompt, sent to a fresh session in this folder that is");
		Console.WriteLine("                    deleted when the run ends, so no history is kept. No screen is drawn, unsure host commands are");
		Console.WriteLine("                    refused, and Beast exits once nothing is left running. Stdout gets only the last answer; errors go");
		Console.WriteLine("                    to stderr. Ctrl+C stops it. Not with --worktree. Exit codes: 0 answered, 1 Beast failed, 2 the model failed,");
		Console.WriteLine("                    3 the model ended without an answer.");
		Console.WriteLine("  --model <id>      Run every conversation, subagents included, on that model alone, whatever the roles say;");
		Console.WriteLine("                    no fallback to another model, and /model cannot change it");
		Console.WriteLine("  --worktree <name> Start (or make) that worktree session of this repository, without the menu; none for this folder's latest bare session");
		Console.WriteLine("  --test            Run Beast transport tests locally");
		Console.WriteLine("  --debug           Connect to an agent already running on port 13131 (for VS debugging).");
		Console.WriteLine("  --verbose         With -p: report every conversation's messages on stderr as they arrive");
		Console.WriteLine("  --stats           With -p: whatever the exit code, end stderr with one line of totals over every conversation, subagents");
		Console.WriteLine("                    included: [stats] {\"tool_calls\": 12, \"output_tokens\": 3456, \"seconds\": 78.9}");
		Console.WriteLine("  --seed <n>        Every conversation, subagents included, samples under seed n where the model's protocol takes one");
		Console.WriteLine("  --help            Show this help");
	}

	// The folder Beast runs in is mounted into the agent's container as its workspace, read-write, and the
	// sandbox takes ownership of every file in it. That is never acceptable for the home folder (SSH keys,
	// browser profiles, cloud credentials, and ~/.beast itself), a folder above it, or a drive root.
	// Nor for Beast's own folder (~/.beast: the keys, and every session's worktree and conversations), or the
	// sessions folder when sessionsDir moves it elsewhere, or a folder that contains it.
	// Returns why this folder is refused, or empty when it is fine.
	private static string UnsafeWorkspaceReason(string cwd)
	{
		string what   = UnsafeWhat(cwd);
		string reason = string.Empty;
		if (what.Length > 0)
		{
			reason = $"Beast will not make a session for {SessionStore.NormalizeFolder(cwd)}: it is {what}. That folder would be handed to the agent as its workspace to read and change, so it has to be a project folder that is fully yours. Run Beast from a project folder instead.";
		}

		return reason;
	}

	// What makes the folder unfit to be a workspace ("your home folder"), or empty when it is fine.
	private static string UnsafeWhat(string cwd)
	{
		StringComparison cmp      = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		string           folder   = SessionStore.NormalizeFolder(cwd);
		string           home     = SessionStore.NormalizeFolder(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
		string           beast    = Path.Combine(home, ".beast");
		string           sessions = SessionStore.NormalizeFolder(SessionStore.Root);
		string           root     = Path.TrimEndingDirectorySeparator(Path.GetPathRoot(folder) ?? string.Empty);

		string what = string.Empty;
		if (string.Equals(folder, home, cmp))
		{
			what = "your home folder";
		}
		else if (home.StartsWith(folder + Path.DirectorySeparatorChar, cmp))
		{
			what = "a folder that contains your home folder";
		}
		else if (string.Equals(folder, beast, cmp) || folder.StartsWith(beast + Path.DirectorySeparatorChar, cmp))
		{
			what = "inside Beast's own folder (~/.beast)";
		}
		else if (string.Equals(folder, sessions, cmp) || folder.StartsWith(sessions + Path.DirectorySeparatorChar, cmp))
		{
			what = "inside Beast's sessions folder (sessionsDir)";
		}
		else if (sessions.StartsWith(folder + Path.DirectorySeparatorChar, cmp))
		{
			what = "a folder that contains Beast's sessions folder (sessionsDir)";
		}
		else if (string.Equals(folder, root, cmp) || folder.Length == 0)
		{
			what = "the root of a drive";
		}
		else if (InSystemFolder(folder, cmp))
		{
			what = "part of the operating system or its installed programs";
		}
		else if (!CanWrite(folder))
		{
			what = "a folder you cannot write to";
		}

		return what;
	}

	// Inside a folder that belongs to the operating system or installed programs. Checked by location as
	// well as by writing, because an elevated Beast could write to them.
	private static bool InSystemFolder(string folder, StringComparison cmp)
	{
		List<string> system = new List<string>();
		if (OperatingSystem.IsWindows())
		{
			system.Add(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
			system.Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
			system.Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
			system.Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
			system.Add(Environment.GetEnvironmentVariable("ProgramW6432") ?? string.Empty);
		}
		else
		{
			system.AddRange(new string[] { "/bin", "/boot", "/dev", "/etc", "/lib", "/lib32", "/lib64", "/proc", "/sbin", "/sys", "/usr", "/System", "/Library", "/Applications" });
		}

		bool inside = false;
		foreach (string path in system)
		{
			if (path.Length > 0)
			{
				string sys = Path.TrimEndingDirectorySeparator(path);
				if (string.Equals(folder, sys, cmp) || folder.StartsWith(sys + Path.DirectorySeparatorChar, cmp))
				{
					inside = true;
				}
			}
		}
		return inside;
	}

	// Whether this user can create files here: a probe file that deletes itself when closed.
	private static bool CanWrite(string folder)
	{
		bool writable = false;
		try
		{
			string probe = Path.Combine(folder, $".beast-write-check-{Guid.NewGuid():N}");
			using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
			{
				writable = true;
			}
		}
		catch (UnauthorizedAccessException)
		{
		}
		catch (IOException)
		{
		}
		return writable;
	}
}