using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;


// /pause and /resume through the real SessionHandler, and the trial request /config sends when a model's
// settings change, both against FakeProvider.
public static class PauseAndTrialTests
{
	private const string kModelId  = "fake-pausable";
	private const string kRoleName = "PauseTester";

	public static async Task TestAsync(TestContext ctx)
	{
		ctx.Log("  PauseAndTrialTests");

		FakeProvider? server = FakeProvider.StartOnRandomPort();
		if (server == null)
		{
			ctx.Log("    SKIP: no free port for the fake provider");
			return;
		}

		using CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
		Task serverTask                   = server.RunAsync(cts.Token);
		try
		{
			TestTreeRules(ctx);
			TestReportNoticeActivity(ctx);
			TestFinishedSessionsCannotContinue(ctx);
			await TestPausedBeforeAnyTurnAsync(ctx, server, cts.Token);
			await TestPauseTakesEffectAtEndOfTurnAsync(ctx, server, cts.Token);
			await TestUserTextEndsPauseAsync(ctx, server, cts.Token);
			await TestResumeWithNothingToSendAsync(ctx, server, cts.Token);
			await TestResumeAfterCancelAsync(ctx, server, cts.Token);
			await TestTrialAsync(ctx, server, cts.Token);
			await TestReasoningSummaryAsync(ctx, server, cts.Token);
			await TestPopAsync(ctx, server, cts.Token);
			TestSummarizerRoles(ctx);
			await TestToolListIsSteadyAsync(ctx, cts.Token);
			await TestSummarizerCallAsync(ctx, server, cts.Token);
			await TestMailboxAsync(ctx, server, cts.Token);
			await TestRunTotalsAsync(ctx, server, cts.Token);
			await TestTasksAsync(ctx, server, cts.Token);
		}
		finally
		{
			cts.Cancel();
			try
			{
				await serverTask;
			}
			catch (OperationCanceledException)
			{
			}
		}
	}

	// Pausing reaches children still working and skips finished ones; resuming releases only what was
	// paused, so a child parked for its own reasons stays parked.
	private static void TestTreeRules(TestContext ctx)
	{
		TestCaptureTransport transport = new TestCaptureTransport();
		Session              parent    = NewSession("tree",   transport);
		Session              busy      = NewSession("tree_1", transport);
		Session              done      = NewSession("tree_2", transport);
		Session              parked    = NewSession("tree_3", transport);
		parent.AddChild(busy);
		parent.AddChild(done);
		parent.AddChild(parked);
		busy.SendBusy();
		parked.Bundle.OnUserMessage("unanswered");
		parked.MarkInterrupted();

		parent.Deliver("tree", "/pause");
		ctx.Assert(  parent.Paused && busy.Paused, "Pause: reaches a child that is working");
		ctx.Assert(!done.Paused && !parked.Paused, "Pause: leaves idle children alone");

		Session late = NewSession("tree_4", transport);
		parent.AddChild(late);
		ctx.Assert(late.Paused, "Pause: a child started while paused waits too");

		parent.Deliver("tree", "/resume");
		ctx.Assert(!parent.Paused && !busy.Paused && !late.Paused, "Resume: releases what was paused");
		ctx.Assert(                      !parked.NeedsAttention(), "Resume: a child parked for its own reasons stays parked");

		int frames = 0;
		foreach ((FrameType type, string text) in transport.Snapshot())
		{
			if (type == FrameType.Config && text.Contains("session-state", StringComparison.Ordinal))
			{
				frames++;
			}
		}
		ctx.AssertEqual(6, frames, "Pause: the client hears each change of state");
		busy.SendIdle();
	}

	// A delegate's report counts as work out until its notice reaches the model. Filed while the session is idle, it holds
	// until the next turn starts, so the client never sees a moment with nothing running. Filed and drained into a running
	// turn, it lets go when that turn ends: no next turn comes, and beast -p waits for nothing running before it exits.
	private static void TestReportNoticeActivity(TestContext ctx)
	{
		TestCaptureTransport idleTransport = new TestCaptureTransport();
		Session              idle          = NewSession("notice", idleTransport);
		idle.OpenMailbox("notice_1", "Developer build_it");
		idle.FillMailbox("notice_1", true, "report", 3);
		idle.AddUserMessage(Session.MailNotice("Developer build_it"));
		while (idle.TryDequeuePending(out string? _))
		{
		}
		ctx.AssertEqual("waiting 1", LastActivity(idleTransport), "Mailbox: a report taken at the turn boundary still counts until the turn starts");
		idle.SendBusy();
		idle.SendIdle();
		ctx.AssertEqual("idle 0", LastActivity(idleTransport), "Mailbox: and that turn's end leaves nothing running");

		TestCaptureTransport busyTransport = new TestCaptureTransport();
		Session              busy          = NewSession("notice2", busyTransport);
		busy.OpenMailbox("notice2_1", "Developer build_it");
		busy.SendBusy();
		busy.FillMailbox("notice2_1", true, "report", 3);
		busy.AddUserMessage(Session.MailNotice("Developer build_it"));
		ctx.AssertEqual("waiting 1", LastActivity(busyTransport), "Mailbox: a report filed mid-turn counts as work out");
		while (busy.TryDequeuePending(out string? _))
		{
		}
		busy.SendIdle();
		ctx.AssertEqual("idle 0", LastActivity(busyTransport), "Mailbox: a report drained into the running turn leaves nothing running when it ends");
	}

	// The last Activity frame the transport carried, as "<kind> <processes>".
	private static string LastActivity(TestCaptureTransport transport)
	{
		string last = string.Empty;
		foreach ((FrameType type, string text) in transport.Snapshot())
		{
			if (type == FrameType.Activity)
			{
				last = text;
			}
		}
		return last;
	}

	private static async Task TestPausedBeforeAnyTurnAsync(TestContext ctx, FakeProvider server, CancellationToken ct)
	{
		await using Rig rig = await Rig.StartAsync(server, ct);
		rig.Session.Deliver(rig.Session.Id, "hello");
		rig.Session.Deliver(rig.Session.Id, "/pause");
		server.Enqueue(FakeReply.Say("counted"));
		server.Enqueue(FakeReply.Say("answered"));

		await Task.Delay(500, ct);
		ctx.AssertEqual(0, server.Requests().Count, "Pause: a paused session sends nothing");
		ctx.Assert(LastPlayState(rig.Transport).Contains("\"canContinue\":true", StringComparison.Ordinal), "Play: offered for a message waiting behind a pause");

		rig.Session.Deliver(rig.Session.Id, "/resume");
		ctx.Assert(await WaitForAsync(() => LastIs<AssistantMessage>(rig.Session), ct), "Resume: the waiting message is sent");
		ctx.Assert(!rig.Session.Paused, "Resume: the session is no longer paused");
	}

	// The pause lands while the model's tool-call turn is on the wire: that turn and its tool run finish
	// and commit, and the next request does not go out until /resume.
	private static async Task TestPauseTakesEffectAtEndOfTurnAsync(TestContext ctx, FakeProvider server, CancellationToken ct)
	{
		await using Rig rig = await Rig.StartAsync(server, ct);
		server.Enqueue(FakeReply.Say("counted"));
		server.Enqueue(FakeReply.Call("call_1", "ls", "{\"folder\":\".\"}"));
		server.Enqueue(FakeReply.Say("finished"));
		server.OnRequest(count =>
		{
			if (count == 2)
			{
				rig.Session.Deliver(rig.Session.Id, "/pause");
			}
		});

		rig.Session.Deliver(rig.Session.Id, "go");
		ctx.Assert(await WaitForAsync(() => LastIs<ToolResultMessage>(rig.Session), ct), "Pause: the turn in flight finishes, its tool result committed");

		await Task.Delay(500, ct);
		ctx.AssertEqual(2, server.Requests().Count, "Pause: no further request goes out");
		ctx.Assert(LastIs<ToolResultMessage>(rig.Session), "Pause: the conversation waits on the tool result");
		ctx.Assert(LastPlayState(rig.Transport).Contains("\"canContinue\":true", StringComparison.Ordinal), "Play: offered when stopped on a tool result");

		rig.Session.Deliver(rig.Session.Id, "/resume");
		ctx.Assert(await WaitForAsync(() => LastIs<AssistantMessage>(rig.Session), ct), "Resume: the conversation continues where it stopped");
		ctx.AssertEqual(3, server.Requests().Count, "Resume: with exactly one more request");
	}

	private static async Task TestUserTextEndsPauseAsync(TestContext ctx, FakeProvider server, CancellationToken ct)
	{
		await using Rig rig = await Rig.StartAsync(server, ct);
		rig.Session.Deliver(rig.Session.Id, "/pause");
		server.Enqueue(FakeReply.Say("counted"));
		server.Enqueue(FakeReply.Say("answered"));

		rig.Session.Deliver(rig.Session.Id, "are you there");
		ctx.Assert(await WaitForAsync(() => LastIs<AssistantMessage>(rig.Session), ct), "Pause: text from the user is answered");
		ctx.Assert(!rig.Session.Paused, "Pause: and ends the pause");
	}

	private static async Task TestResumeWithNothingToSendAsync(TestContext ctx, FakeProvider server, CancellationToken ct)
	{
		await using Rig rig = await Rig.StartAsync(server, ct);
		server.Enqueue(FakeReply.Say("counted"));
		server.Enqueue(FakeReply.Say("answered"));
		rig.Session.Deliver(rig.Session.Id, "hello");
		await WaitForAsync(() => LastIs<AssistantMessage>(rig.Session), ct);
		int before = server.Requests().Count;

		rig.Session.Deliver(rig.Session.Id, "/resume");
		ctx.Assert(await WaitForAsync(() => HasStatus(rig.Transport, "Nothing to resume"), ct), "Resume: says so when the model has already answered");
		ctx.AssertEqual(before, server.Requests().Count, "Resume: and sends nothing");
		ctx.Assert(!LastPlayState(rig.Transport).Contains("\"canContinue\":true", StringComparison.Ordinal), "Play: not offered once the model has answered");
	}

