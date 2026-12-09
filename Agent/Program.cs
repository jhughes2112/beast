using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;


public class Program
{
	public static async Task<int> Main(string[] args)
	{
		using CancellationTokenSource cts = new CancellationTokenSource();
		Console.CancelKeyPress           += (sender, e) =>
		{
			e.Cancel = true;
			cts.Cancel();
		};

		// docker stop sends SIGTERM, then SIGKILL after its timeout. The agent stops as /quit does, so sessions are saved and the
		// container exits before the kill.
		using PosixSignalRegistration sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
		{
			context.Cancel = true;
			Watchdog.LogRunning("SIGTERM, stopping");
			cts.Cancel();
		});

		// --test: run unit tests using the console transport and exit without starting the WebSocket server.
		if (args.Length > 0 && args[0] == "--test")
		{
			ITransportServer consoleTransport = new TransportConsoleDebug();
			TestContext      ctx              = new TestContext(consoleTransport);
			Sandbox.Initialize(Environment.CurrentDirectory);
			FixJson.ResetCounters();
			LlmServiceTests.Test(ctx);
			ContextBudgetTests.Test(ctx);
			SummarizerTests.Test(ctx);
			MechanicalCompactionTests.Test(ctx);
			ModelSettingsTests.Test(ctx);
			ModelCatalogTests.Test(ctx);
			MemoryFilesTests.Test(ctx);
			await ClientToolsTests.TestAsync(ctx);
			ProtocolSwitchTests.Test(ctx);
			MediaToolResultTests.Test(ctx);
			await ProtocolConformanceTests.TestAsync(ctx);
			await UsageLimitResumeTests.TestAsync(ctx);
			await PauseAndTrialTests.TestAsync(ctx);
			await MediaResizeTests.TestAsync(ctx);
			await SandboxTests.TestAsync(ctx);
			await ToolSandboxTests.TestAsync(ctx);
			await EndpointCallTests.TestAsync(ctx);
			WebToolsTests.Test(ctx);
			CostRollupTests.Test(ctx);
			FixJsonTests.Test(ctx);
			await FileToolsTests.TestAsync(ctx);
			ShellToolsTests.Test(ctx);
			await FakeLlmTests.TestAsync(ctx);
			await DecisionRoleTests.TestAsync(ctx);
			await HostCommandTests.TestAsync(ctx);
			Console.WriteLine($"=== Tests complete: {ctx.Passed} passed, {ctx.Failed} failed ===");
			return ctx.Failed > 0 ? 1 : 0;
		}

		// --test-claude-code: live checks of the subscription protocol against the real CLI. Kept out of
		// --test because it spends subscription requests.
		if (args.Length > 0 && args[0] == "--test-claude-code")
		{
			TestContext ctx = new TestContext(new TransportConsoleDebug());
			Sandbox.Initialize(Environment.CurrentDirectory);
			await ClaudeCodeLiveTests.TestAsync(ctx);
			Console.WriteLine($"=== Tests complete: {ctx.Passed} passed, {ctx.Failed} failed ===");
			return ctx.Failed > 0 ? 1 : 0;
		}

		// --test-antigravity: the same live checks for the Google subscription's protocol and CLI.
		if (args.Length > 0 && args[0] == "--test-antigravity")
		{
			TestContext ctx = new TestContext(new TransportConsoleDebug());
			Sandbox.Initialize(Environment.CurrentDirectory);
			await AntigravityLiveTests.TestAsync(ctx);
			Console.WriteLine($"=== Tests complete: {ctx.Passed} passed, {ctx.Failed} failed ===");
			return ctx.Failed > 0 ? 1 : 0;
		}

		// --test-hallmonitor-learning [modelId ...]: a live experiment on how much a person's Always/Never commands
		// improve a decision model's judgment. Kept out of --test because it sends thousands of requests.
		if (args.Length > 0 && args[0] == "--test-hallmonitor-learning")
		{
			TestContext  ctx      = new TestContext(new TransportConsoleDebug());
			List<string> modelIds = new List<string>();
			for (int i = 1; i < args.Length; i++)
			{
				modelIds.Add(args[i]);
			}

			await HallMonitorLearningLiveTests.TestAsync(ctx, modelIds);
			Console.WriteLine($"=== Tests complete: {ctx.Passed} passed, {ctx.Failed} failed ===");
			return ctx.Failed > 0 ? 1 : 0;
		}

		// Create/attach the git worktree at /workspace before anything reads the working tree. The branch
		// comes from the --worktree-branch startup argument (never an env var). No-op for debug/native runs
		// without the /git mount. A failure here means /workspace is unusable, so abort.
		string worktreeBranch = ArgValue(args, "--worktree-branch");
		// The session's own folder for conversations, logs and staged attachments (see AgentState); a run without it uses .beast here.
		string stateDir = ArgValue(args, "--state-dir");
		if (stateDir.Length > 0)
		{
			AgentState.Initialize(stateDir);
		}
		// No worktree branch means a current-folder launch: no git worktree is set up, but the session is saved and
		// resumed like any other, in its state folder. Only a run with no /workspace at all (a native debugger
		// run) keeps its session in memory, since there is nowhere to save it.
		bool ephemeral               = !Directory.Exists("/workspace");
		(bool wtOk, string wtDetail) = await WorktreeBootstrap.EnsureAsync(worktreeBranch, cts.Token);
		if (!wtOk)
		{
			Console.Error.WriteLine("Failed to set up git worktree at /workspace:");
			Console.Error.WriteLine(string.IsNullOrWhiteSpace(wtDetail) ? "(no output)" : wtDetail);
			return 1;
		}