	// A subagent that delivered its result ends on the terminator's tool result, which must not read as
	// more to send, and a compaction predecessor stays parked whatever it ended on.
	private static void TestFinishedSessionsCannotContinue(TestContext ctx)
	{
		TestCaptureTransport transport = new TestCaptureTransport();

		Session finished = NewSession("finished", transport);
		finished.Data.Messages.Add(new ToolResultMessage("call_1", "ok"));
		finished.ReportPlayState();
		ctx.Assert(LastPlayState(transport).Contains("\"canContinue\":true", StringComparison.Ordinal), "Play: offered for a conversation stopped on a tool result");
		finished.SetTerminationStatus(SessionStatus.Success);
		finished.ReportPlayState();
		ctx.Assert(LastPlayState(transport).Contains("\"canContinue\":false", StringComparison.Ordinal), "Play: withdrawn once the session has delivered its result");
		ctx.Assert(!finished.RequestSend(), "Resume: a finished session has nothing to send");

		Session failed = NewSession("failed", transport);
		failed.Bundle.OnUserMessage("unanswered");
		failed.SetTerminationStatus(SessionStatus.Failure);
		ctx.Assert(!failed.RequestSend(), "Resume: nor does one that reported failure");

		Session predecessor = NewSession("predecessor", transport);
		predecessor.Bundle.OnUserMessage("unanswered");
		predecessor.MarkInterrupted();
		predecessor.MarkCompactedAway();
		predecessor.Deliver("predecessor", "/resume");
		ctx.Assert(!predecessor.RequestSend(), "Resume: a compaction predecessor has nothing to send");
		while (predecessor.TryDequeuePending(out string? _))
		{
		}
		ctx.Assert(!predecessor.NeedsAttention(), "Resume: and stays parked");
	}

	private static string LastPlayState(TestCaptureTransport transport)
	{
		string last = string.Empty;
		foreach ((FrameType type, string text) in transport.Snapshot())
		{
			if (type == FrameType.Config && text.Contains("session-state", StringComparison.Ordinal))
			{
				last = text;
			}
		}
		return last;
	}

	private static async Task TestResumeAfterCancelAsync(TestContext ctx, FakeProvider server, CancellationToken ct)
	{
		await using Rig rig = await Rig.StartAsync(server, ct);
		rig.Session.Bundle.OnUserMessage("left unanswered");
		rig.Session.MarkInterrupted();
		server.Enqueue(FakeReply.Say("counted"));
		server.Enqueue(FakeReply.Say("answered"));

		await Task.Delay(300, ct);
		ctx.AssertEqual(0, server.Requests().Count, "Resume: an interrupted session is parked");

		rig.Session.Deliver(rig.Session.Id, "/resume");
		ctx.Assert(await WaitForAsync(() => LastIs<AssistantMessage>(rig.Session), ct), "Resume: an interrupted session is sent again");
	}

	private static async Task TestTrialAsync(TestContext ctx, FakeProvider server, CancellationToken ct)
	{
		LlmRegistry registry = new LlmRegistry();
		registry.RecordCatalog(server.ChatEndpoint, new List<DiscoveredModel>
		{
			new DiscoveredModel { Id = "trial", Name = "Trial", ContextWindow = 200000 },
			new DiscoveredModel { Id = "decider", Name = "Decider", ContextWindow = 16384, Outputs = new List<string> { OutputModality.Decisions } }
		});
		AutoModelConfig candidate = new AutoModelConfig { Id = "trial", Temperature = 0.7m };

		// A reasoning model can spend the whole allowance thinking; it still answered.
		server.Reset();
		server.Enqueue(FakeReply.Turn("hmm", string.Empty, new List<(string, string, string)>()).WithFinish("length"));
		(LlmService? passing, string none) = registry.CreateTrialService(server.ChatEndpoint, "fake-key", candidate);
		ctx.AssertEqual(string.Empty, none, "Trial: a listed model gets a service");
		ctx.AssertEqual(string.Empty, await ModelTrial.RunAsync(passing!, "trial-session", ct), "Trial: thinking until cut off counts as an answer");
		ctx.AssertEqual(1, server.Requests().Count, "Trial: one request, not retried");
		ctx.Assert(passing!.ResendsThinking, "Thinking: replayed on Chat Completions by default");
		JsonNode body = server.Requests()[0].Body;
		ctx.AssertEqual(  16, body["max_completion_tokens"]?.GetValue<int>() ?? 0, "Trial: asks for 16 tokens");
		ctx.AssertEqual(0.7m,      body["temperature"]?.GetValue<decimal>() ?? 0m, "Trial: with the unsaved settings");

		// Compaction's projection relies on this: only plain-text replay fills the window from canonical.
		server.Reset();
		server.Enqueue(FakeReply.Say("hi"));
		passing.Model.Config.RetainReasoning = false;
		ctx.Assert(!passing.ResendsThinking, "Thinking: not replayed once the model is set not to retain it");

		registry.RecordCatalog(server.MessagesEndpoint, new List<DiscoveredModel> { new DiscoveredModel { Id = "trial", Name = "Trial", ContextWindow = 200000 } });
		(LlmService? messages, string _) = registry.CreateTrialService(server.MessagesEndpoint, "fake-key", new AutoModelConfig { Id = "trial" });
		ctx.AssertEqual(string.Empty, await ModelTrial.RunAsync(messages!, "trial-session", ct), "Thinking: the Messages trial answers");
		ctx.Assert(!messages!.ResendsThinking, "Thinking: Messages does not replay it from canonical");

		server.Reset();
		// A real provider refuses every form of the request, so the script does too: the protocol's own
		// fallbacks (such as retrying without streaming) must not read as the model having answered.
		for (int i = 0; i < 8; i++)
		{
			server.Enqueue(FakeReply.Error(400, "{\"error\":{\"message\":\"temperature must be below 2\"}}"));
		}

		(LlmService? failing, string _) = registry.CreateTrialService(server.ChatEndpoint, "fake-key", candidate);
		string refused                  = await ModelTrial.RunAsync(failing!, "trial-session", ct);
		ctx.Assert(refused.Contains("temperature must be below 2", StringComparison.Ordinal), $"Trial: the provider's refusal comes back ({refused}, after {server.Requests().Count} requests)");
		ctx.Assert(server.Requests().Count <= 3, $"Trial: a refusal is not ground through the retries ({server.Requests().Count} requests)");

		(LlmService? fresh, string _) = registry.CreateTrialService(server.ChatEndpoint, "fake-key", candidate);
		ctx.Assert(!fresh!.IsDown, "Trial: a failure marks nothing down");

		(LlmService? missing, string gone) = registry.CreateTrialService(server.ChatEndpoint, "fake-key", new AutoModelConfig { Id = "nope" });
		ctx.Assert(missing == null && gone.Contains("not in the catalog", StringComparison.Ordinal), "Trial: a model the endpoint does not list is reported");

		(LlmService? decider, string skipped) = registry.CreateTrialService(server.ChatEndpoint, "fake-key", new AutoModelConfig { Id = "decider" });
		ctx.Assert(decider == null && skipped.Length == 0, "Trial: a decisions-only model has nothing to try and no error");
	}

	// The whole path through a real handler: a long trace on a model that replays reasoning costs nothing while
	// the conversation runs, and /compact summarizes it, swapping the summary and a reference in, with the
	// original in the log. A compaction that goes on to a full summary pays for no trace summaries at all.
	private static async Task TestReasoningSummaryAsync(TestContext ctx, FakeProvider server, CancellationToken ct)
	{
		const string kAsk = "Condense this AI agent";
		string trace        = "worked it out\n" + new string('t', 3000);
		await using Rig rig = await Rig.StartAsync(server, ct);
		server.Enqueue(FakeReply.Say("counted"));
		server.Enqueue(FakeReply.Turn(trace, "answered", new List<(string, string, string)>()));

		rig.Session.Deliver(rig.Session.Id, "first");
		ctx.Assert(await WaitForAsync(() => AssistantCount(rig.Session) == 1, ct), "Summary: the long trace's turn is answered");

		server.Enqueue(FakeReply.Say("two"));
		rig.Session.Deliver(rig.Session.Id, "second");
		ctx.Assert(await WaitForAsync(() => AssistantCount(rig.Session) == 2, ct), "Summary: the conversation carries on");
		server.Enqueue(FakeReply.Say("three"));
		rig.Session.Deliver(rig.Session.Id, "third");
		ctx.Assert(await WaitForAsync(() => AssistantCount(rig.Session) == 3, ct), "Summary: and on");
		server.Enqueue(FakeReply.Say("four"));
		rig.Session.Deliver(rig.Session.Id, "fourth");
		ctx.Assert(await WaitForAsync(() => AssistantCount(rig.Session) == 4, ct), "Summary: and on again");
		await Task.Delay(300, ct);
		ctx.Assert(!AnyRequestContains(server, kAsk), "Summary: nothing is summarized before compaction");

		string logPath = CompactionLog.PathFor(rig.Session.Id);
		server.Enqueue(FakeReply.Say("The trace concluded something."));
		rig.Session.Deliver(rig.Session.Id, "/compact");
		ctx.Assert(await WaitForAsync(() => File.Exists(logPath), ct), "Summary: compaction writes its log");
		ctx.AssertContains(File.ReadAllText(logPath), trace, "Summary: with the original trace");
		File.Delete(logPath);
		JsonNode? summaryRequest = LastRequestContaining(server, kAsk);
		ctx.Assert(summaryRequest != null, "Summary: a mechanical compaction summarizes the trace it takes out");
		ctx.AssertContains(summaryRequest!.ToJsonString(), "worked it out", "Summary: the request carries the trace");
		ctx.Assert(summaryRequest["tools"] == null, "Summary: and no tools");

		// A user message too big for the mechanical pass to help: it goes straight to the full summary.
		await using Rig full = await Rig.StartAsync(server, ct);
		int before           = server.Requests().Count;
		server.Enqueue(FakeReply.Say("counted"));
		server.Enqueue(FakeReply.Turn(trace, "answered", new List<(string, string, string)>()));
		full.Session.Deliver(full.Session.Id, new string('u', 60000));
		ctx.Assert(await WaitForAsync(() => AssistantCount(full.Session) == 1, ct), "Summary: the big conversation answers");
		for (int i = 2; i <= 4; i++)
		{
			int want = i;
			server.Enqueue(FakeReply.Say($"turn {i}"));
			full.Session.Deliver(full.Session.Id, $"more {i}");
			ctx.Assert(await WaitForAsync(() => AssistantCount(full.Session) == want, ct), $"Summary: the big conversation reaches turn {i}");
		}
		for (int i = 0; i < 8; i++)
		{
			server.Enqueue(FakeReply.Say("A summary of everything."));
		}

		// The rig measures every prompt at 100 tokens, so this window leaves the mechanical pass unable to reach
		// half of it: the big user message stays verbatim.
		full.Session.Data.ContextWindow = 150;
		full.Session.Deliver(full.Session.Id, "/compact");
		ctx.Assert(await WaitForAsync(() => SentContains(full.Transport, "[Compaction] Complete.") || SentContains(full.Transport, "[Compaction] Failed."), ct), "Summary: the compaction finishes");
		ctx.Assert(!SentContains(full.Transport, "elided mechanically"), "Summary: the mechanical pass declined");
		ctx.Assert(           !AnyRequestContains(server, kAsk, before), "Summary: and no trace summaries are paid for");
		File.Delete(CompactionLog.PathFor(full.Session.Id));

		// With the flag off nothing replays reasoning, so no summary is paid for.
		await using Rig plain                = await Rig.StartAsync(server, ct);
		plain.Service.Config.RetainReasoning = false;
		server.Enqueue(FakeReply.Say("counted"));
		server.Enqueue(FakeReply.Turn(trace, "answered", new List<(string, string, string)>()));
		plain.Session.Deliver(plain.Session.Id, "first");
		ctx.Assert(await WaitForAsync(() => LastIs<AssistantMessage>(plain.Session), ct), "Summary: the flag-off conversation answers");
		await Task.Delay(300, ct);
		ctx.AssertEqual(2, server.Requests().Count, "Summary: and nothing extra is requested");
	}

	// A resumed subagent carries on with the budget it had, rather than being handed it all again. One that has
	// already answered runs free.
	private static void TestBudgetSurvivesResume(TestContext ctx, TestCaptureTransport transport)
	{
		BeastSession data    = new BeastSession("budget-resume", "budget", "model", "Developer", "return_to_caller", new List<CanonicalMessage>(), null, 0m, 0, 0, 0, true);
		data.WorkTurns       = 7;
		data.BudgetWarnLevel = 1;
		string       saved   = System.Text.Json.JsonSerializer.Serialize(data, BeastJson.Persist.BeastSession);
		BeastSession loaded  = System.Text.Json.JsonSerializer.Deserialize(saved, BeastJson.Persist.BeastSession)!;
		ctx.AssertEqual(7,       loaded.WorkTurns, "Resume: work turns are saved");
		ctx.AssertEqual(1, loaded.BudgetWarnLevel, "Resume: and the last warning");

		SessionHandler owing = new SessionHandler(new Session(loaded, "prompt", transport, true));
		ctx.AssertEqual(7,       (int)Reflect.GetField(owing, "_workTurns")!, "Resume: a session owing a reply carries on");
		ctx.AssertEqual(1, (int)Reflect.GetField(owing, "_budgetWarnLevel")!, "Resume: without its warning again");

		BeastSession answered = new BeastSession("budget-answered", "budget", "model", "Developer", string.Empty, new List<CanonicalMessage>(), null, 0m, 0, 0, 0, true);
		answered.WorkTurns    = 7;
		SessionHandler free   = new SessionHandler(new Session(answered, "prompt", transport, true));
		ctx.AssertEqual(0, (int)Reflect.GetField(free, "_workTurns")!, "Resume: one that has answered runs free");
	}

	// file_subagent: the helper is seeded with the request, the file's path and size and the numbered start of the
	// file, gets read-only tools and return_to_caller, and its answer is all the caller receives.
	private static async Task TestFileSubagentAsync(TestContext ctx, FakeProvider server, AgentOrchestrator orchestrator, RoleService roles, Session parent, CancellationToken ct)
	{
		string folder = Path.Combine(Path.GetTempPath(), $"beast-filesub-{Guid.NewGuid():N}");
		Directory.CreateDirectory(folder);
		string       file  = Path.Combine(folder, "notes.txt");
		List<string> lines = new List<string>();
		for (int i = 1; i <= 400; i++)
		{
			lines.Add($"line {i} says {i * 7}");
		}

		File.WriteAllText(file, string.Join("\n", lines) + "\n");
		Role            job   = roles.GetRole(FileSubagent.RoleName)!;
		SpawnSummarizer spawn = (name, display, system, user, tools, turns, token) => orchestrator.RunSummarizerAsync(parent, name, display, system, user, tools, turns, token);

		server.Reset();
		server.Enqueue(FakeReply.Say("counted"));
		server.Enqueue(FakeReply.Call("s1", "return_to_caller", "{\"output\":\"line 12 says 84\",\"success\":true}"));
		ToolResult answer = await FileSubagent.AskAsync("fs1", file, "What does line 12 say?", job, spawn, ct);
		ctx.Assert(answer.ExitCode == 0, $"FileSubagent: it answers ({answer.StdOut} {answer.StdErr})");
		ctx.AssertEqual("line 12 says 84", answer.StdOut, "FileSubagent: the caller gets the helper's answer and nothing else");

		JsonNode body = server.Requests()[server.Requests().Count - 1].Body;
		string   sent = body["messages"]!.ToJsonString();
		ctx.AssertContains(sent, "Request: What does line 12 say?", "FileSubagent: the helper gets the request");
		// sent is JSON, so the path is looked for as JSON writes it: a Windows path's backslashes come out doubled.
		ctx.AssertContains(sent, JsonValue.Create($"File: {file} (").ToJsonString().Trim('"'), "FileSubagent: and the file's path");
		ctx.AssertContains(sent, "400 lines",             "FileSubagent: and its size");
		ctx.AssertContains(sent, "Lines 1-300 of 400",    "FileSubagent: and says how much of it is shown");
		ctx.AssertContains(sent, "\\nline 12 says 84\\n", "FileSubagent: the file's lines as they are");
		ctx.Assert(   !sent.Contains("12:line 12", StringComparison.Ordinal), "FileSubagent: with no line numbers added");
		ctx.Assert(!sent.Contains("line 301 says", StringComparison.Ordinal), "FileSubagent: only the start is in the seed");
		List<string> names = ToolNames(body);
		names.Sort(StringComparer.Ordinal);
		ctx.AssertEqual("ls,read_file,readonly_bash,return_to_caller", string.Join(",", names), "FileSubagent: it can only read, and answer");
		ctx.AssertEqual(                        FileSubagent.MaxTurns,            job.MaxTurns, "FileSubagent: within its turn limit");

		ToolResult empty = await FileSubagent.AskAsync("fs2", file, " ", job, spawn, ct);
		ctx.Assert(empty.ExitCode != 0 && empty.StdErr.Contains("prompt", StringComparison.Ordinal), $"FileSubagent: an empty prompt is refused before any model runs — {empty.StdErr}");

		string binary = Path.Combine(folder, "blob.bin");
		File.WriteAllBytes(binary, new byte[] { 1, 0, 2, 0, 3 });
		ToolResult refused = await FileSubagent.AskAsync("fs3", binary, "What is it?", job, spawn, ct);
		ctx.Assert(refused.ExitCode != 0 && refused.StdErr.Contains("binary", StringComparison.Ordinal), $"FileSubagent: a binary file is refused — {refused.StdErr}");

		Directory.Delete(folder, true);
		server.Reset();
	}

	// The small jobs are prompts on the Summarizer's models, and have nothing to show in /role.
	private static void TestSummarizerRoles(TestContext ctx)
	{
		RoleService roles      = new RoleService(Environment.CurrentDirectory);
		Role        summarizer = roles.Roles[ReasoningSummarizer.RoleName];
		ctx.Assert(RoleService.IsListed(summarizer), "Summarizer: has the one model list");
		foreach (string job in new string[] { FileSubagent.RoleName, "WebSearch" })
		{
			ctx.Assert(!RoleService.IsListed(roles.Roles[job]), $"Summarizer: {job} has no models of its own and is not listed");
			ctx.AssertEqual(string.Join(",", summarizer.Models), string.Join(",", roles.GetRole(job)!.Models), $"Summarizer: {job} runs on its models");
		}
		ctx.Assert(RoleService.IsListed(roles.Roles["MediaReader"]), "Summarizer: MediaReader keeps its own list");
		foreach (string retired in new string[] { "Explorer", "WebFetch", "WebFetchSummary" })
		{
			ctx.Assert(roles.GetRole(retired) == null, $"Summarizer: the retired {retired} role is gone");
		}

		Role fileJob = roles.GetRole(FileSubagent.RoleName)!;
		ctx.AssertEqual(6, fileJob.MaxTurns, "Summarizer: FileSubagent gets 6 turns");
		ctx.AssertEqual("read_file,readonly_bash,ls", string.Join(",", fileJob.Tools), "Summarizer: and only tools that read");

		string searchPrompt = roles.SummarizerPrompt("WebSearch");
		ctx.AssertContains(searchPrompt, "untrusted data",   "Summarizer: web search gets the shared hygiene");
		ctx.AssertContains(searchPrompt, "web search agent", "Summarizer: on top of its own prompt");
	}