		// Before anything the model can drive exists: from here on its shell runs as the sandbox's
		// shell user, and the workspace's ownership and permissions keep that user out of the keys,
		// the agent's state, and the git control files.
		Sandbox.Initialize(Environment.CurrentDirectory);

		// --extra-folder <path>, any number of times: one more folder the file tools may write, such as a client's bind for files it
		// reads back.
		foreach (string extraFolder in ArgValues(args, "--extra-folder"))
		{
			Sandbox.AddExtraFolder(extraFolder);
			Console.Error.WriteLine($"[Sandbox] extra folder: {extraFolder}");
		}

		// --memory-file <path>, any number of times: a file the model keeps across sessions, shown in its prompt (MemoryFiles).
		MemoryFiles.Configure(ArgValues(args, "--memory-file"));

		// --model-requests: the client shows request_model's question to the user, so the tool is offered.
		if (Array.IndexOf(args, "--model-requests") >= 0)
		{
			ModelRequests.EnableClientAsks();
		}

		string mount = await Sandbox.MountWorkspaceAsync(cts.Token);
		Console.Error.WriteLine($"[Sandbox] {mount}");
		string lockdown = await Sandbox.LockDownAsync(cts.Token);
		Console.Error.WriteLine($"[Sandbox] {lockdown}");

		// Compacted sessions point their model at a copy of their compaction log its shell can read.
		CompactionLog.MirrorAll();

		// Decide once whether commits are possible here (a repo with a committer identity); roles that
		// list commit_and_rebase only get it when they are.
		await GitTools.ProbeAsync(cts.Token);
		Console.Error.WriteLine($"[Git] {GitTools.CommitDetail}");

		SettingsService settingsService = new SettingsService();
		// --task-role <name>: the role start_task runs, such as Beastmaster's choice; none offers no tasks.
		RoleService roleService = new RoleService(Environment.CurrentDirectory, ArgValue(args, "--host-machine"), ClientPrompt(ArgValue(args, "--prompt-file")), ArgValue(args, "--task-role"),
			ArgValue(args, "--roles-file"));

		// The ChatGPT subscription's tokens live in settings.json beside every other key.
		ChatGptSubscription.Initialize(settingsService);

		// Free local chaos model, always available for driving the stack without spending money:
		// add an endpoint with baseUrl http://localhost:13137/v1 and its "fake-chaos" model appears
		// like any provider's. A taken port just means another agent instance already hosts it.
		FakeLlm fakeLlm = new FakeLlm(FakeLlm.DefaultPort);
		if (fakeLlm.TryStart())
		{
			_ = fakeLlm.RunAsync(cts.Token);
			Console.Error.WriteLine($"[FakeLlm] Chaos model '{FakeLlm.ModelId}' listening at {fakeLlm.BaseUrl} ({FakeLlm.ContextWindow} token window).");
		}

		Watchdog.Start();
		LlmRegistry registry = new LlmRegistry();
		await using TransportWebSocketServer wsServer = new TransportWebSocketServer(13131);

		try
		{
			await wsServer.AcceptAsync(cts.Token);
			ITransportServer  transport    = wsServer;
			AgentOrchestrator orchestrator = new AgentOrchestrator(registry, roleService, settingsService, transport, cts, ephemeral);
			await orchestrator.RunAsync();
			Watchdog.LogRunning("orchestrator stopped");
		}
		catch (OperationCanceledException)
		{
			// Normal shutdown path (Ctrl+C or /quit cancels the root token). Logged so an unexpected
			// top-level unwind is distinguishable from a clean exit in the container logs.
			Console.Error.WriteLine($"[Program] Orchestrator stopped (root cancellation requested: {cts.IsCancellationRequested}).");
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine($"Agent terminated with error: {ex}");
			return 1;
		}

		return 0;
	}

	// --prompt-file <path>: a client's instructions for every role with tools, such as Beastmaster's. A missing file is logged and
	// gives no instructions, so the agent still starts.
	private static string ClientPrompt(string path)
	{
		string text = string.Empty;
		if (path.Length > 0)
		{
			try
			{
				text = File.ReadAllText(path);
				Console.Error.WriteLine($"[Roles] client prompt: {path} ({text.Length} characters)");
			}
			catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
			{
				Console.Error.WriteLine($"[Roles] client prompt {path} unreadable: {ex.Message}");
			}
		}

		return text;
	}

	// Returns the value following a "--flag value" startup argument, or empty if the flag is absent or last.
	private static string ArgValue(string[] args, string flag)
	{
		for (int i = 0; i < args.Length - 1; i++)
		{
			if (args[i] == flag)
			{
				return args[i + 1];
			}
		}
		return string.Empty;
	}

	// Every value that follows a "--flag value" startup argument given more than once, in order.
	private static List<string> ArgValues(string[] args, string flag)
	{
		List<string> values = new List<string>();
		for (int i = 0; i < args.Length - 1; i++)
		{
			if (args[i] == flag && args[i + 1].Length > 0)
			{
				values.Add(args[i + 1]);
			}
		}

		return values;
	}
}