	// The call itself: the caller's prompt on top of the Summarizer's, the first message, and exactly the
	// tools asked for, through the real orchestrator against the fake provider.
	private static async Task TestSummarizerCallAsync(TestContext ctx, FakeProvider server, CancellationToken ct)
	{
		server.Reset();
		ModelConfig                  config   = new ModelConfig { Id = kModelId, Name = "Fake Pausable", ContextWindow = 200000, MaxOutputTokens = 4096 };
		LlmModel                     model    = new LlmModel(kModelId, server.ChatEndpoint, "fake-key", new List<JsonObject>(), new List<JsonObject>(), config);
		LlmRegistry                  registry = new LlmRegistry();
		Dictionary<string, LlmModel> models   = new Dictionary<string, LlmModel>(StringComparer.OrdinalIgnoreCase);
		models[kModelId]                      = model;
		registry.RestoreModels(models);

		RoleService roles                         = new RoleService(Environment.CurrentDirectory);
		roles.Roles[ReasoningSummarizer.RoleName] = roles.Roles[ReasoningSummarizer.RoleName].WithModels(new List<string> { kModelId });

		using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
		TestCaptureTransport transport         = new TestCaptureTransport();
		AgentOrchestrator    orchestrator      = new AgentOrchestrator(registry, roles, new SettingsService(), transport, lifetime, true);
		Session              parent            = NewSession(Guid.NewGuid().ToString("N"), transport);
		orchestrator.RegisterSession(parent);

		server.Enqueue(FakeReply.Say("counted"));
		server.Enqueue(FakeReply.Call("r1", "return_to_caller", "{\"output\":\"lines 1 to 2\",\"success\":true}"));
		(bool ok, string text, int _) = await orchestrator.RunSummarizerAsync(parent, FileSubagent.RoleName, "explore", "Cite the lines.", "the goal and a window", new List<string>(), 3, ct);
		ctx.Assert(ok, $"Call: comes back ({text})");
		ctx.AssertEqual("lines 1 to 2", text, "Call: with what the job returned");

		JsonNode body = server.Requests()[server.Requests().Count - 1].Body;
		string   sent = body["messages"]!.ToJsonString();
		ctx.AssertContains(sent, "untrusted data",        "Call: the Summarizer's hygiene is in the system prompt");
		ctx.AssertContains(sent, "Cite the lines.",       "Call: with the caller's prompt added");
		ctx.AssertContains(sent, "the goal and a window", "Call: and the caller's first message");
		ctx.AssertEqual("return_to_caller", string.Join(",", ToolNames(body)), "Call: no tools means only the way to reply");

		server.Reset();
		server.Enqueue(FakeReply.Say("counted"));
		server.Enqueue(FakeReply.Call("r2", "return_to_caller", "{\"output\":\"done\",\"success\":true}"));
		(bool okTools, string _, int _) = await orchestrator.RunSummarizerAsync(parent, FileSubagent.RoleName, "tools", "Work on it.", "the file", new List<string> { "read_file", "bash" }, 12, ct);
		ctx.Assert(okTools, "Call: with tools comes back");
		List<string> names = ToolNames(server.Requests()[server.Requests().Count - 1].Body);
		ctx.Assert(names.Contains("read_file") && names.Contains("bash") && names.Contains("return_to_caller") && names.Count == 3, $"Call: exactly the tools asked for ({string.Join(",", names)})");
		ctx.Assert(!server.Requests()[server.Requests().Count - 1].Body["messages"]!.ToJsonString().Contains("This run is deterministically seeded", StringComparison.Ordinal), "Seeded run: a model with no seed is told nothing");

		await TestFileSubagentAsync(ctx, server, orchestrator, roles, parent, ct);
		TestBudgetSurvivesResume(ctx, transport);

		// A call that starts a child waits while it runs, and the child's total reaches the parent when it replies.
		server.Reset();
		long      before  = parent.WorkedMs;
		ToolClock clock   = new ToolClock();
		ToolClock.Current = clock;
		server.Enqueue(FakeReply.Say("counted"));
		server.Enqueue(FakeReply.Call("r3", "return_to_caller", "{\"output\":\"done\",\"success\":true}").WithGenerate(800));
		(bool okTimed, string _, int _) = await orchestrator.RunSummarizerAsync(parent, FileSubagent.RoleName, "timed", "Cite the lines.", "the goal", new List<string>(), 3, ct);
		long callWorked                 = clock.WorkedMs;
		ToolClock.Current               = null;
		long childWorked                = parent.WorkedMs - before;
		ctx.Assert(okTimed && childWorked >= 700 && childWorked < 2500, $"WorkTime: a child's time reaches its parent by the time it has replied (got {childWorked} ms)");
		ctx.Assert(callWorked < 400, $"WorkTime: the call that started it counts only its own time, not the child's run (got {callWorked} ms)");

		// With a seed, a conversation with tools is told.
		ModelConfig seededConfig = new ModelConfig { Id = kModelId, Name = "Fake Seeded", ContextWindow = 200000, MaxOutputTokens = 4096, Seed = 7 };
		models[kModelId]         = new LlmModel(kModelId, server.ChatEndpoint, "fake-key", new List<JsonObject>(), new List<JsonObject>(), seededConfig);
		registry.RestoreModels(models);
		server.Reset();
		server.Enqueue(FakeReply.Say("counted"));
		server.Enqueue(FakeReply.Call("r4", "return_to_caller", "{\"output\":\"done\",\"success\":true}"));
		await orchestrator.RunSummarizerAsync(parent, FileSubagent.RoleName, "seeded", "Cite the lines.", "the goal", new List<string>(), 3, ct);
		ctx.AssertContains(server.Requests()[server.Requests().Count - 1].Body["messages"]!.ToJsonString(), "This run is deterministically seeded", "Seeded run: a seeded model is warned in its system prompt");
		ctx.Assert(!server.Requests()[server.Requests().Count - 1].Body["messages"]!.ToJsonString().Contains("[Worktree]", StringComparison.Ordinal), "Seeded run: a subagent is not told a branch or worktree name");

		// A role's model with no seed takes its caller's, and keeps it as its session goes on.
		ModelConfig plainConfig = new ModelConfig { Id = "plain", Name = "Fake Plain", ContextWindow = 200000, MaxOutputTokens = 4096 };
		LlmModel    plainModel  = new LlmModel("plain", server.ChatEndpoint, "fake-key", new List<JsonObject>(), new List<JsonObject>(), plainConfig);
		models["plain"]         = plainModel;
		registry.RestoreModels(models);
		roles.Roles[ReasoningSummarizer.RoleName] = roles.Roles[ReasoningSummarizer.RoleName].WithModels(new List<string> { "plain" });
		server.Reset();
		server.Enqueue(FakeReply.Say("counted"));
		server.Enqueue(FakeReply.Call("r5", "return_to_caller", "{\"output\":\"done\",\"success\":true}"));
		await orchestrator.RunSummarizerAsync(parent, FileSubagent.RoleName, "conferred", "Cite the lines.", "the goal", new List<string>(), 3, ct);
		JsonNode conferred = server.Requests()[server.Requests().Count - 1].Body;
		// Its first request has no assistant turn yet, so it carries the caller's seed as it is.
		ctx.AssertEqual(7L, server.Requests()[0].Body["seed"]?.GetValue<long>() ?? -1L, "Seeded run: a model with no seed takes its caller's");
		ctx.AssertContains(conferred["messages"]!.ToJsonString(), "This run is deterministically seeded", "Seeded run: and is told about the run");

		BeastSession child     = new BeastSession("p_9", "p_9", "plain", "r", string.Empty, new List<CanonicalMessage>(), null, 0m, 0, 0, 0, true);
		child.ConferredSeed    = 7;
		BeastSession? reloaded = System.Text.Json.JsonSerializer.Deserialize(System.Text.Json.JsonSerializer.Serialize(child, BeastJson.Persist.BeastSession), BeastJson.Persist.BeastSession);
		ctx.AssertEqual(7L, reloaded?.ConferredSeed ?? -1L, "Seeded run: a conferred seed is kept in the session's file");
		ctx.AssertEqual(7L, registry.SeedOf(new Session(child, string.Empty, transport, true)) ?? -1L, "Seeded run: and passes on to what that session calls");

		// A seeded model does not fall back. The same list falls back without a seed.
		roles.Roles[ReasoningSummarizer.RoleName] = roles.Roles[ReasoningSummarizer.RoleName].WithModels(new List<string> { kModelId, "plain" });
		Role        twoModels                     = roles.Roles[ReasoningSummarizer.RoleName];
		LlmService? seededTop                     = registry.CreateService(twoModels, kModelId, 0, false);
		ctx.Assert(seededTop != null && seededTop.Seeded && registry.CreateFallbackService(seededTop, 0, false, new HashSet<string>()) == null, "Seeded run: a seeded model has no fallback");
		models[kModelId] = new LlmModel(kModelId, server.ChatEndpoint, "fake-key", new List<JsonObject>(), new List<JsonObject>(), new ModelConfig { Id = kModelId, Name = "Fake", ContextWindow = 200000, MaxOutputTokens = 4096 });
		registry.RestoreModels(models);
		LlmService? plainTop = registry.CreateService(twoModels, kModelId, 0, false);
		ctx.Assert(plainTop != null && registry.CreateFallbackService(plainTop, 0, false, new HashSet<string>()) != null, "Unseeded run: the same list falls back");

		// The last model in the list falls back up to the first, the ObolApps case: a session moved down to
		// a local model died there with a healthy subscription above it. Never to a model this turn left.
		LlmService? plainBottom = registry.CreateService(twoModels, "plain", 0, false);
		LlmService? wrapped     = plainBottom != null ? registry.CreateFallbackService(plainBottom, 0, false, new HashSet<string>()) : null;
		ctx.AssertEqual(kModelId, wrapped?.Model.ConfigId ?? string.Empty, "Fallback: the last model in the list falls back to one above it");
		ctx.Assert(plainBottom != null && registry.CreateFallbackService(plainBottom, 0, false, new HashSet<string> { kModelId }) == null, "Fallback: but never to a model the turn already left");

		// A seed only counts on a protocol that has one.
		LlmModel Seeded(string endpoint)
		{
			return new LlmModel("m", endpoint, "k", new List<JsonObject>(), new List<JsonObject>(), new ModelConfig { Id = "m", Name = "m", ContextWindow = 1000, MaxOutputTokens = 100, Seed = 3 });
		}

		foreach ((DetectedProtocol protocol, bool takes) in new[] { (DetectedProtocol.ChatCompletions, true), (DetectedProtocol.Anthropic, false), (DetectedProtocol.Responses, false), (DetectedProtocol.ClaudeDashP, false) })
		{
			ctx.AssertEqual(takes, Service(Seeded("http://x/v1/y"), protocol, new ModelAvailability()).Seeded, $"Seeded run: a seed on {protocol} {(takes ? "counts" : "does not count")}");
		}

		ctx.Assert(ProtocolProxy.EndpointTakesSeed(ModelCatalog.NormalizeRequestEndpoint("http://x/v1")) && !ProtocolProxy.EndpointTakesSeed("https://x/v1/messages") && !ProtocolProxy.EndpointTakesSeed("https://x/v1/responses"), "Seeded run: the config page can tell which endpoints take a seed");

		// Hiding host_command leaves everything else in order.
		Tool Named(string name)
		{
			return new Tool { Definition = new ToolDefinition { Type = "function", Function = new FunctionDefinition { Name = name, Description = name, Parameters = new JsonObject() } } };
		}

		Tool[] kept = (Tool[])Reflect.Static(typeof(SessionHandler), "WithoutHostCommand", new Type[] { typeof(Tool[]) }, new object[] { new Tool[] { Named("bash"), Named("host_command"), Named("ls") } })!;
		ctx.AssertEqual("bash,ls", string.Join(",", Array.ConvertAll(kept, t => t.Definition.Function.Name)), "Seeded run: host_command is not offered");

		// Root IDs count up, and hold nothing that reads as a child.
		long first = long.Parse(SessionService.AllocateRootId());
		ctx.AssertEqual(first + 1, long.Parse(SessionService.AllocateRootId()), "Session IDs: each root takes the next number");

		await WaitsOutFailuresAsync(ctx, server, ct);

		lifetime.Cancel();
	}

	private static LlmService Service(LlmModel model, DetectedProtocol protocol, ModelAvailability availability)
	{
		return new LlmService(model, protocol, availability, new EndpointFacts(), new List<string> { model.ConfigId }, (id, effort, summaries, retain, maxImages) => { });
	}

	// More failures than the retry limits allow. A seeded model waits through them, and an unseeded one gives up so
	// it can fall back. The backoffs are skipped, or this would take minutes.
	private static async Task WaitsOutFailuresAsync(TestContext ctx, FakeProvider server, CancellationToken ct)
	{
		async Task<ProtocolCallOutcome> RunAsync(long? seed)
		{
			ModelAvailability    availability = new ModelAvailability();
			LlmModel             model        = new LlmModel("m", server.ChatEndpoint, "k", new List<JsonObject>(), new List<JsonObject>(), new ModelConfig { Id = "m", Name = "m", ContextWindow = 200000, MaxOutputTokens = 4096, Seed = seed });
			TestCaptureTransport transport    = new TestCaptureTransport();
			Session              session      = NewSession(Guid.NewGuid().ToString("N"), transport);
			session.AddUserMessage("hello");

			using CancellationTokenSource done = CancellationTokenSource.CreateLinkedTokenSource(ct);
			Task skipBackoffs                  = Task.Run(async () =>
			{
				while (!done.IsCancellationRequested)
				{
					availability.AvailableAt = DateTimeOffset.UtcNow.AddSeconds(-1);
					await Task.Delay(10);
				}
			});
			ProtocolResult result = await Service(model, DetectedProtocol.ChatCompletions, availability).RunToCompletionAsync(session, Array.Empty<Tool>(), null, 0, 0, false, transport, ct);
			done.Cancel();
			await skipBackoffs;
			return result.Outcome;
		}

		server.Reset();
		for (int i = 0; i < 12; i++)
		{
			server.Enqueue(FakeReply.Error(429, "{\"error\":{\"message\":\"slow down\"}}"));
		}

		for (int i = 0; i < 7; i++)
		{
			server.Enqueue(FakeReply.Error(500, "{\"error\":{\"message\":\"boom\"}}"));
		}

		server.Enqueue(FakeReply.Say("still here"));
		ctx.AssertEqual(ProtocolCallOutcome.Success, await RunAsync(7), "Seeded run: a seeded model waits through rate limits and server errors");

		server.Reset();
		for (int i = 0; i < 7; i++)
		{
			server.Enqueue(FakeReply.Error(500, "{\"error\":{\"message\":\"boom\"}}"));
		}

		ctx.Assert(await RunAsync(null) != ProtocolCallOutcome.Success, "Unseeded run: the same errors end the call");
	}

	private static List<string> ToolNames(JsonNode body)
	{
		List<string> names = new List<string>();
		JsonArray?   tools = body["tools"] as JsonArray;
		if (tools != null)
		{
			foreach (JsonNode? tool in tools)
			{
				names.Add(tool?["function"]?["name"]?.GetValue<string>() ?? string.Empty);
			}
		}
		return names;
	}

	private static bool SentContains(TestCaptureTransport transport, string text)
	{
		bool found = false;
		foreach ((FrameType _, string sent) in transport.Snapshot())
		{
			found = found || sent.Contains(text, StringComparison.Ordinal);
		}

		return found;
	}

	private static bool AnyRequestContains(FakeProvider server, string text)
	{
		return AnyRequestContains(server, text, 0);
	}

	private static bool AnyRequestContains(FakeProvider server, string text, int from)
	{
		bool              found    = false;
		List<FakeRequest> requests = server.Requests();
		for (int i = from; i < requests.Count; i++)
		{
			found = found || requests[i].Body.ToJsonString().Contains(text, StringComparison.Ordinal);
		}

		return found;
	}

	private static JsonNode? LastRequestContaining(FakeProvider server, string text)
	{
		JsonNode? last = null;
		foreach (FakeRequest request in server.Requests())
		{
			if (request.Body.ToJsonString().Contains(text, StringComparison.Ordinal))
			{
				last = request.Body;
			}
		}
		return last;
	}

	private static int AssistantCount(Session session)
	{
		int count = 0;
		foreach (CanonicalMessage message in session.Data.Messages)
		{
			if (message is AssistantMessage)
			{
				count++;
			}
		}
		return count;
	}

	// Anthropic and OpenAI drop a cached prompt whose tools changed at all, so a session's tools are the same on
	// every turn: what a state rules out (a work loop not running, a spent budget, a reply already given) is
	// refused when called, never taken off the list.
	private static async Task TestToolListIsSteadyAsync(TestContext ctx, CancellationToken ct)
	{
		using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
		TestCaptureTransport transport         = new TestCaptureTransport();
		RoleService          roles             = new RoleService(Environment.CurrentDirectory);
		AgentOrchestrator    orchestrator      = new AgentOrchestrator(new LlmRegistry(), roles, new SettingsService(), transport, lifetime, true);
		SettingsService      settings          = new SettingsService();
		LlmRegistry          registry          = new LlmRegistry();
		Type[]               types             = new Type[] { typeof(Role), typeof(bool), typeof(SettingsService), typeof(LlmRegistry), typeof(RoleService), typeof(ISessionOrchestrator) };

		// The orchestrator's stop_work is there whether or not a work loop is running.
		Role           lead     = roles.GetRole("Default")!;
		Session        root     = NewSession(Guid.NewGuid().ToString("N"), transport);
		SessionHandler rootLoop = new SessionHandler(root);
		Tool[]         idle     = (Tool[])Reflect.Instance(rootLoop, "BuildTools", types, new object[] { lead, false, settings, registry, roles, orchestrator })!;
		root.BeginWork();
		Tool[] working = (Tool[])Reflect.Instance(rootLoop, "BuildTools", types, new object[] { lead, false, settings, registry, roles, orchestrator })!;
		ctx.AssertEqual(Names(idle), Names(working), "SteadyTools: starting a work loop changes no tool");
		ctx.Assert(Names(idle).Contains("stop_work", StringComparison.Ordinal) && !Names(idle).Contains("task_complete", StringComparison.Ordinal), $"SteadyTools: stop_work is always offered, and a root session has no terminator ({Names(idle)})");
		root.EndWork();
		ToolResult noLoop = await Find(idle, "stop_work").Handler(new JsonObject { ["summary"] = "done" }, "s1", ct, transport, root.Id, 100);
		ctx.Assert(noLoop.ExitCode != 0 && noLoop.StdErr.Contains("no work loop is running", StringComparison.Ordinal), $"SteadyTools: stop_work with no loop running says so ({noLoop.StdErr})");

		// stop_work refuses while subagents work, loop or no loop, and lists them. A round of nothing but refused wait
		// calls ends the turn, so the report wakes the orchestrator instead of the model calling again.
		root.OpenMailbox("d_1", "Developer final_integration");
		root.OpenTask("t_1", "Task bench_sweep");
		root.BeginWork();
		ToolResult stillWorking = await Find(idle, "stop_work").Handler(new JsonObject { ["summary"] = "done" }, "s2", ct, transport, root.Id, 100);
		ctx.Assert(stillWorking.ExitCode != 0 && stillWorking.StdErr.Contains("still working: Developer final_integration, Task bench_sweep.", StringComparison.Ordinal), $"WaitCalls: stop_work lists every subagent still working ({stillWorking.StdErr})");
		ctx.Assert(root.WorkInProgress, "WaitCalls: and the refused stop_work leaves the loop running");
		root.EndWork();
		root.FillTask("t_1", true, "swept", 2);
		root.TakeTasks();
		Type[]              turnTypes   = new Type[] { typeof(Role), typeof(bool), typeof(bool), typeof(ProtocolCallPayload) };
		ProtocolCallPayload refusedWait = WaitRound("stop_work", stillWorking);
		ProtocolCallPayload realWork    = WaitRound("ls", new ToolResult("s3", "a.txt", string.Empty, 0, 1));
		ctx.Assert((bool)Reflect.Instance(rootLoop, "TurnComplete", turnTypes, new object[] { lead, false, true, refusedWait })!, "WaitCalls: a round of only refused wait calls ends the turn while the delegate works");
		ctx.Assert(!(bool)Reflect.Instance(rootLoop, "TurnComplete", turnTypes, new object[] { lead, false, true, realWork })!, "WaitCalls: a round with real work goes on");
		root.FillMailbox("d_1", true, "report", 3);
		ctx.Assert(!(bool)Reflect.Instance(rootLoop, "TurnComplete", turnTypes, new object[] { lead, false, true, refusedWait })!, "WaitCalls: once the report is in, the round goes on so the model can collect it");
		root.TakeMail();

		// A Developer subagent keeps every tool through its wind-down and after it has reported.
		Role           developer = roles.GetRole("Developer")!;
		BeastSession   data      = new BeastSession(Guid.NewGuid().ToString("N"), "dev", kModelId, "Developer", "task_complete", new List<CanonicalMessage>(), null, 0m, 0, 0, 0, true);
		Session        child     = new Session(data, "You are a test driver.", transport, true);
		SessionHandler childLoop = new SessionHandler(child);
		Tool[]         owing     = (Tool[])Reflect.Instance(childLoop, "BuildTools", types, new object[] { developer, false, settings, registry, roles, orchestrator })!;
		Tool[]         spent     = (Tool[])Reflect.Instance(childLoop, "BuildTools", types, new object[] { developer, true,  settings, registry, roles, orchestrator })!;
		ctx.AssertEqual(Names(owing), Names(spent), "SteadyTools: a spent budget takes no tool away");
		ToolResult refused = await Find(spent, "bash").Handler(new JsonObject { ["command"] = "echo hi" }, "b1", ct, transport, child.Id, 100);
		ctx.Assert(refused.ExitCode != 0 && refused.StdErr.Contains("only call left is task_complete", StringComparison.Ordinal), $"SteadyTools: past the budget a work tool names the terminator instead of running ({refused.StdErr})");

		child.ClearReplyObligation();
		Tool[] reported = (Tool[])Reflect.Instance(childLoop, "BuildTools", types, new object[] { developer, false, settings, registry, roles, orchestrator })!;
		ctx.AssertEqual(Names(owing), Names(reported), "SteadyTools: reporting back takes no tool away either");
		ToolResult again = await Find(reported, "task_complete").Handler(new JsonObject { ["results_of_review_work"] = "x", ["success"] = true }, "t1", ct, transport, child.Id, 100);
		ctx.Assert(again.ExitCode != 0 && again.StdErr.Contains("already delivered your results", StringComparison.Ordinal), $"SteadyTools: a terminator called after the reply says so ({again.StdErr})");

		// Work handed out and not yet collected holds the terminator back, checked when it is called.
		BeastSession   waitingData = new BeastSession(Guid.NewGuid().ToString("N"), "dev2", kModelId, "Developer", "task_complete", new List<CanonicalMessage>(), null, 0m, 0, 0, 0, true);
		Session        waiting     = new Session(waitingData, "You are a test driver.", transport, true);
		SessionHandler waitingLoop = new SessionHandler(waiting);
		Tool[]         held        = (Tool[])Reflect.Instance(waitingLoop, "BuildTools", types, new object[] { developer, false, settings, registry, roles, orchestrator })!;
		ctx.AssertEqual(Names(owing), Names(held), "Mailbox: no tool changes while work is out");
		waiting.OpenMailbox("r_1", "Reviewer check_it");
		JsonObject finish = new JsonObject { ["results_of_review_work"] = "x", ["summary"] = "s", ["success"] = true };
		ToolResult early  = await Find(held, "task_complete").Handler(finish, "t2", ct, transport, waiting.Id, 100);
		ctx.Assert(early.ExitCode != 0 && early.StdErr.Contains("Reviewer check_it is still working", StringComparison.Ordinal), $"Mailbox: the terminator waits for the review ({early.StdErr})");
		waiting.FillMailbox("r_1", true, "approved", 5);
		ToolResult unread = await Find(held, "task_complete").Handler(finish, "t3", ct, transport, waiting.Id, 100);
		ctx.Assert(unread.ExitCode != 0 && unread.StdErr.Contains("Call collect_report first", StringComparison.Ordinal), $"Mailbox: and for the verdict to be read ({unread.StdErr})");
		ToolResult collected = await Find(held, "collect_report").Handler(new JsonObject(), "c1", ct, transport, waiting.Id, 100);
		ctx.AssertEqual("approved", collected.StdOut, "Mailbox: collect_report hands over the verdict as given");
		ToolResult done = await Find(held, "task_complete").Handler(finish, "t4", ct, transport, waiting.Id, 100);
		ctx.Assert(done.ExitCode == 0, $"Mailbox: once read, the terminator runs ({done.StdErr})");
		ToolResult nothing = await Find(held, "collect_report").Handler(new JsonObject(), "c2", ct, transport, waiting.Id, 100);
		ctx.Assert(nothing.ExitCode != 0 && nothing.StdErr.Contains("no report is waiting", StringComparison.Ordinal), $"Mailbox: an empty mailbox says so ({nothing.StdErr})");
		ToolResult idleContinue = await Find(held, "continue_work").Handler(new JsonObject(), "w1", ct, transport, waiting.Id, 100);
		ctx.Assert(idleContinue.ExitCode != 0 && idleContinue.StdErr.Contains("nothing to continue", StringComparison.Ordinal), $"Mailbox: continue_work with no work out says so ({idleContinue.StdErr})");
	}

	// start_task: only with a task role, only for a top-level session; the task's terminator fills its own slot beside the
	// mailbox, the caller is told, the client gets a task-report frame, and collect_tasks hands over every finished report.
	private static async Task TestTasksAsync(TestContext ctx, FakeProvider server, CancellationToken ct)
	{
		server.Reset();
		ModelConfig                  config   = new ModelConfig { Id = kModelId, Name = "Fake Pausable", ContextWindow = 200000, MaxOutputTokens = 4096 };
		LlmModel                     model    = new LlmModel(kModelId, server.ChatEndpoint, "fake-key", new List<JsonObject>(), new List<JsonObject>(), config);
		LlmRegistry                  registry = new LlmRegistry();
		Dictionary<string, LlmModel> models   = new Dictionary<string, LlmModel>(StringComparer.OrdinalIgnoreCase);
		models[kModelId]                      = model;
		registry.RestoreModels(models);

		RoleService plain        = new RoleService(Environment.CurrentDirectory);
		RoleService roles        = new RoleService(Environment.CurrentDirectory, string.Empty, string.Empty, "Developer");
		roles.Roles["Developer"] = roles.Roles["Developer"].WithModels(new List<string> { kModelId });
		ctx.Assert(!plain.GetRole("Default")!.Tools.Contains("start_task"), "Tasks: no task role offers no tasks");
		ctx.Assert(roles.GetRole("Default")!.Tools.Contains("start_task") && roles.GetRole("Default")!.Tools.Contains("collect_tasks"), "Tasks: a task role adds start_task and collect_tasks");

		using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
		TestCaptureTransport transport         = new TestCaptureTransport();
		AgentOrchestrator    orchestrator      = new AgentOrchestrator(registry, roles, new SettingsService(), transport, lifetime, true);
		SettingsService      settings          = new SettingsService();
		Type[]               types             = new Type[] { typeof(Role), typeof(bool), typeof(SettingsService), typeof(LlmRegistry), typeof(RoleService), typeof(ISessionOrchestrator) };
		Session              parent            = NewSession(Guid.NewGuid().ToString("N"), transport);
		orchestrator.RegisterSession(parent);
		Tool[] top = (Tool[])Reflect.Instance(new SessionHandler(parent), "BuildTools", types, new object[] { roles.GetRole("Default")!, false, settings, registry, roles, orchestrator })!;
		ctx.Assert(Names(top).Contains("start_task", StringComparison.Ordinal), $"Tasks: a top-level session gets start_task ({Names(top)})");
		BeastSession subData = new BeastSession(Guid.NewGuid().ToString("N"), "dev", kModelId, "Developer", "task_complete", new List<CanonicalMessage>(), null, 0m, 0, 0, 0, true);
		Tool[]       sub     = (Tool[])Reflect.Instance(new SessionHandler(new Session(subData, "x", transport, true)), "BuildTools", types, new object[] { roles.GetRole("Developer")!, false, settings, registry, roles, orchestrator })!;
		ctx.Assert(!Names(sub).Contains("start_task", StringComparison.Ordinal), "Tasks: a subagent does not start tasks");
		Tool[] plainSub = (Tool[])Reflect.Instance(new SessionHandler(new Session(subData, "x", transport, true)), "BuildTools", types, new object[] { plain.GetRole("Developer")!, false, settings, registry, plain, orchestrator })!;
		ctx.Assert(Find(sub, "task_complete").Definition.Function.Parameters!.ToJsonString().Contains("attention", StringComparison.Ordinal)
			&& !Find(plainSub, "task_complete").Definition.Function.Parameters!.ToJsonString().Contains("attention", StringComparison.Ordinal), "Tasks: task_complete takes attention only where tasks run");

		ToolResult early = await Find(top, "collect_tasks").Handler(new JsonObject(), "c0", ct, transport, parent.Id, 100);
		ctx.Assert(early.ExitCode != 0 && early.StdErr.Contains("no task reports are waiting", StringComparison.Ordinal), $"Tasks: nothing to collect says so ({early.StdErr})");

		// A mailbox already open does not block a task.
		parent.OpenMailbox("other_1", "Developer other");
		server.Enqueue(FakeReply.Say("counted"));
		server.Enqueue(FakeReply.Call("t1", "task_complete", "{\"results_of_review_work\":\"thumb.png written\",\"summary\":\"Made the thumbnail.\",\"success\":true,\"attention\":\"look\"}"));
		ToolResult started = await Find(top, "start_task").Handler(new JsonObject { ["name"] = "Making a thumbnail", ["prompt"] = "Make thumb.png." }, "s1", ct, transport, parent.Id, 100);
		ctx.Assert(started.ExitCode == 0 && started.StdOut.Contains("Making a thumbnail", StringComparison.Ordinal), $"Tasks: start_task returns at once with the task's name ({started.StdOut}{started.StdErr})");
		ctx.Assert(parent.Tasks.Count == 1 && !parent.Tasks[0].Delivered, "Tasks: the task has its own slot beside the mailbox");

		string notice = Session.TaskNotice("Making a thumbnail");
		ctx.Assert(await WaitForAsync(() => parent.HasUserText(notice), ct), "Tasks: the caller is told when the task finishes");
		ctx.Assert(parent.MailboxWaiting, "Tasks: and the mailbox is left alone");
		bool reported = false;
		foreach ((FrameType type, string text) in transport.Snapshot())
		{
			reported = reported || (type == FrameType.Config && text.Contains("\"task-report\"", StringComparison.Ordinal) && text.Contains("\"headline\":\"Made the thumbnail.\"", StringComparison.Ordinal) && text.Contains("\"attention\":\"look\"", StringComparison.Ordinal));
		}
		ctx.Assert(reported, "Tasks: the client gets a task-report frame with the summary line as headline");

		parent.OpenTask("busy_1", "Still going");
		ToolResult collected = await Find(top, "collect_tasks").Handler(new JsonObject(), "c1", ct, transport, parent.Id, 100);
		ctx.Assert(collected.ExitCode == 0 && collected.StdOut.Contains("thumb.png written", StringComparison.Ordinal) && collected.StdOut.Contains("Still working: Still going.", StringComparison.Ordinal),
			$"Tasks: collect_tasks hands over the finished report and names those still working ({collected.StdOut})");
		ctx.Assert(parent.Tasks.Count == 1 && parent.Tasks[0].ChildId == "busy_1", "Tasks: and empties only the slots it read");

		// Compaction moves a task's slot to its successor; the slots are kept in the session's file.
		ctx.Assert(parent.RetargetTask("busy_1", "busy_2") && parent.Tasks[0].ChildId == "busy_2", "Tasks: a compacted task's successor owes the report");
		BeastSession saved = new BeastSession("t_1", "t", kModelId, "r", string.Empty, new List<CanonicalMessage>(), null, 0m, 0, 0, 0, true);
		saved.Tasks        = new List<Mailbox> { new Mailbox("t_1_1", "A", false, false, string.Empty, 0) };
		BeastSession? back = System.Text.Json.JsonSerializer.Deserialize(System.Text.Json.JsonSerializer.Serialize(saved, BeastJson.Persist.BeastSession), BeastJson.Persist.BeastSession);
		ctx.Assert(back?.Tasks != null && back.Tasks.Count == 1 && back.Tasks[0].ChildId == "t_1_1", "Tasks: kept in the session's file");

		// /stop-task ends a task for good: it owes nothing more, and its parent gets a failed report.
		Session stopping = new Session(new BeastSession($"{parent.Id}_9", "Long job", kModelId, "Developer", "task_complete", new List<CanonicalMessage>(), null, 0m, 0, 0, 0, true), "You are a test driver.", transport, true);
		orchestrator.RegisterSession(stopping);
		parent.OpenTask(stopping.Id, "Long job");
		Reflect.Instance(orchestrator, "StopTask", new Type[] { typeof(string) }, new object[] { stopping.Id });
		bool stoppedReport = false;
		foreach (Mailbox task in parent.Tasks)
		{
			stoppedReport = stoppedReport || (task.ChildId == stopping.Id && task.Delivered && !task.Success && task.Report.Contains("The user stopped", StringComparison.Ordinal));
		}
		ctx.Assert(stoppedReport && !stopping.OwesReply, "Tasks: /stop-task files a failed report and ends the task's obligation");
		Reflect.Instance(orchestrator, "StopTask", new Type[] { typeof(string) }, new object[] { stopping.Id });
		ctx.Assert(parent.HasUserText(Session.TaskNotice("Long job")), "Tasks: the parent is told the stopped task finished");

		// A client task runs under the newest root, which is not told; only the client gets its report.
		Session root = NewSession(SessionService.AllocateRootId(), transport);
		orchestrator.RegisterSession(root);
		(bool bad, string _) = orchestrator.StartClientTask("Updating menus", "");
		ctx.Assert(!bad, "Tasks: a client task with no request is refused");
		server.Enqueue(FakeReply.Say("counted"));
		server.Enqueue(FakeReply.Call("m1", "task_complete", "{\"results_of_review_work\":\"menus written\",\"summary\":\"Added two operations.\",\"success\":true}"));
		(bool clientOk, string clientName) = orchestrator.StartClientTask("Updating menus", "Refresh the operations files.");
		ctx.Assert(clientOk && clientName == "Updating menus", $"Tasks: a client task starts under the newest root ({clientName})");
		bool clientReported = await WaitForAsync(() =>
		{
			bool seen = false;
			foreach ((FrameType type, string text) in transport.Snapshot())
			{
				seen = seen || (type == FrameType.Config && text.Contains("\"headline\":\"Added two operations.\"", StringComparison.Ordinal));
			}
			return seen;
		}, ct);
		ctx.Assert(clientReported, "Tasks: the client gets the client task's report");
		ctx.Assert(root.Tasks.Count == 0 && !root.HasUserText(Session.TaskNotice("Updating menus")), "Tasks: and the root's conversation is not told");

		// A restart fails a task that did not come back.
		Reflect.Instance(orchestrator, "ResumeMailboxes", new Type[0], new object[0]);
		ctx.Assert(await WaitForAsync(() => parent.HasUserText(Session.TaskNotice("Still going")), ct), "Restart: a task that is gone is reported failed");
		lifetime.Cancel();
	}

	// RunTotals over a delegate the real orchestrator runs against the fake provider.
	private static async Task TestRunTotalsAsync(TestContext ctx, FakeProvider server, CancellationToken ct)
	{
		server.Reset();
		ModelConfig                  config   = new ModelConfig { Id = kModelId, Name = "Fake Pausable", ContextWindow = 200000, MaxOutputTokens = 4096 };
		LlmModel                     model    = new LlmModel(kModelId, server.ChatEndpoint, "fake-key", new List<JsonObject>(), new List<JsonObject>(), config);
		LlmRegistry                  registry = new LlmRegistry();
		Dictionary<string, LlmModel> models   = new Dictionary<string, LlmModel>(StringComparer.OrdinalIgnoreCase);
		models[kModelId]                      = model;
		registry.RestoreModels(models);

		RoleService roles        = new RoleService(Environment.CurrentDirectory);
		roles.Roles["Developer"] = roles.Roles["Developer"].WithModels(new List<string> { kModelId });

		using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
		TestCaptureTransport transport         = new TestCaptureTransport();
		AgentOrchestrator    orchestrator      = new AgentOrchestrator(registry, roles, new SettingsService(), transport, lifetime, true);
		Session              parent            = NewSession(Guid.NewGuid().ToString("N"), transport);
		orchestrator.RegisterSession(parent);

		// The fake reports 10 output tokens a reply. The size count is not a reply. The empty turn and the call with no folder are discarded.
		long tokens = RunTotals.OutputTokens;
		long calls  = RunTotals.ToolCalls;
		server.Enqueue(FakeReply.Say("counted"));
		server.Enqueue(FakeReply.Turn("only thinking", string.Empty, new List<(string Id, string Name, string Args)>()));
		server.Enqueue(FakeReply.Call("t0", "ls", "{}"));
		server.Enqueue(FakeReply.Turn(string.Empty, string.Empty, new List<(string Id, string Name, string Args)> { ("t1", "ls", "{\"folder\":\".\"}"), ("t2", "no_such_tool", "{}") }));
		server.Enqueue(FakeReply.Call("t3", "task_complete", "{\"results_of_review_work\":\"all done\",\"summary\":\"Done.\",\"success\":true}"));
		orchestrator.StartDelegate(parent, "Developer", "totals", "Look around.", 0);
		ctx.Assert(await WaitForAsync(() => parent.Mailbox != null && parent.Mailbox.Delivered, ct), "RunTotals: the delegate reports");
		ctx.AssertEqual(40L, RunTotals.OutputTokens - tokens, "RunTotals: a delegate's output counts, discarded replies included");
		ctx.AssertEqual( 3L,     RunTotals.ToolCalls - calls, "RunTotals: every call that ran counts, the failed one and the terminator included");
		lifetime.Cancel();
	}

	// assign_work returns at once; the delegate's terminator fills the caller's mailbox and the caller is told
	// to collect it. One piece of work at a time. Pause and resume walk the whole tree. Through the real
	// orchestrator against the fake provider.
	private static async Task TestMailboxAsync(TestContext ctx, FakeProvider server, CancellationToken ct)
	{
		server.Reset();
		ModelConfig                  config   = new ModelConfig { Id = kModelId, Name = "Fake Pausable", ContextWindow = 200000, MaxOutputTokens = 4096 };
		LlmModel                     model    = new LlmModel(kModelId, server.ChatEndpoint, "fake-key", new List<JsonObject>(), new List<JsonObject>(), config);
		LlmRegistry                  registry = new LlmRegistry();
		Dictionary<string, LlmModel> models   = new Dictionary<string, LlmModel>(StringComparer.OrdinalIgnoreCase);
		models[kModelId]                      = model;
		registry.RestoreModels(models);

		RoleService roles        = new RoleService(Environment.CurrentDirectory);
		roles.Roles["Developer"] = roles.Roles["Developer"].WithModels(new List<string> { kModelId });

		using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
		TestCaptureTransport transport         = new TestCaptureTransport();
		AgentOrchestrator    orchestrator      = new AgentOrchestrator(registry, roles, new SettingsService(), transport, lifetime, true);
		Session              parent            = NewSession(Guid.NewGuid().ToString("N"), transport);
		orchestrator.RegisterSession(parent);

		server.Enqueue(FakeReply.Say("counted"));
		server.Enqueue(FakeReply.Call("d1", "task_complete", "{\"results_of_review_work\":\"all done\",\"summary\":\"Done.\",\"success\":true}"));
		(bool ok, string name) = orchestrator.StartDelegate(parent, "Developer", "gemm_bench", "Build the bench.", 0);
		ctx.Assert(ok && name == "Developer gemm_bench", $"Mailbox: assign returns at once with the agent's name ({name})");
		ctx.Assert(parent.MailboxWaiting, "Mailbox: and the caller waits on it");
		bool shownWorking = false;
		foreach ((FrameType type, string text) in transport.Snapshot())
		{
			shownWorking = shownWorking || (type == FrameType.Activity && text == $"{SessionActivity.Waiting} 1");
		}
		ctx.Assert(shownWorking, "Mailbox: the delegate counts as a process of the caller's, which shows as waiting on it");

		(bool second, string refusal) = orchestrator.StartDelegate(parent, "Developer", "other", "Another.", 0);
		ctx.Assert(!second && refusal.Contains("only one piece of work can be out at a time", StringComparison.Ordinal), $"Mailbox: a second assignment is refused while one is out ({refusal})");

		string notice = Session.MailNotice("Developer gemm_bench");
		ctx.Assert(await WaitForAsync(() => parent.Mailbox != null && parent.Mailbox.Delivered, ct), "Mailbox: the delegate's terminator fills it");
		ctx.Assert(                        await WaitForAsync(() => parent.HasUserText(notice), ct), "Mailbox: and the caller is told to collect it");
		Mailbox? mail = parent.TakeMail();
		ctx.Assert(mail != null && mail.Success && mail.Report.Contains("all done", StringComparison.Ordinal), $"Mailbox: the report is the delegate's, as given ({mail?.Report})");

		// The whole tree pauses from the orchestrator down, leaving finished sessions alone, and resumes.
		string  rootId = SessionService.AllocateRootId();
		Session root   = NewSession(rootId, transport);
		Session owing  = new Session(new BeastSession($"{rootId}_1", "Developer owing", kModelId, kRoleName, "task_complete", new List<CanonicalMessage>(), null, 0m, 0, 0, 0, true), "You are a test driver.", transport, true);
		Session idle   = NewSession($"{rootId}_2", transport);
		orchestrator.RegisterSession(root);
		orchestrator.RegisterSession(owing);
		orchestrator.RegisterSession(idle);
		root.OpenMailbox(owing.Id, owing.DisplayName);
		Reflect.Instance(orchestrator, "PauseTree", new Type[0], new object[0]);
		ctx.Assert(root.Paused && owing.Paused, "Tree: pause reaches the orchestrator and the delegate working for it");
		ctx.Assert(               !idle.Paused, "Tree: and leaves an idle finished session alone");
		Reflect.Instance(orchestrator, "ResumeTree", new Type[0], new object[0]);
		ctx.Assert(!root.Paused && !owing.Paused, "Tree: resume lets everything go");
		ctx.Assert(await WaitForAsync(() => owing.HasUserText(Nudges.ContinueTask("task_complete")), ct), "Tree: and sets a stopped delegate working again");

		// A restart announces a report nobody was told about, and fails work whose delegate did not come back.
		Session told = NewSession(Guid.NewGuid().ToString("N"), transport);
		Session lost = NewSession(Guid.NewGuid().ToString("N"), transport);
		orchestrator.RegisterSession(told);
		orchestrator.RegisterSession(lost);
		told.OpenMailbox("gone_1", "Developer a");
		told.FillMailbox("gone_1", true, "report", 3);
		lost.OpenMailbox("gone_2", "Developer b");
		Reflect.Instance(orchestrator, "ResumeMailboxes", new Type[0], new object[0]);
		ctx.Assert(told.HasUserText(Session.MailNotice("Developer a")), "Restart: a delivered report is announced");
		ctx.Assert(lost.Mailbox != null && lost.Mailbox.Delivered && !lost.Mailbox.Success && lost.Mailbox.Report.Contains("did not come back", StringComparison.Ordinal), $"Restart: a delegate that is gone fails its mailbox ({lost.Mailbox?.Report})");

		// The mailbox and the compaction count are kept in the session's file.
		BeastSession saved = new BeastSession("m_1", "m", kModelId, "r", string.Empty, new List<CanonicalMessage>(), null, 0m, 0, 0, 0, true);
		saved.Mailbox      = new Mailbox("m_1_2", "Developer x", true, false, "broke", 4);
		saved.Compactions  = 3;
		BeastSession? back = System.Text.Json.JsonSerializer.Deserialize(System.Text.Json.JsonSerializer.Serialize(saved, BeastJson.Persist.BeastSession), BeastJson.Persist.BeastSession);
		ctx.Assert(back?.Mailbox != null && back.Mailbox.ChildId == "m_1_2" && back.Mailbox.Delivered && back.Mailbox.Report == "broke" && back.Mailbox.Tokens == 4, "Mailbox: kept in the session's file");
		ctx.AssertEqual(3, back?.Compactions ?? -1, "Compaction: the count is kept in the session's file");

		// Names: the live conversation is plain, the one left behind numbered; old numbered names carry on.
		ctx.AssertEqual("(01) Developer x", Session.CompactedName("Developer x", 1), "Compaction: the session left behind takes the number");
		(string plain, int number) = Session.SplitCompactionNumber("(02) Developer x");
		ctx.Assert(plain == "Developer x" && number == 2, $"Compaction: an old numbered name splits into its name and number ({plain}, {number})");
		ctx.AssertEqual("gemm_bench_v2", AgentOrchestrator.SnakeName("  GEMM bench, v2! "), "Names: made snake_case");

		lifetime.Cancel();
	}

	private static string Names(Tool[] tools)
	{
		List<string> names = new List<string>();
		foreach (Tool tool in tools)
		{
			names.Add(tool.Definition.Function.Name);
		}
		return string.Join(",", names);
	}

	// One round of one tool call and its result.
	private static ProtocolCallPayload WaitRound(string toolName, ToolResult result)
	{
		List<SemanticToolCall> calls = new List<SemanticToolCall> { new SemanticToolCall { Id = result.Id, Name = toolName, ArgumentsJson = "{}" } };
		return new ProtocolCallPayload(string.Empty, string.Empty, calls, new List<ToolResult> { result }, "tool_calls", new TokenUsageInfo(), 0m);
	}

	private static Tool Find(Tool[] tools, string name)
	{
		Tool? found = null;
		foreach (Tool tool in tools)
		{
			if (found == null && tool.Definition.Function.Name == name)
			{
				found = tool;
			}
		}
		return found!;
	}

	private static Session NewSession(string id, ITransportServer transport)
	{
		BeastSession data = new BeastSession(id, id, kModelId, kRoleName, string.Empty, new List<CanonicalMessage>(), null, 0m, 0, 0, 0, true);
		return new Session(data, "You are a test driver.", transport, false);
	}

	private static async Task<bool> WaitForAsync(Func<bool> condition, CancellationToken ct)
	{
		bool met = condition();
		for (int i = 0; i < 200 && !met; i++)
		{
			await Task.Delay(50, ct);
			met = condition();
		}
		return met;
	}

	// /pop N takes back the last N user messages and what followed; the text sent after it goes on from there.
	private static async Task TestPopAsync(TestContext ctx, FakeProvider server, CancellationToken ct)
	{
		await using Rig rig = await Rig.StartAsync(server, ct);
		server.Enqueue(FakeReply.Say("counted"));
		server.Enqueue(FakeReply.Say("one"));
		rig.Session.Deliver(rig.Session.Id, "first");
		ctx.Assert(await WaitForAsync(() => AssistantCount(rig.Session) == 1, ct), "Pop: the first message is answered");
		server.Enqueue(FakeReply.Say("two"));
		rig.Session.Deliver(rig.Session.Id, "second");
		ctx.Assert(await WaitForAsync(() => AssistantCount(rig.Session) == 2, ct), "Pop: the second message is answered");

		server.Enqueue(FakeReply.Say("edited answer"));
		rig.Session.Deliver(rig.Session.Id, "/pop 1");
		rig.Session.Deliver(rig.Session.Id, "second, edited");
		ctx.Assert(await WaitForAsync(() => LastIs<AssistantMessage>(rig.Session) && UserTexts(rig.Session) == "first|second, edited", ct),
			$"Pop: the edited message replaces the popped one ({UserTexts(rig.Session)})");
		ctx.AssertEqual(2, AssistantCount(rig.Session), "Pop: the popped answer is gone");

		int before = rig.Session.Data.Messages.Count;
		rig.Session.Deliver(rig.Session.Id, "/pop 3");
		ctx.Assert(await WaitForAsync(() => HasFrame(rig.Transport, FrameType.Error, "/pop 3"), ct), "Pop: more than the chat holds is refused");
		ctx.AssertEqual(before, rig.Session.Data.Messages.Count, "Pop: and removes nothing");
	}

	private static string UserTexts(Session session)
	{
		List<string> texts = new List<string>();
		foreach (CanonicalMessage message in session.Data.Messages)
		{
			if (message is UserMessage user)
			{
				texts.Add(user.Text);
			}
		}

		return string.Join("|", texts);
	}

	private static bool HasFrame(TestCaptureTransport transport, FrameType wanted, string needle)
	{
		bool seen = false;
		foreach ((FrameType type, string text) in transport.Snapshot())
		{
			if (type == wanted && text.Contains(needle, StringComparison.Ordinal))
			{
				seen = true;
			}
		}

		return seen;
	}

	private static bool LastIs<T>(Session session)
	{
		List<CanonicalMessage> messages = session.Data.Messages;
		return messages.Count > 0 && messages[messages.Count - 1] is T;
	}

	private static bool HasStatus(TestCaptureTransport transport, string needle)
	{
		bool seen = false;
		foreach ((FrameType type, string text) in transport.Snapshot())
		{
			if (type == FrameType.Status && text.Contains(needle, StringComparison.Ordinal))
			{
				seen = true;
			}
		}
		return seen;
	}

	// A real handler driving one session against the fake provider, with a role that may call ls.
	private sealed class Rig : IAsyncDisposable
	{
		public Session              Session   { get; }
		public TestCaptureTransport Transport { get; }
		public LlmModel             Service   { get; }

		private readonly CancellationTokenSource _cts;
		private readonly Task                    _run;

		private Rig(Session session, TestCaptureTransport transport, LlmModel service, CancellationTokenSource cts, Task run)
		{
			Session   = session;
			Transport = transport;
			Service   = service;
			_cts      = cts;
			_run      = run;
		}

		public static Task<Rig> StartAsync(FakeProvider server, CancellationToken ct)
		{
			server.Reset();

			ModelConfig config = new ModelConfig { Id = kModelId, Name = "Fake Pausable", ContextWindow = 200000, MaxOutputTokens = 4096 };
			LlmModel    model  = new LlmModel(kModelId, server.ChatEndpoint, "fake-key", new List<JsonObject>(), new List<JsonObject>(), config);

			LlmRegistry                  registry = new LlmRegistry();
			Dictionary<string, LlmModel> models   = new Dictionary<string, LlmModel>(StringComparer.OrdinalIgnoreCase);
			models[kModelId]                      = model;
			registry.RestoreModels(models);
			RoleService roleService      = new RoleService(Environment.CurrentDirectory);
			roleService.Roles[kRoleName] = new Role(kRoleName, "pausable", RoleKind.Agent, new List<string> { kModelId },
				new List<string> { "ls" }, "You are a test driver.", "Summarize.", string.Empty);
			roleService.Roles[ReasoningSummarizer.RoleName] = new Role(ReasoningSummarizer.RoleName, "summarizes", RoleKind.Subagent, new List<string> { kModelId },
				new List<string>(), "Condense this.", string.Empty, string.Empty);

			TestCaptureTransport transport = new TestCaptureTransport();
			Session              session   = NewSession(Guid.NewGuid().ToString("N"), transport);
			session.UpdateModel(model);

			CancellationTokenSource cts     = CancellationTokenSource.CreateLinkedTokenSource(ct);
			SessionHandler          handler = new SessionHandler(session);
			session.TryAttachHandler();
			Task run = handler.RunAsync(registry, roleService, new SettingsService(), transport, new FakeLlmTests.StubOrchestrator(), false, cts.Token);
			return Task.FromResult(new Rig(session, transport, model, cts, run));
		}

		public async ValueTask DisposeAsync()
		{
			_cts.Cancel();
			try
			{
				await _run;
			}
			catch (OperationCanceledException)
			{
			}
			_cts.Dispose();
		}
	}
}