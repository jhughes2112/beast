using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;


// Unit tests for auto-config building blocks: endpoint normalization, lenient catalog entry
// parsing across server families, media attachment persistence, and the multimodal user-message
// wire conversion.
public static class ModelCatalogTests
{
	// A catalog revisit reloads only for news about an enabled model: a gateway that has just proven a
	// model reads images must reach the running session, and a change to an unused model must not.
	private static void TestEnabledModelsChanged(TestContext ctx)
	{
		List<AutoModelConfig> configured = new List<AutoModelConfig>
		{
			new AutoModelConfig { Id = "on", Enabled = true },
			new AutoModelConfig { Id = "off", Enabled = false }
		};
		List<DiscoveredModel> prior = new List<DiscoveredModel>
		{
			new DiscoveredModel { Id = "on", ContextWindow = 1000, Modalities = new List<string> { "text" } },
			new DiscoveredModel { Id = "off", ContextWindow = 1000, Modalities = new List<string> { "text" } }
		};

		ctx.Assert(!ModelCatalog.EnabledModelsChanged(prior, prior, configured), "CatalogChanged: identical catalog is no news");
		ctx.Assert(ModelCatalog.EnabledModelsChanged(null, prior, configured), "CatalogChanged: first catalog this run is news");

		List<DiscoveredModel> gainedImage = new List<DiscoveredModel>
		{
			new DiscoveredModel { Id = "ON", ContextWindow = 1000, Modalities = new List<string> { "text", "image" } },
			new DiscoveredModel { Id = "off", ContextWindow = 1000, Modalities = new List<string> { "text" } }
		};
		ctx.Assert(ModelCatalog.EnabledModelsChanged(prior, gainedImage, configured), "CatalogChanged: an enabled model gaining a modality is news");

		List<DiscoveredModel> reordered = new List<DiscoveredModel>
		{
			new DiscoveredModel { Id = "on", ContextWindow = 1000, Modalities = new List<string> { "image", "text" } }
		};
		ctx.Assert(!ModelCatalog.EnabledModelsChanged(gainedImage, reordered, configured), "CatalogChanged: modality order and id case are not news");

		List<DiscoveredModel> disabledChanged = new List<DiscoveredModel>
		{
			new DiscoveredModel { Id = "on", ContextWindow = 1000, Modalities = new List<string> { "text" } },
			new DiscoveredModel { Id = "off", ContextWindow = 2000, Modalities = new List<string> { "text", "image" } }
		};
		ctx.Assert(!ModelCatalog.EnabledModelsChanged(prior, disabledChanged, configured), "CatalogChanged: a disabled model's change is no news");

		List<DiscoveredModel> gone = new List<DiscoveredModel>
		{
			new DiscoveredModel { Id = "off", ContextWindow = 1000, Modalities = new List<string> { "text" } }
		};
		ctx.Assert(ModelCatalog.EnabledModelsChanged(prior, gone, configured), "CatalogChanged: an enabled model leaving the catalog is news");

		List<DiscoveredModel> bigger = new List<DiscoveredModel>
		{
			new DiscoveredModel { Id = "on", ContextWindow = 2000, Modalities = new List<string> { "text" } }
		};
		ctx.Assert(ModelCatalog.EnabledModelsChanged(prior, bigger, configured), "CatalogChanged: a new context window is news");
	}

	public static void Test(TestContext ctx)
	{
		ctx.Log("  ModelCatalogTests");

		TestNormalizeRequestEndpoint(ctx);
		TestClaudeCodeEndpoint(ctx);
		TestChatGptSubscription(ctx);
		TestAntigravityEndpoint(ctx);
		TestParseEntryShapes(ctx);
		TestEnabledModelsChanged(ctx);
		TestLmStudioEnrichment(ctx);
		TestOllamaEnrichment(ctx);
		TestXaiEnrichment(ctx);
		TestAttachmentRoundTrip(ctx);
		TestChatCompletionsAttachmentParts(ctx);
		TestMediaKinds(ctx);
		TestAnthropicThinkingShapes(ctx);
		TestEffortLevels(ctx);
		TestEffortCatalogShapes(ctx);
		TestPathMarkerStripping(ctx);
		TestUnansweredToolCallRepair(ctx);
		TestAttachmentsSurviveFlush(ctx);
		TestTextAfterMediaMerge(ctx);
		TestRetainReasoning(ctx);
		TestReasoningSummaryRequest(ctx);
		TestEffortDefaultAndRefusal(ctx);
		TestSelectiveMarkerStrip(ctx);
		TestStagedNameTraversal(ctx);
		TestCatalogStore(ctx);
		TestModelDirectory(ctx);
	}

	// A staged name is a bare file name; /attach is user-reachable, so a rooted or ".."-bearing
	// name must never resolve outside the staging folder — DiscardStaged would otherwise DELETE
	// whatever file it escaped to.
	private static void TestStagedNameTraversal(TestContext ctx)
	{
		string staging = MediaIntake.EnsureStagingFolder(AgentState.Root);
		string victim  = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(staging)!, "victim.txt");
		System.IO.File.WriteAllText(victim, "do not delete");
		try
		{
			MediaIntake.DiscardStaged("../victim.txt");
			MediaIntake.DiscardStaged("..\\victim.txt");
			ctx.Assert(System.IO.File.Exists(victim), "Traversal: a ..-name never deletes outside the staging folder");

			MediaIntake.DiscardStaged(victim);
			ctx.Assert(System.IO.File.Exists(victim), "Traversal: a rooted name never deletes outside the staging folder");

			string inside = System.IO.Path.Combine(staging, "legit.txt");
			System.IO.File.WriteAllText(inside, "staged");
			MediaIntake.DiscardStaged("legit.txt");
			ctx.Assert(!System.IO.File.Exists(inside), "Traversal: a bare name inside the folder still discards");
		}
		finally
		{
			if (System.IO.File.Exists(victim))
			{
				System.IO.File.Delete(victim);
			}
		}
	}

	// Plain text merged into a media-bearing user message must fold into the part array, not throw
	// — GetValue<string> on array content killed the session handler when a second line was
	// drained before an assistant reply.
	private static void TestTextAfterMediaMerge(TestContext ctx)
	{
		ProtocolChatCompletions protocol = new ProtocolChatCompletions(false, "test-model", null);
		protocol.OnUserMessage("look at this", new List<MediaAttachment> { new MediaAttachment("image/png", "QUJD") });
		protocol.OnUserMessage("and tell me more");

		JsonArray native = (JsonArray)Reflect.GetField(protocol, "_native")!;
		ctx.AssertEqual(1, native.Count, "MediaMerge: the follow-up text merges rather than appending a second user message");
		JsonArray? parts = native[0]?["content"] as JsonArray;
		ctx.AssertNotNull(parts, "MediaMerge: content stays a part array");
		string mergedText = parts![0]?["text"]?.GetValue<string>() ?? string.Empty;
		ctx.AssertContains(mergedText, "look at this", "MediaMerge: the original text survives");
		ctx.AssertContains(mergedText, "and tell me more", "MediaMerge: the follow-up joins it");
		ctx.AssertEqual("image_url", parts[1]?["type"]?.GetValue<string>(), "MediaMerge: the image part is untouched");

		// A media-only message gains a text part at the front when text merges in later.
		ProtocolChatCompletions wordless = new ProtocolChatCompletions(false, "test-model", null);
		wordless.OnUserMessage(string.Empty, new List<MediaAttachment> { new MediaAttachment("image/png", "QUJD") });
		wordless.OnUserMessage("what is this?");
		JsonArray wordlessNative = (JsonArray)Reflect.GetField(wordless, "_native")!;
		JsonArray? wordlessParts = wordlessNative[0]?["content"] as JsonArray;
		ctx.AssertEqual("text", wordlessParts![0]?["type"]?.GetValue<string>(), "MediaMerge: a wordless media turn gains a leading text part");
		ctx.AssertEqual("what is this?", wordlessParts[0]?["text"]?.GetValue<string>(), "MediaMerge: with the merged text");
	}

	// Thinking goes back to the model on the ChatCompletions chain unless the model is configured not to
	// retain it — and it goes back in the field and shape the server emitted, because the models that
	// rely on it (Kimi K3, the Qwen templates) expect the assistant message returned unchanged.
	private static void TestRetainReasoning(TestContext ctx)
	{
		List<SemanticToolCall> noCalls = new List<SemanticToolCall>();

		ctx.Assert(new ModelConfig().RetainReasoning, "RetainReasoning: on is the default for a model");
		ctx.Assert(new AutoModelConfig().RetainReasoning, "RetainReasoning: and for an auto-discovered model's settings");

		ProtocolChatCompletions off = new ProtocolChatCompletions(false, "test-model", null);
		off.OnAssistantTurn("done", "first I considered", noCalls);
		JsonArray offNative = (JsonArray)Reflect.GetField(off, "_native")!;
		ctx.Assert(offNative[0]?["reasoning_content"] == null, "RetainReasoning: turned off, no thinking reaches the wire");

		ProtocolChatCompletions on = new ProtocolChatCompletions(true, "test-model", null);
		on.OnAssistantTurn("done", "first I considered", noCalls);
		JsonArray onNative = (JsonArray)Reflect.GetField(on, "_native")!;
		ctx.AssertEqual("first I considered", onNative[0]?["reasoning_content"]?.GetValue<string>(),
			"RetainReasoning: a turn with no captured wire shape replays as reasoning_content");

		// A turn parsed off the wire replays under its own field name, structure intact: an
		// OpenRouter reasoning_details array must not be flattened into a reasoning_content string.
		JsonObject wire = new JsonObject
		{
			["reasoning_details"] = new JsonArray((JsonNode)new JsonObject { ["type"] = "reasoning.text", ["text"] = "step", ["signature"] = "sig-abc" })
		};
		object? captured = Reflect.Static(typeof(ProtocolChatCompletions), "CaptureReasoning", new Type[] { typeof(JsonObject) }, new object[] { wire });
		ctx.AssertNotNull(captured, "RetainReasoning: reasoning_details is recognized as emitted reasoning");

		ProtocolChatCompletions structured = new ProtocolChatCompletions(true, "test-model", null);
		Reflect.SetField(structured, "_pendingReasoning", captured);
		structured.OnAssistantTurn("done", "step", noCalls);
		JsonArray structuredNative = (JsonArray)Reflect.GetField(structured, "_native")!;
		JsonArray? details         = structuredNative[0]?["reasoning_details"] as JsonArray;
		ctx.AssertNotNull(details, "RetainReasoning: the emitted field name is the one replayed");
		ctx.AssertEqual("sig-abc", details![0]?["signature"]?.GetValue<string>(), "RetainReasoning: the entry replays verbatim, signature and all");
		ctx.Assert(structuredNative[0]?["reasoning_content"] == null, "RetainReasoning: and is not also flattened into reasoning_content");

		// The captured shape belongs to exactly one turn: a second turn must not inherit it.
		structured.OnAssistantTurn("more", string.Empty, noCalls);
		ctx.Assert(structuredNative[1]?["reasoning_details"] == null, "RetainReasoning: the captured shape is consumed by the turn it came from");

		TestRetainReasoningRefused(ctx);
	}

	// A strict server that refuses the replayed field is taught once: the reasoning comes off the chain,
	// replay stops, and the model is recorded as retainReasoning false. A 400 that mentions reasoning
	// for some other reason (an effort it will not take) is left alone for the effort fallback.
	private static void TestRetainReasoningRefused(TestContext ctx)
	{
		List<SemanticToolCall> noCalls = new List<SemanticToolCall>();
		Type[]                 types   = new Type[] { typeof(int), typeof(string), typeof(LlmModel), typeof(SessionLogger) };
		LlmModel               model   = new LlmModel("test-model", "http://localhost/v1/chat/completions", "", new List<JsonObject>(), new List<JsonObject>(),
										 new ModelConfig { Id = "test-model", Name = "test-model" });
		SessionLogger          logger  = new SessionLogger("retain-reasoning-test");

		bool?                   learned  = null;
		ProtocolChatCompletions protocol = new ProtocolChatCompletions(true, "test-model", (id, effort, summaries, retain, images) => learned = retain);
		protocol.OnAssistantTurn("done", "first I considered", noCalls);
		JsonArray native = (JsonArray)Reflect.GetField(protocol, "_native")!;

		string effortBody = "{\"error\":{\"message\":\"reasoning_effort is not supported by this model\"}}";
		bool   effortOnly = (bool)Reflect.Instance(protocol, "TryDropReplayedReasoning", types, new object[] { 400, effortBody, model, logger })!;
		ctx.Assert(!effortOnly, "RetainReasoning: a refused effort is not taken for a refused replay");
		ctx.AssertNotNull(native[0]?["reasoning_content"], "RetainReasoning: and the replayed reasoning stays");

		string strictBody = "{\"error\":{\"message\":\"'messages.0' : property 'reasoning_content' is unsupported\"}}";
		bool   dropped    = (bool)Reflect.Instance(protocol, "TryDropReplayedReasoning", types, new object[] { 400, strictBody, model, logger })!;
		ctx.Assert(dropped, "RetainReasoning: a refusal naming the replayed field is learned");
		ctx.Assert(native[0]?["reasoning_content"] == null, "RetainReasoning: the field comes off the messages already in the chain");
		ctx.AssertEqual(false, learned ?? true, "RetainReasoning: and the model is recorded as retainReasoning false");

		protocol.OnAssistantTurn("more", "then I decided", noCalls);
		ctx.Assert(native[1]?["reasoning_content"] == null, "RetainReasoning: later turns are no longer replayed");
		bool again = (bool)Reflect.Instance(protocol, "TryDropReplayedReasoning", types, new object[] { 400, strictBody, model, logger })!;
		ctx.Assert(!again, "RetainReasoning: once off, the same refusal is not learned twice");
	}

	// A reasoning model that is never asked for a summary spends the whole turn thinking silently,
	// which is what made long, expensive turns look like a hang. The summary has to be requested
	// even when no effort word is configured (the model reasons at its default either way), and an
	// endpoint that refuses it must cost the summary only — not the turn, and not streaming.
	private static void TestReasoningSummaryRequest(TestContext ctx)
	{
		ModelConfig config = new ModelConfig { Id = "gpt-5.6-sol", Name = "gpt-5.6-sol", ContextWindow = 200000 };
		LlmModel    model  = new LlmModel("gpt-5.6-sol", "https://api.openai.com/v1/responses", "key",
			new List<JsonObject>(), new List<JsonObject>(), config);

		ProtocolResponses protocol = new ProtocolResponses(null, new EndpointFacts(), false);
		Type[] types = new Type[] { typeof(LlmModel), typeof(List<ToolDefinition>), typeof(string), typeof(int?), typeof(Dictionary<string, JsonNode?>) };
		object[] args = new object[] { model, new List<ToolDefinition>(), null!, null!, new Dictionary<string, JsonNode?>() };

		JsonObject body = (JsonObject)Reflect.Instance(protocol, "BuildBody", types, args)!;
		ctx.AssertEqual("auto", body["reasoning"]?["summary"]?.GetValue<string>(),
			"ReasoningSummary: requested even with no reasoning effort configured");

		// Once the endpoint has refused, the field is gone for the life of the instance.
		Reflect.SetField(protocol, "_summarySupported", false);
		JsonObject after = (JsonObject)Reflect.Instance(protocol, "BuildBody", types, args)!;
		ctx.Assert(after["reasoning"]?["summary"] == null, "ReasoningSummary: dropped after the endpoint refuses it");
		ctx.Assert(after["reasoning"] == null, "ReasoningSummary: and no empty reasoning object is left behind");

		// The refusal is recognized from what the two servers that issue it actually say — and an
		// unrelated 400 must NOT be swallowed as one, or a real error would be retried and hidden.
		Type[] one = new Type[] { typeof(string) };
		ctx.Assert((bool)Reflect.Static(typeof(ProtocolResponses), "IsSummaryRejection", one,
			["{\"error\":{\"message\":\"Unsupported parameter: 'reasoning.summary' is not supported with this model.\"}}"])!,
			"ReasoningSummary: an unsupported-parameter refusal is recognized");
		ctx.Assert((bool)Reflect.Static(typeof(ProtocolResponses), "IsSummaryRejection", one,
			["{\"error\":{\"message\":\"Your organization must be verified to generate reasoning summaries.\"}}"])!,
			"ReasoningSummary: the unverified-organization refusal is recognized");
		ctx.Assert(!(bool)Reflect.Static(typeof(ProtocolResponses), "IsSummaryRejection", one,
			["{\"error\":{\"message\":\"No tool output found for function call call_abc.\"}}"])!,
			"ReasoningSummary: an unrelated 400 is left alone");

		// Thinking committed off a finished response: hosted models put it in summary, open-weight
		// models in content. Reading only content left every hosted reasoning turn with no thinking.
		System.Text.StringBuilder builder = new System.Text.StringBuilder();
		JsonArray summary = new JsonArray(
			(JsonNode)new JsonObject { ["type"] = "summary_text", ["text"] = "First I read the file." },
			(JsonNode)new JsonObject { ["type"] = "summary_text", ["text"] = "Then I checked the caller." });
		Reflect.Static(typeof(ProtocolResponses), "AppendReasoningText",
			new Type[] { typeof(JsonArray), typeof(System.Text.StringBuilder) }, new object[] { summary, builder });
		ctx.AssertEqual("First I read the file.\n\nThen I checked the caller.", builder.ToString(),
			"ReasoningSummary: summary parts commit blank-line separated");
	}

	// An unconfigured model thinks at the default rather than not at all, which means the effort now
	// also reaches models that cannot reason. Their refusal has to be recognized, applied, and
	// reported exactly once — that report is what keeps it from being re-earned every run.
	private static void TestEffortDefaultAndRefusal(TestContext ctx)
	{
		List<string> standard = ReasoningEffort.StandardWords();
		string       dflt     = ReasoningEffort.DefaultOf(standard, null);
		ctx.AssertEqual("medium", ReasoningEffort.InForce(string.Empty, standard, dflt, false), "Effort: a blank setting means the default, not silence");
		ctx.AssertEqual("medium", ReasoningEffort.InForce(null, standard, dflt, false), "Effort: so does a missing one");
		ctx.AssertEqual("low", ReasoningEffort.InForce("low", standard, dflt, false), "Effort: a configured option wins");
		ctx.AssertEqual("none", ReasoningEffort.InForce("none", standard, dflt, false), "Effort: 'none' is a choice and survives — it is not 'unset'");
		ctx.AssertNull(ReasoningEffort.Sent("none"), "Effort: and sends no effort");

		// The refusal path: the first 400 naming the parameter switches reasoning off for the
		// instance and reports it, so nothing pays to discover it a second time.
		// Built the way the registry builds one: the blank has already settled into the default.
		ModelConfig config = new ModelConfig
		{
			Id              = "gpt-4o-mini",
			Name            = "gpt-4o-mini",
			ContextWindow   = 128000
		};
		ReasoningEffort.Settle(config, ReasoningEffort.StandardWords());
		LlmModel    model  = new LlmModel("gpt-4o-mini", "https://api.openai.com/v1/responses", "key",
			new List<JsonObject>(), new List<JsonObject>(), config);

		List<(string Id, string? Effort, bool? Summaries)> learned = new List<(string, string?, bool?)>();
		ModelCapabilitySink sink = (id, effort, summaries, retainReasoning, maxImages) => learned.Add((id, effort, summaries));

		ProtocolResponses protocol = new ProtocolResponses(sink, new EndpointFacts(), false);
		Type[]   types = new Type[] { typeof(LlmModel), typeof(List<ToolDefinition>), typeof(string), typeof(int?), typeof(Dictionary<string, JsonNode?>) };
		object[] args  = new object[] { model, new List<ToolDefinition>(), null!, null!, new Dictionary<string, JsonNode?>() };
		JsonObject body = (JsonObject)Reflect.Instance(protocol, "BuildBody", types, args)!;
		ctx.AssertEqual("medium", body["reasoning"]?["effort"]?.GetValue<string>(), "Effort: an unconfigured model is asked to think at the default");

		Type[] learnTypes = new Type[] { typeof(LlmModel), typeof(int), typeof(string), typeof(SessionLogger) };
		SessionLogger logger = new SessionLogger("effort-refusal-test");
		bool handled = (bool)Reflect.Instance(protocol, "LearnReasoningRefusal", learnTypes,
			new object[] { model, 400, "{\"error\":{\"message\":\"Unsupported parameter: reasoning.effort is not supported with this model.\"}}", logger })!;
		ctx.Assert(handled, "Effort: a model refusing the parameter is recognized");
		ctx.AssertEqual(1, learned.Count, "Effort: and reported once");
		ctx.AssertEqual("none", learned[0].Effort, "Effort: recorded as none, which is what stops the next run repeating it");
		ctx.Assert(learned[0].Summaries == null, "Effort: the summary setting is left alone by a reasoning refusal");

		JsonObject after = (JsonObject)Reflect.Instance(protocol, "BuildBody", types, args)!;
		ctx.Assert(after["reasoning"]?["effort"] == null, "Effort: the re-sent turn carries no effort");

		// A second refusal must not report again — one 400 per model is the whole budget.
		bool twice = (bool)Reflect.Instance(protocol, "LearnReasoningRefusal", learnTypes,
			new object[] { model, 400, "{\"error\":{\"message\":\"Unsupported parameter: reasoning.effort.\"}}", logger })!;
		ctx.Assert(!twice, "Effort: the refusal is learned once, not re-learned every turn");
		ctx.AssertEqual(1, learned.Count, "Effort: and reported once");

		// A 5xx quoting the request back is an outage, not a refusal — learning from one would switch
		// a working feature off permanently on a bad afternoon.
		ProtocolResponses outage = new ProtocolResponses(sink, new EndpointFacts(), false);
		Reflect.Instance(outage, "BuildBody", types, args);
		bool fromOutage = (bool)Reflect.Instance(outage, "LearnReasoningRefusal", learnTypes,
			new object[] { model, 503, "{\"error\":{\"message\":\"upstream: reasoning is not supported right now\"}}", logger })!;
		ctx.Assert(!fromOutage, "Effort: a 5xx teaches nothing durable");
		ctx.AssertEqual(1, learned.Count, "Effort: and reports nothing");
	}

	// Only markers whose file actually staged are stripped; one that failed to stage stays in the
	// text so the request for it is never silently erased.
	private static void TestSelectiveMarkerStrip(TestContext ctx)
	{
		HashSet<string> staged = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "D:\\shots\\ok.png" };
		string result = MediaIntake.StripPathMarkers("[ path D:\\shots\\ok.png ] compare with [ path D:\\shots\\failed.png ]", staged);
		ctx.Assert(!result.Contains("ok.png"), "SelectiveStrip: the staged file's marker is removed");
		ctx.AssertContains(result, "[ path D:\\shots\\failed.png ]", "SelectiveStrip: the unstaged file's marker survives");

		ctx.AssertEqual("just words",
			MediaIntake.StripPathMarkers("[ path a\\x.png ] just words", null), "SelectiveStrip: null set strips everything (the unconditional form)");
	}

	// The pending queue has two consumers: the handler's drain (which resolves media) and
	// FlushPendingMessages (which does not). When the staged files lived on the handler, the flush
	// could commit the text with no media and leave the attachment to ride along with the NEXT
	// message — the file was owned by the wrong object. Text with media waiting must stay queued.
	private static void TestAttachmentsSurviveFlush(TestContext ctx)
	{
		Session session = NewSession();
		session.AddPendingAttachment("staged.png\x01D:\\shots\\a.png");
		session.AddUserMessage("what is this?");

		session.FlushPendingMessages();

		ctx.Assert(session.HasPending, "Flush: text with media waiting stays queued for the drain");
		foreach (CanonicalMessage msg in session.Bundle.Canonical.Messages)
		{
			ctx.Assert(!(msg is UserMessage), "Flush: no message is committed while its media is unresolved");
		}

		// Once the drain has taken the attachments, the flush behaves normally again.
		ctx.AssertEqual(1, session.TakePendingAttachments().Count, "Flush: the drain takes the staged files");
		ctx.Assert(!session.HasPendingAttachments, "Flush: taking clears them, so they cannot reach a second message");
		session.FlushPendingMessages();
		ctx.Assert(!session.HasPending, "Flush: plain text flushes once nothing is waiting on it");
	}

	// An unanswered tool call makes the whole conversation invalid to the strict providers, so the
	// repair pass has to close every gap — and leave everything else exactly as it was.
	private static void TestUnansweredToolCallRepair(TestContext ctx)
	{
		// Two calls, one answered: only the orphan gets a placeholder, and it lands at the end.
		Session session = NewSession();
		List<SemanticToolCall> calls = new List<SemanticToolCall>
		{
			new SemanticToolCall { Id = "call_a", Name = "assign_work", ArgumentsJson = "{}" },
			new SemanticToolCall { Id = "call_b", Name = "read_file", ArgumentsJson = "{}" }
		};
		session.Bundle.OnUserMessage("do the thing");
		session.Bundle.OnAssistantTurn(string.Empty, string.Empty, calls);
		session.Bundle.OnToolResult(new ToolResult("call_b", "file contents", string.Empty, 0, 3));

		session.CompleteDanglingToolCalls();

		IReadOnlyList<CanonicalMessage> messages = session.Bundle.Canonical.Messages;
		ToolResultMessage last = (ToolResultMessage)messages[messages.Count - 1];
		ctx.AssertEqual("call_a", last.ToolCallId, "Repair: the unanswered call is the one filled in");
		ctx.AssertContains(last.Content, "interrupted by user", "Repair: the placeholder says why");

		// Running it again must not stack up duplicates.
		int before = messages.Count;
		session.CompleteDanglingToolCalls();
		ctx.AssertEqual(before, session.Bundle.Canonical.Messages.Count, "Repair: idempotent once every call is answered");

		// A fully answered round is left completely alone.
		Session clean = NewSession();
		clean.Bundle.OnUserMessage("hi");
		clean.Bundle.OnAssistantTurn(string.Empty, string.Empty, new List<SemanticToolCall> { new SemanticToolCall { Id = "c1", Name = "ls", ArgumentsJson = "{}" } });
		clean.Bundle.OnToolResult(new ToolResult("c1", "files", string.Empty, 0, 2));
		int cleanBefore = clean.Bundle.Canonical.Messages.Count;
		clean.CompleteDanglingToolCalls();
		ctx.AssertEqual(cleanBefore, clean.Bundle.Canonical.Messages.Count, "Repair: an answered round is untouched");

		// A plain conversation with no tool calls at all is untouched.
		Session plain = NewSession();
		plain.Bundle.OnUserMessage("hello");
		plain.Bundle.OnAssistantTurn("hi there", string.Empty, new List<SemanticToolCall>());
		int plainBefore = plain.Bundle.Canonical.Messages.Count;
		plain.CompleteDanglingToolCalls();
		ctx.AssertEqual(plainBefore, plain.Bundle.Canonical.Messages.Count, "Repair: a conversation without tool calls is untouched");
	}

	private static Session NewSession()
	{
		BeastSession data = new BeastSession("repair", "repair", "model", "role", string.Empty,
			new List<CanonicalMessage>(), null, 0m, 0, 0, 0, true);
		return new Session(data, string.Empty, new TestCaptureTransport(), false);
	}

	// The client's path markers must not reach the model once the file is attached: the image is
	// already in the message, and repeating its path is noise that also biases on the file name.
	private static void TestPathMarkerStripping(TestContext ctx)
	{
		ctx.AssertEqual("Tell me about her shape.",
			MediaIntake.StripPathMarkers("[ path D:\\ai\\out\\ComfyUI_00009_.png ]  Tell me about her shape."),
			"StripPathMarkers: leading marker and its spacing removed");
		ctx.AssertEqual("before after",
			MediaIntake.StripPathMarkers("before [ path a\\one.png ] after"), "StripPathMarkers: no doubled gap where the marker was");
		ctx.AssertEqual(string.Empty,
			MediaIntake.StripPathMarkers("[ path a\\one.png ]"), "StripPathMarkers: an image with no words leaves empty text");
		ctx.AssertEqual("compare these",
			MediaIntake.StripPathMarkers("[ path a\\one.png ] compare these [ path b\\two.png ]"), "StripPathMarkers: several markers in one line");
		ctx.AssertEqual("plain text", MediaIntake.StripPathMarkers("plain text"), "StripPathMarkers: unmarked text untouched");

		// An image dropped with no words must not produce an empty text block beside the media.
		UserMessage wordless = new UserMessage(string.Empty, new List<MediaAttachment> { new MediaAttachment("image/png", "QUJD") });
		JsonObject native = (JsonObject)Reflect.Instance(new ProtocolChatCompletions(false, "test-model", null), "ToNativeMessage", new[] { typeof(CanonicalMessage) }, new object[] { wordless })!;
		JsonArray? parts = native["content"] as JsonArray;
		ctx.AssertNotNull(parts, "Wordless attachment: content is a part array");
		ctx.AssertEqual(1, parts!.Count, "Wordless attachment: only the image part, no empty text block");
		ctx.AssertEqual("image_url", parts[0]?["type"]?.GetValue<string>(), "Wordless attachment: the part is the image");
	}

	// Anthropic changed its thinking contract: the budgeted form is rejected outright by newer
	// models, which want adaptive + an effort word. Both shapes have to be producible, and the
	// 400 that says so has to be recognized.
	private static void TestAnthropicThinkingShapes(TestContext ctx)
	{
		ctx.AssertEqual("xhigh", ReasoningEffort.Sent("xhigh"), "Anthropic effort: the model's own word is sent as it is");
		ctx.AssertNull(ReasoningEffort.Sent(""), "Anthropic effort: no effort configured yields no field");
		ctx.AssertNull(ReasoningEffort.Sent("none"), "Anthropic effort: none yields no field");

		// The budgeted form must still be produced for models that take it: its protocol's names, as numbers.
		ctx.AssertEqual("low,medium,high,max", string.Join(",", ReasoningEffort.AnthropicBudgetWords()), "AnthropicBudget: the protocol's names");
		ctx.AssertEqual(4096, ReasoningEffort.AnthropicBudget("low", 64000), "AnthropicBudget: low");
		ctx.AssertEqual(32000, ReasoningEffort.AnthropicBudget("max", 64000), "AnthropicBudget: max");
		ctx.AssertEqual(15872, ReasoningEffort.AnthropicBudget("high", 16384), "AnthropicBudget: clamped to leave room for the answer");
		ctx.AssertEqual(0, ReasoningEffort.AnthropicBudget("none", 64000), "AnthropicBudget: none thinks not at all");

		string real = "{\"type\":\"error\",\"error\":{\"type\":\"invalid_request_error\",\"message\":\"\\\"thinking.type.enabled\\\" is not supported for this model. Use \\\"thinking.type.adaptive\\\" and \\\"output_config.effort\\\" to control thinking behavior.\"}}";
		bool wants = (bool)Reflect.Static(typeof(ProtocolAnthropic), "WantsAdaptiveThinking", new[] { typeof(string) }, new object[] { real })!;
		ctx.Assert(wants, "WantsAdaptiveThinking: the real Anthropic 400 is recognized");

		bool unrelated = (bool)Reflect.Static(typeof(ProtocolAnthropic), "WantsAdaptiveThinking", new[] { typeof(string) }, new object[] { "{\"error\":{\"message\":\"credit balance is too low\"}}" })!;
		ctx.Assert(!unrelated, "WantsAdaptiveThinking: an unrelated 400 does not trigger the retry");
	}

	// Extension classification and capability matching drive the whole drag-and-drop routing
	// decision, so both need to be exact.
	private static void TestMediaKinds(TestContext ctx)
	{
		ctx.AssertEqual(MediaKind.Image, MediaKinds.Classify("shot.PNG").Kind, "MediaKinds: image by extension, case-insensitive");
		ctx.AssertEqual("image/png", MediaKinds.Classify("shot.png").MimeType, "MediaKinds: png mime");
		ctx.AssertEqual(MediaKind.Audio, MediaKinds.Classify("clip.mp3").Kind, "MediaKinds: audio");
		ctx.AssertEqual(MediaKind.Video, MediaKinds.Classify("clip.mp4").Kind, "MediaKinds: video");
		ctx.AssertEqual(MediaKind.Text, MediaKinds.Classify("Program.cs").Kind, "MediaKinds: source is text");
		ctx.AssertEqual(MediaKind.Text, MediaKinds.Classify("Dockerfile").Kind, "MediaKinds: extensionless treated as text");
		ctx.AssertEqual(MediaKind.Unknown, MediaKinds.Classify("bundle.zip").Kind, "MediaKinds: unknown binary");
		ctx.AssertEqual(string.Empty, MediaKinds.Classify("notes.txt").MimeType, "MediaKinds: text carries no wire mime");

		ctx.AssertEqual("image", MediaKinds.Modality(MediaKind.Image), "MediaKinds: image modality");
		ctx.AssertEqual(string.Empty, MediaKinds.Modality(MediaKind.Text), "MediaKinds: text needs no modality");

		// A model must DECLARE the modality; declaring nothing means text-only, never assumed capable.
		ModelConfig vision = new ModelConfig { Id = "v", Input = new List<string> { "text", "image" } };
		ModelConfig plain = new ModelConfig { Id = "p" };
		ctx.Assert(MediaKinds.Supports(vision, MediaKind.Image), "MediaKinds: declared image input supports images");
		ctx.Assert(!MediaKinds.Supports(vision, MediaKind.Audio), "MediaKinds: undeclared audio is unsupported");
		ctx.Assert(!MediaKinds.Supports(plain, MediaKind.Image), "MediaKinds: a model declaring nothing is text-only");
		ctx.Assert(!MediaKinds.Supports(vision, MediaKind.Text), "MediaKinds: text is never a model capability question");

	}

	private static void TestNormalizeRequestEndpoint(TestContext ctx)
	{
		ctx.AssertEqual("http://host:8080/v1/chat/completions",
			ModelCatalog.NormalizeRequestEndpoint("http://host:8080"), "Normalize: bare host gains /v1/chat/completions");
		ctx.AssertEqual("http://host:8080/v1/chat/completions",
			ModelCatalog.NormalizeRequestEndpoint("http://host:8080/v1/"), "Normalize: /v1 root gains /chat/completions");
		ctx.AssertEqual("https://openrouter.ai/api/v1/chat/completions",
			ModelCatalog.NormalizeRequestEndpoint("https://openrouter.ai/api/v1/chat/completions"), "Normalize: full URL unchanged");
		ctx.AssertEqual("https://api.anthropic.com/v1/messages",
			ModelCatalog.NormalizeRequestEndpoint("https://api.anthropic.com"), "Normalize: Anthropic gains /v1/messages");
		ctx.AssertEqual("https://api.openai.com/v1/responses",
			ModelCatalog.NormalizeRequestEndpoint("https://api.openai.com/v1/responses"), "Normalize: responses endpoint unchanged");
	}

	// The subscription endpoint: its marker URL survives normalization, the CLI's initialize reply
	// becomes one pinned model per version, and the login probe's json result is read the way the
	// CLI actually reports it (shapes trimmed from real runs: a bogus token, then a working login).
	private static void TestClaudeCodeEndpoint(TestContext ctx)
	{
		ctx.Assert(ClaudeCode.IsEndpoint(ClaudeCode.EndpointUrl), "ClaudeCode: the marker URL is recognized");
		ctx.Assert(!ClaudeCode.IsEndpoint("https://api.anthropic.com/v1/messages"), "ClaudeCode: the API endpoint is not the subscription");
		ctx.AssertEqual(ClaudeCode.EndpointUrl, ModelCatalog.NormalizeRequestEndpoint(ClaudeCode.EndpointUrl), "ClaudeCode: normalization leaves the marker alone");

		string initialize = "{\"type\":\"control_response\",\"response\":{\"subtype\":\"success\",\"request_id\":\"beast-init\",\"response\":{\"models\":["
			+ "{\"value\":\"default\",\"resolvedModel\":\"claude-opus-5-5\",\"displayName\":\"Default (recommended)\"},"
			+ "{\"value\":\"opus\",\"resolvedModel\":\"claude-opus-5-5\",\"displayName\":\"Opus 5.5\"},"
			+ "{\"value\":\"haiku\",\"resolvedModel\":\"claude-haiku-4-5-20251001\",\"displayName\":\"Haiku 4.5\"},"
			+ "{\"value\":\"claude-opus-4-8\",\"resolvedModel\":\"claude-opus-4-8\",\"displayName\":\"Opus 4.8\"}]}}}\n";
		List<DiscoveredModel> catalog = ClaudeCode.ParseCatalog("{\"type\":\"system\"}\n" + initialize);
		ctx.AssertEqual(3, catalog.Count, "ClaudeCode: one entry per pinned version, the default pointer folded away");
		if (catalog.Count == 3)
		{
			ctx.AssertEqual("claude-code/claude-opus-5-5", catalog[0].Id, "ClaudeCode: an alias lists the version it resolves to");
			ctx.AssertEqual("Opus 5.5 (subscription)", catalog[0].Name, "ClaudeCode: named for the model, not the default pointer");
			ctx.AssertEqual("claude-code/claude-opus-4-8", catalog[2].Id, "ClaudeCode: older pinned versions are listed too");
		}
		foreach (DiscoveredModel model in catalog)
		{
			ctx.Assert(model.ContextWindow > 0, $"ClaudeCode: {model.Id} has a known window");
			ctx.AssertEqual(0m, model.CostInput, $"ClaudeCode: {model.Id} costs nothing per token");
		}
		ctx.AssertEqual(0, ClaudeCode.ParseCatalog("not json\n").Count, "ClaudeCode: no handshake reply lists nothing");

		string rejected = """
			{"type":"result","subtype":"success","is_error":true,"api_error_status":401,"num_turns":1,
			 "result":"Failed to authenticate. API Error: 401 OAuth access token is invalid.","total_cost_usd":0}
			""";
		ctx.AssertEqual("Failed to authenticate. API Error: 401 OAuth access token is invalid.",
			ClaudeCode.ParseProbeResult(rejected, 0, string.Empty), "ClaudeCode: a rejected token reports the CLI's reason");

		string accepted = """
			{"type":"result","subtype":"success","is_error":false,"api_error_status":null,"result":"OK",
			 "modelUsage":{"claude-haiku-4-5-20251001":{"inputTokens":10,"outputTokens":40,"contextWindow":200000}}}
			""";
		ctx.AssertEqual("", ClaudeCode.ParseProbeResult(accepted, 0, string.Empty), "ClaudeCode: a working login reports no error");

		ctx.AssertContains(ClaudeCode.ParseProbeResult("", 1, "error: unknown option '--bogus'"), "unknown option",
			"ClaudeCode: a run with no json result surfaces stderr");

		// A refused turn names the limit from its own rate_limit_info and each window's usage from the
		// last rate_limit_event, in the shapes Claude Code's stream-json schema declares.
		DateTimeOffset now     = new DateTimeOffset(2026, 10, 13, 21, 30, 0, TimeSpan.Zero);
		long           fiveHr  = now.AddMinutes(64).ToUnixTimeSeconds();
		long           weekly  = now.AddDays(3).AddHours(2).ToUnixTimeSeconds();
		JsonObject     refusal = JsonNode.Parse($"{{\"status\":\"rejected\",\"rateLimitType\":\"five_hour\",\"resetsAt\":{fiveHr},\"isUsingOverage\":false,\"overageStatus\":\"rejected\",\"overageDisabledReason\":\"out_of_credits\"}}")!.AsObject();
		JsonObject     latest  = JsonNode.Parse($"{{\"status\":\"allowed_warning\",\"utilization\":0.92,\"unifiedWindows\":{{\"five_hour\":{{\"utilization\":1.0,\"resetsAt\":{fiveHr}}},\"seven_day\":{{\"utilization\":0.4,\"resetsAt\":{weekly}}}}}}}")!.AsObject();
		string         usage   = ClaudeCode.DescribeLimit(refusal, latest, now);
		ctx.AssertContains(usage, "Claude subscription usage limit reached (5-hour limit)", "ClaudeCode: the limit hit is named");
		ctx.AssertContains(usage, "5-hour window: 100% used (0% left), resets in 1h 4m (22:34 UTC)", "ClaudeCode: the 5-hour window's usage and reset are stated");
		ctx.AssertContains(usage, "Weekly window: 40% used (60% left), resets in 3d 2h (Oct 16 23:30 UTC)", "ClaudeCode: the weekly window's usage and reset are stated");
		ctx.AssertContains(usage, "Usage credits unavailable (out of credits)", "ClaudeCode: why credits cannot carry on is stated");
		ctx.AssertEqual(DateTimeOffset.FromUnixTimeSeconds(fiveHr), ClaudeCode.LimitResetsAt(refusal, latest), "ClaudeCode: the refusal's reset is when to retry");

		string bare = ClaudeCode.DescribeLimit(refusal, null, now);
		ctx.AssertContains(bare, "Resets in 1h 4m (22:34 UTC)", "ClaudeCode: with no window usage seen, the refusal's reset stands in");
		ctx.Assert(!ClaudeCode.LimitResetsAt(null, latest).HasValue, "ClaudeCode: a warning that refused nothing sets no retry time");
	}

	// The Google subscription: its marker URL survives normalization, and a session/new reply (trimmed
	// from a real one) becomes one model per picker entry, each with the thinking levels its ids come in.
	private static void TestAntigravityEndpoint(TestContext ctx)
	{
		ctx.Assert(Antigravity.IsEndpoint(Antigravity.EndpointUrl), "Antigravity: the marker URL is recognized");
		ctx.Assert(!Antigravity.IsEndpoint("https://generativelanguage.googleapis.com/v1beta/openai/chat/completions"), "Antigravity: the API endpoint is not the subscription");
		ctx.AssertEqual(Antigravity.EndpointUrl, ModelCatalog.NormalizeRequestEndpoint(Antigravity.EndpointUrl), "Antigravity: normalization leaves the marker alone");
		ctx.AssertEqual("gemini-4-neon", Antigravity.CliModel("antigravity/gemini-4-neon"), "Antigravity: the CLI's model name drops the prefix");

		JsonObject session = JsonNode.Parse("""
			{"sessionId":"d752c0e9","models":{"availableModels":[
				{"modelId":"gemini-4-neon-high","name":"Gemini 4 Neon (High)"},{"modelId":"gemini-4-neon-xhigh","name":"Gemini 4 Neon (XHigh)"},
				{"modelId":"gemini-4-neon-medium","name":"Gemini 4 Neon (Medium)"},{"modelId":"gemini-4-neon-low","name":"Gemini 4 Neon (Low)"},
				{"modelId":"gemini-pro-orchestrator-neon","name":"Orchestrator (Neon)"},
				{"modelId":"gpt-oss-120b-medium","name":"GPT-OSS 120B (Medium)"}],"currentModelId":"gemini-4-neon-high"},
			 "configOptions":[
				{"id":"model","name":"Model","type":"select","currentValue":"gemini-4-neon","options":[
					{"value":"gemini-4-neon","name":"Gemini 4 Neon"},{"value":"gemini-pro-orchestrator-neon","name":"Orchestrator (Neon)"},
					{"value":"gpt-oss-120b-medium","name":"GPT-OSS 120B (Medium)"}]},
				{"id":"thought_level","name":"Thinking Level","type":"select","currentValue":"high","options":[{"value":"low","name":"Low"}]}]}
			""")!.AsObject();
		List<DiscoveredModel> catalog = Antigravity.ParseCatalog(session);
		ctx.AssertEqual(3, catalog.Count, "Antigravity: one entry per model of the picker, not per thinking level");
		if (catalog.Count == 3)
		{
			ctx.AssertEqual("antigravity/gemini-4-neon", catalog[0].Id, "Antigravity: ids carry the subscription prefix");
			ctx.AssertEqual("Gemini 4 Neon (subscription)", catalog[0].Name, "Antigravity: named for the model");
			ctx.AssertEqual("low,medium,high,xhigh", string.Join(",", catalog[0].Efforts!), "Antigravity: the levels a model's ids come in, lowest first");
			ctx.Assert(catalog[0].ThinkingRequired, "Antigravity: a model with levels has no id without one");
			ctx.AssertEqual(0, catalog[1].Efforts!.Count, "Antigravity: a model whose name only extends another's has no levels");
			ctx.AssertEqual(0, catalog[2].Efforts!.Count, "Antigravity: a model with a single id has no level to choose");
			ctx.AssertEqual(0m, catalog[2].CostInput, "Antigravity: costs nothing per token");
		}
		ctx.AssertEqual(0, Antigravity.ParseCatalog(new JsonObject()).Count, "Antigravity: a reply without a model picker lists nothing");

		ctx.AssertEqual("1//abc", Antigravity.ReadRefreshToken("{\"token\":{\"access_token\":\"ya29\",\"refresh_token\":\"1//abc\"},\"auth_method\":\"consumer\"}"),
			"Antigravity: the refresh token is read from the CLI's token file");
		ctx.AssertEqual("", Antigravity.ReadRefreshToken("not json"), "Antigravity: an unreadable token file yields no token");
	}

	// The ChatGPT subscription: its endpoint is recognized and left as configured, the backend's
	// catalog lists only visible models under the subscription prefix, its usage-limit reset is read,
	// and the stateless Responses mode resends the whole conversation with the turn's encrypted
	// reasoning replayed ahead of it — never previous_response_id, never max_output_tokens.
	private static void TestChatGptSubscription(TestContext ctx)
	{
		ctx.Assert(ChatGptSubscription.IsEndpoint(ChatGptSubscription.EndpointUrl), "ChatGpt: the backend URL is recognized");
		ctx.Assert(!ChatGptSubscription.IsEndpoint("https://api.openai.com/v1/responses"), "ChatGpt: the API endpoint is not the subscription");
		ctx.AssertEqual(ChatGptSubscription.EndpointUrl, ModelCatalog.NormalizeRequestEndpoint(ChatGptSubscription.EndpointUrl), "ChatGpt: normalization leaves the URL alone");
		ctx.AssertEqual("gpt-6-sol", ChatGptSubscription.ApiModel("chatgpt/gpt-6-sol"), "ChatGpt: the wire model drops the prefix");

		string models = """
			{"models":[{"slug":"gpt-6-sol","display_name":"GPT-6 Sol","context_window":272000,"visibility":"list"},
			           {"slug":"internal-eval","visibility":"hide"},
			           {"slug":"gpt-5.3-codex-spark","context_window":128000}]}
			""";
		List<DiscoveredModel> catalog = ChatGptSubscription.ParseCatalog(models);
		ctx.AssertEqual(2, catalog.Count, "ChatGpt: hidden models are not offered");
		if (catalog.Count == 2)
		{
			ctx.AssertEqual("chatgpt/gpt-6-sol", catalog[0].Id, "ChatGpt: ids carry the subscription prefix");
			ctx.AssertEqual("GPT-6 Sol (subscription)", catalog[0].Name, "ChatGpt: named for the model");
			ctx.AssertEqual(128000, catalog[1].ContextWindow, "ChatGpt: a stated window is kept");
			ctx.AssertEqual(0m, catalog[1].CostInput, "ChatGpt: costs nothing per token");
		}
		ctx.AssertEqual(0, ChatGptSubscription.ParseCatalog("not json").Count, "ChatGpt: an unreadable catalog lists nothing");

		DateTimeOffset? reset = ProtocolHelpers.ResetTimeFromBody("{\"error\":{\"type\":\"usage_limit_reached\",\"resets_in_seconds\":3600}}");
		ctx.Assert(reset.HasValue && reset.Value > DateTimeOffset.UtcNow.AddMinutes(59), "ChatGpt: a usage limit's reset time is read from the body");
		ctx.Assert(!ProtocolHelpers.ResetTimeFromBody("{\"error\":{\"message\":\"slow down\"}}").HasValue, "ChatGpt: a body without one states no reset");

		// A refused request spells out each window's usage and reset from the x-codex-* headers.
		DateTimeOffset      now     = new DateTimeOffset(2026, 10, 13, 21, 30, 0, TimeSpan.Zero);
		HttpResponseMessage limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
		limited.Headers.TryAddWithoutValidation("x-codex-plan-type", "plus");
		limited.Headers.TryAddWithoutValidation("x-codex-primary-used-percent", "100");
		limited.Headers.TryAddWithoutValidation("x-codex-primary-window-minutes", "300");
		limited.Headers.TryAddWithoutValidation("x-codex-primary-reset-at", $"{now.AddMinutes(64).ToUnixTimeSeconds()}");
		limited.Headers.TryAddWithoutValidation("x-codex-secondary-used-percent", "19");
		limited.Headers.TryAddWithoutValidation("x-codex-secondary-window-minutes", "10080");
		limited.Headers.TryAddWithoutValidation("x-codex-secondary-reset-at", $"{now.AddDays(6).AddHours(7).ToUnixTimeSeconds()}");
		limited.Headers.TryAddWithoutValidation("x-codex-credits-has-credits", "False");
		string usage = ChatGptSubscription.DescribeLimit(limited.Headers, "{\"error\":{\"type\":\"usage_limit_reached\"}}", now);
		ctx.Assert(usage.Contains("ChatGPT plus usage limit reached"), $"ChatGpt: the limit names the plan ({usage})");
		ctx.Assert(usage.Contains("5-hour window: 100% used (0% left), resets in 1h 4m (22:34 UTC)"), $"ChatGpt: the 5-hour window's usage and reset are stated ({usage})");
		ctx.Assert(usage.Contains("Weekly window: 19% used (81% left), resets in 6d 7h (Oct 20 04:30 UTC)"), $"ChatGpt: the weekly window's usage and reset are stated ({usage})");
		ctx.Assert(usage.Contains("No credits"), $"ChatGpt: the absence of credits is stated ({usage})");

		string bodyOnly = ChatGptSubscription.DescribeLimit(new HttpResponseMessage().Headers, "{\"error\":{\"type\":\"usage_limit_reached\",\"plan_type\":\"pro\",\"resets_in_seconds\":3600}}", DateTimeOffset.UtcNow);
		ctx.Assert(bodyOnly.Contains("ChatGPT pro usage limit reached") && bodyOnly.Contains("Resets in 1h 0m"), $"ChatGpt: without headers the body's plan and reset stand in ({bodyOnly})");

		ModelConfig config = new ModelConfig { Id = "chatgpt/gpt-6-sol", Name = "GPT-6 Sol", ContextWindow = 272000 };
		LlmModel    model  = new LlmModel(config.Id, ChatGptSubscription.EndpointUrl, string.Empty, new List<JsonObject>(), new List<JsonObject>(), config);
		Type[]      types  = new Type[] { typeof(LlmModel), typeof(List<ToolDefinition>), typeof(string), typeof(int?), typeof(Dictionary<string, JsonNode?>) };
		object[]    args   = new object[] { model, new List<ToolDefinition>(), null!, 4000, new Dictionary<string, JsonNode?>() };

		ProtocolResponses protocol = new ProtocolResponses(null, new EndpointFacts(), true);
		protocol.Rehydrate(new List<CanonicalMessage> { new SystemMessage("role prompt"), new UserMessage("read it") });
		JsonObject first = (JsonObject)Reflect.Instance(protocol, "BuildBody", types, args)!;
		ctx.AssertEqual("gpt-6-sol", first["model"]?.GetValue<string>(), "ChatGpt: the request names the bare slug");
		ctx.AssertEqual(false, first["store"]?.GetValue<bool>(), "ChatGpt: nothing is stored server-side");
		ctx.AssertEqual("reasoning.encrypted_content", first["include"]?[0]?.GetValue<string>(), "ChatGpt: encrypted reasoning is asked for");
		ctx.Assert(first["max_output_tokens"] == null, "ChatGpt: no max_output_tokens, which the backend refuses");
		ctx.AssertEqual("developer", first["input"]?[0]?["role"]?.GetValue<string>(), "ChatGpt: the system prompt goes as a developer message");

		JsonNode response = JsonNode.Parse("""
			{"id":"resp_1","output":[
			  {"type":"reasoning","id":"rs_1","encrypted_content":"SEALED","summary":[]},
			  {"type":"function_call","id":"fc_1","call_id":"call_1","name":"read_file","arguments":"{}"}],
			 "usage":{"input_tokens":120,"output_tokens":30}}
			""")!;
		Reflect.Instance(protocol, "CommitResponse", new Type[] { typeof(ListenerBundle), typeof(JsonNode), typeof(LlmModel) }, new object[] { null!, response, model });
		List<SemanticToolCall> calls = new List<SemanticToolCall> { new SemanticToolCall { Id = "call_1", Name = "read_file", ArgumentsJson = "{}" } };
		protocol.OnAssistantTurn(string.Empty, string.Empty, calls);
		protocol.OnToolResult(new ToolResult("call_1", "contents", string.Empty, 0, 0));

		JsonObject second = (JsonObject)Reflect.Instance(protocol, "BuildBody", types, args)!;
		JsonArray  input  = second["input"]!.AsArray();
		ctx.Assert(second["previous_response_id"] == null, "ChatGpt: never chains from a response id");
		ctx.AssertEqual(5, input.Count, "ChatGpt: the whole conversation is resent (developer, user, reasoning, call, output)");
		if (input.Count == 5)
		{
			ctx.AssertEqual("reasoning", input[2]?["type"]?.GetValue<string>(), "ChatGpt: the turn's reasoning is replayed ahead of it");
			ctx.AssertEqual("SEALED", input[2]?["encrypted_content"]?.GetValue<string>(), "ChatGpt: with its encrypted content intact");
			ctx.Assert(input[2]?["id"] == null, "ChatGpt: and without the id store=false cannot resolve");
			ctx.AssertEqual("call_1", input[3]?["call_id"]?.GetValue<string>(), "ChatGpt: the call follows its reasoning");
			ctx.AssertEqual("function_call_output", input[4]?["type"]?.GetValue<string>(), "ChatGpt: and its output follows the call");
		}

		JsonObject third = (JsonObject)Reflect.Instance(protocol, "BuildBody", types, args)!;
		ctx.AssertEqual(5, third["input"]!.AsArray().Count, "ChatGpt: rebuilding the same request does not duplicate anything");
	}

	// The model directory: every catalog model on or off, priced by how it is paid for, the ones on first, found by id or by
	// endpoint/id when two endpoints share an id.
	private static void TestModelDirectory(TestContext ctx)
	{
		LlmRegistry   registry = new LlmRegistry();
		BeastSettings settings = new BeastSettings();
		registry.RecordCatalog("http://peachy.local:8000/v1", new List<DiscoveredModel>
		{
			new DiscoveredModel { Id = "qwen", Name = "Qwen", ContextWindow = 131072, Summary = "fast local coder" },
			new DiscoveredModel { Id = "shared", Name = "Shared", CostInput = 0m, CostOutput = 0m }
		});
		registry.RecordCatalog("https://openrouter.ai/api/v1", new List<DiscoveredModel>
		{
			new DiscoveredModel { Id = "big", Name = "Big", CostInput = 3m, CostOutput = 15m, Modalities = new List<string> { "text", "image" } },
			new DiscoveredModel { Id = "shared", Name = "Shared", CostInput = 1m, CostOutput = 2m }
		});
		registry.RecordCatalog("antigravity://subscription", new List<DiscoveredModel> { new DiscoveredModel { Id = "gem", Name = "Gem" } });
		settings.Auto.Add(new AutoProviderConfig { BaseUrl = "http://peachy.local:8000/v1", Models = new List<AutoModelConfig> { new AutoModelConfig { Id = "qwen", Enabled = true } } });
		settings.Auto.Add(new AutoProviderConfig { BaseUrl = "https://openrouter.ai/api/v1" });
		settings.Auto.Add(new AutoProviderConfig { BaseUrl = "antigravity://subscription" });

		List<ModelEntry> entries = ModelDirectory.Entries(settings, registry);
		string           list    = ModelDirectory.List(entries, "");
		string[]         lines   = list.Split('\n');
		ctx.AssertEqual(6, lines.Length, "ModelDirectory: a header and one line per catalog model");
		ctx.Assert(lines[1].StartsWith("qwen | Qwen | peachy.local:8000 | on | local, free | 131K context | text -> text | fast local coder", StringComparison.Ordinal), $"ModelDirectory: the model that is on comes first, local and free ({lines[1]})");
		ctx.Assert(list.Contains("big | Big | openrouter.ai | off | $3.00 in, $15.00 out per million tokens | context unknown | text, image -> text", StringComparison.Ordinal), "ModelDirectory: a paid model shows its prices and inputs");
		ctx.Assert(list.Contains("gem | Gem | antigravity | off | subscription plan", StringComparison.Ordinal), "ModelDirectory: a plan model says it uses the plan");
		ctx.Assert(ModelDirectory.List(entries, "IMAGE").Contains("big |", StringComparison.Ordinal) == false, "ModelDirectory: the filter reads ids, names, endpoints and summaries, not inputs");
		ctx.Assert(ModelDirectory.List(entries, "coder").StartsWith("1 models", StringComparison.Ordinal), "ModelDirectory: the filter finds a summary word");

		(ModelEntry? shared, string ambiguous) = ModelDirectory.Find(entries, "shared");
		ctx.Assert(shared == null && ambiguous.Contains("openrouter.ai/shared", StringComparison.Ordinal), "ModelDirectory: an id two endpoints share asks for endpoint/id");
		(ModelEntry? named, string _) = ModelDirectory.Find(entries, "openrouter.ai/shared");
		ctx.Assert(named != null && named.CostIn == 1m, "ModelDirectory: endpoint/id picks one");
		ctx.Assert(ModelDirectory.Details(named!, new List<string> { "Developer" }).Contains("roles that list it: Developer", StringComparison.Ordinal), "ModelDirectory: details name the roles");
	}

	// Saved catalogs come back as written, a save keeps the endpoints it does not name, and a broken file reads as empty.
	private static void TestCatalogStore(TestContext ctx)
	{
		string folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"beast-catalogs-{Guid.NewGuid():N}");
		string path   = System.IO.Path.Combine(folder, "catalogs.json");
		try
		{
			DiscoveredModel a = new DiscoveredModel { Id = "a", Name = "Model A", Summary = "fast cheap coder", ContextWindow = 131072, CostInput = 0m, CostOutput = 0m };
			DiscoveredModel b = new DiscoveredModel { Id = "b", Name = "Model B" };
			CatalogStore.Save(path, new Dictionary<string, List<DiscoveredModel>> { ["http://one/v1"] = new List<DiscoveredModel> { a } });
			CatalogStore.Save(path, new Dictionary<string, List<DiscoveredModel>> { ["http://two/v1"] = new List<DiscoveredModel> { b } });
			Dictionary<string, List<DiscoveredModel>> read = CatalogStore.Load(path);
			ctx.AssertEqual(2, read.Count, "CatalogStore: a save keeps the other endpoints");
			ctx.Assert(read.TryGetValue("HTTP://ONE/v1", out List<DiscoveredModel>? one) && one.Count == 1 && one[0].Summary == "fast cheap coder" && one[0].ContextWindow == 131072,
				"CatalogStore: a saved model reads back whole, its endpoint found in any case");
			System.IO.File.WriteAllText(path, "{ not json");
			ctx.AssertEqual(0, CatalogStore.Load(path).Count, "CatalogStore: a broken file reads as no saved catalogs");
		}
		finally
		{
			if (System.IO.Directory.Exists(folder))
			{
				System.IO.Directory.Delete(folder, true);
			}
		}
	}

	private static void TestParseEntryShapes(TestContext ctx)
	{
		// OpenRouter: rich metadata, per-token string pricing, declared modalities.
		JsonNode openrouter = JsonNode.Parse("""
			{"id":"anthropic/claude-sonnet-5","name":"Claude Sonnet 5","context_length":200000,
			 "pricing":{"prompt":"0.000003","completion":"0.000015"},
			 "architecture":{"input_modalities":["text","image"]},
			 "top_provider":{"max_completion_tokens":64000}}
			""")!;
		DiscoveredModel rich = (DiscoveredModel)Reflect.Static(typeof(ModelCatalog), "ParseEntry", new[] { typeof(JsonNode), typeof(bool) }, new object[] { openrouter, false })!;
		ctx.AssertEqual(200000, rich.ContextWindow, "ParseEntry: OpenRouter context_length");
		ctx.AssertEqual(64000, rich.MaxOutputTokens, "ParseEntry: OpenRouter max_completion_tokens");
		ctx.AssertEqual(3m, rich.CostInput, "ParseEntry: OpenRouter prompt pricing normalized to per-Mtok");
		ctx.AssertEqual(15m, rich.CostOutput, "ParseEntry: OpenRouter completion pricing normalized to per-Mtok");
		ctx.AssertNotNull(rich.Modalities, "ParseEntry: OpenRouter modalities declared");
		ctx.Assert(rich.Modalities!.Contains("image"), "ParseEntry: OpenRouter image modality");
		ctx.AssertEqual("", rich.Summary, "ParseEntry: no summary reads as empty");

		JsonNode described = JsonNode.Parse("""{"id":"m0","summary":"  fast cheap coder "}""")!;
		DiscoveredModel summed = (DiscoveredModel)Reflect.Static(typeof(ModelCatalog), "ParseEntry", new[] { typeof(JsonNode), typeof(bool) }, new object[] { described, false })!;
		ctx.AssertEqual("fast cheap coder", summed.Summary, "ParseEntry: a catalog summary reads, trimmed");

		// Release date from OpenAI-style epoch seconds.
		JsonNode dated = JsonNode.Parse("""{"id":"m1","created":1750000000}""")!;
		DiscoveredModel epoch = (DiscoveredModel)Reflect.Static(typeof(ModelCatalog), "ParseEntry", new[] { typeof(JsonNode), typeof(bool) }, new object[] { dated, false })!;
		ctx.AssertEqual(1750000000L, epoch.Created, "ParseEntry: epoch created passes through");

		// Release date from Anthropic's RFC3339 created_at.
		JsonNode rfc = JsonNode.Parse("""{"id":"m2","created_at":"2026-01-15T00:00:00Z"}""")!;
		DiscoveredModel stamped = (DiscoveredModel)Reflect.Static(typeof(ModelCatalog), "ParseEntry", new[] { typeof(JsonNode), typeof(bool) }, new object[] { rfc, true })!;
		ctx.AssertEqual(new System.DateTimeOffset(2026, 1, 15, 0, 0, 0, System.TimeSpan.Zero).ToUnixTimeSeconds(), stamped.Created, "ParseEntry: RFC3339 created_at parsed");

		// vLLM: window under max_model_len, everything else unknown.
		JsonNode vllm = JsonNode.Parse("""{"id":"qwen3-32b","max_model_len":32768}""")!;
		DiscoveredModel bare = (DiscoveredModel)Reflect.Static(typeof(ModelCatalog), "ParseEntry", new[] { typeof(JsonNode), typeof(bool) }, new object[] { vllm, false })!;
		ctx.AssertEqual(32768, bare.ContextWindow, "ParseEntry: vLLM max_model_len");
		ctx.AssertEqual(-1m, bare.CostInput, "ParseEntry: unknown pricing stays -1");
		ctx.AssertNull(bare.Modalities, "ParseEntry: unknown modalities stay null");

		// Shape-shifted fields must never throw: capabilities as an OBJECT (not array), pricing
		// as a bool, architecture as a string. The parser reads leniently or ignores.
		JsonNode hostile = JsonNode.Parse("""
			{"id":"weird","capabilities":{"vision":true},"pricing":true,"architecture":"transformer","top_provider":"none"}
			""")!;
		DiscoveredModel weird = (DiscoveredModel)Reflect.Static(typeof(ModelCatalog), "ParseEntry", new[] { typeof(JsonNode), typeof(bool) }, new object[] { hostile, false })!;
		ctx.AssertEqual("weird", weird.Id, "ParseEntry: hostile shapes parse without throwing");
		ctx.AssertNull(weird.Modalities, "ParseEntry: object-shaped capabilities ignored");

		// Anthropic: names-only catalog gets the versioned-in-code capability defaults.
		JsonNode anthropic = JsonNode.Parse("""{"id":"claude-sonnet-5","display_name":"Claude Sonnet 5"}""")!;
		DiscoveredModel claude = (DiscoveredModel)Reflect.Static(typeof(ModelCatalog), "ParseEntry", new[] { typeof(JsonNode), typeof(bool) }, new object[] { anthropic, true })!;
		ctx.AssertEqual(200000, claude.ContextWindow, "ParseEntry: Anthropic default window");
		ctx.Assert(claude.Modalities != null && claude.Modalities.Contains("image"), "ParseEntry: Anthropic default image modality");
		ctx.AssertEqual("Claude Sonnet 5", claude.Name, "ParseEntry: display_name used as name");

		// The real 2026 Anthropic shape: capabilities as nested {feature: {supported}} objects,
		// zero-valued max_input_tokens/max_tokens placeholders, RFC3339 created_at.
		JsonNode anthropic2026 = JsonNode.Parse("""
			{"id":"claude-opus-4-6","display_name":"Claude Opus 4.6","type":"model",
			 "created_at":"2026-02-04T00:00:00Z","max_input_tokens":0,"max_tokens":0,
			 "capabilities":{
			   "image_input":{"supported":true},
			   "pdf_input":{"supported":true},
			   "thinking":{"supported":true,"types":{"adaptive":{"supported":true}}},
			   "effort":{"supported":true,"high":{"supported":true}}}}
			""")!;
		DiscoveredModel opus = (DiscoveredModel)Reflect.Static(typeof(ModelCatalog), "ParseEntry", new[] { typeof(JsonNode), typeof(bool) }, new object[] { anthropic2026, true })!;
		ctx.Assert(opus.Modalities != null && opus.Modalities.Contains("image"), "ParseEntry: Anthropic image_input.supported → image");
		ctx.Assert(opus.Modalities != null && opus.Modalities.Contains("file"), "ParseEntry: Anthropic pdf_input.supported → file");
		ctx.Assert(opus.Modalities != null && !opus.Modalities.Contains("audio"), "ParseEntry: absent audio_input stays off");
		ctx.AssertEqual(200000, opus.ContextWindow, "ParseEntry: zero max_input_tokens placeholder falls to the default");
		ctx.AssertEqual(0, opus.MaxOutputTokens, "ParseEntry: zero max_tokens placeholder stays unknown");
		ctx.Assert(opus.Created > 0, "ParseEntry: created_at parsed on the 2026 shape");
	}

	// A model's effort is one of its own options, sent exactly as written: no ladder, no fitting, no
	// synonyms. A blank setting, or one the model does not offer, runs its default.
	private static void TestEffortLevels(TestContext ctx)
	{
		List<string> qwen = new List<string> { "low", "medium", "xhigh" };
		ctx.AssertEqual("xhigh", ReasoningEffort.InForce("xhigh", qwen, "medium", false), "InForce: an offered option is kept as it is");
		ctx.AssertEqual("medium", ReasoningEffort.InForce("high", qwen, "medium", false), "InForce: one the model does not offer runs the default, not a guess at its neighbour");
		ctx.AssertEqual("xhigh", ReasoningEffort.InForce("XHIGH", qwen, "medium", false), "InForce: matched without regard to case, kept as the model spells it");
		ctx.AssertEqual("low", ReasoningEffort.InForce("none", qwen, "low", true), "InForce: none is refused where thinking cannot be turned off");

		ctx.AssertEqual("medium", ReasoningEffort.DefaultOf(qwen, "xhigh"), "DefaultOf: medium when offered, over the endpoint's stated default");
		ctx.AssertEqual("medium", ReasoningEffort.DefaultOf(qwen, "bogus"), "DefaultOf: and over a word it does not offer");
		ctx.AssertEqual("max", ReasoningEffort.DefaultOf(new List<string> { "low", "high", "max" }, "max"), "DefaultOf: the stated default with no middle word");
		ctx.AssertEqual("high", ReasoningEffort.DefaultOf(new List<string> { "low", "high" }, null), "DefaultOf: the upper of two middle options");
		ctx.AssertEqual("mid", ReasoningEffort.DefaultOf(new List<string> { "low", "mid", "high", "max" }, null), "DefaultOf: or mid, where the middle by position would be high");
		ctx.AssertEqual("Med", ReasoningEffort.DefaultOf(new List<string> { "Light", "Med", "Heavy", "Extreme" }, null), "DefaultOf: or Med, as the model spells it");
		ctx.AssertEqual("balanced", ReasoningEffort.DefaultOf(new List<string> { "fast", "balanced", "thorough", "exhaustive" }, null), "DefaultOf: or a word like balanced");
		ctx.AssertEqual("deep", ReasoningEffort.DefaultOf(new List<string> { "quick", "deep", "deeper" }, null), "DefaultOf: else the middle option, whatever its words");
		ctx.AssertEqual("none", ReasoningEffort.DefaultOf(new List<string>(), null), "DefaultOf: a model with no options thinks not at all");

		ctx.AssertEqual("none,low,medium,xhigh", string.Join(",", ReasoningEffort.Choices(qwen, false)), "Choices: none, then the model's options");
		ctx.AssertEqual("low,medium,xhigh", string.Join(",", ReasoningEffort.Choices(qwen, true)), "Choices: no none where thinking cannot be turned off");
		ctx.AssertEqual("low,medium,high,xhigh,max,ultra", string.Join(",", ReasoningEffort.InAnthropicOrder(new[] { "max", "ultra", "high", "low", "xhigh", "medium" })),
			"InAnthropicOrder: Anthropic's own order, a word it adds later kept at the end");

		ctx.AssertEqual(" (xhigh)", ReasoningEffort.DisplaySuffix("xhigh"), "DisplaySuffix: the setting, as sent");
		ctx.AssertEqual(string.Empty, ReasoningEffort.DisplaySuffix("none"), "DisplaySuffix: nothing when thinking is off");

		// Settling, as the registry does on load: the protocol's words where none are stated, the default for a blank.
		ModelConfig manual = new ModelConfig { Id = "m", Name = "m", ReasoningEffort = "max" };
		ReasoningEffort.Settle(manual, ModelCatalog.ProtocolEfforts("https://api.anthropic.com/v1/messages"));
		ctx.AssertEqual("max", manual.ReasoningEffort, "Settle: an Anthropic budget name is kept");
		ctx.Assert(!manual.EffortsListed, "Settle: and its options are known to be the protocol's words");
		ModelConfig stated = new ModelConfig { Id = "m", Name = "m", ReasoningEfforts = new List<string> { "low", "xhigh" }, ReasoningEffort = "medium" };
		ReasoningEffort.Settle(stated, ReasoningEffort.StandardWords());
		ctx.AssertEqual("xhigh", stated.ReasoningEffort, "Settle: options stated in settings win, and an unoffered setting runs the middle one");
		ctx.Assert(stated.EffortsListed, "Settle: stated options count as listed");

		// Thinking as little as the model can: off, or its lowest option where it cannot be turned off.
		ModelConfig required = new ModelConfig { Id = "r", Name = "r", ReasoningEfforts = new List<string> { "low", "high" }, ThinkingRequired = true, ReasoningEffort = "high" };
		LlmModel    quiet    = new LlmModel("r", "http://x/v1/chat/completions", "k", new List<JsonObject>(), new List<JsonObject>(), required).WithoutReasoning();
		ctx.AssertEqual("low", quiet.Config.ReasoningEffort, "WithoutReasoning: the lowest option where thinking cannot be turned off");
	}

	// Each endpoint family's way of listing a model's options, kept in its own words; where it lists none,
	// its protocol's words.
	private static void TestEffortCatalogShapes(TestContext ctx)
	{
		DiscoveredModel Parse(string json, bool anthropic)
		{
			return (DiscoveredModel)Reflect.Static(typeof(ModelCatalog), "ParseEntry", new[] { typeof(JsonNode), typeof(bool) }, new object[] { JsonNode.Parse(json)!, anthropic })!;
		}
		string Words(DiscoveredModel model)
		{
			return string.Join(",", model.Efforts ?? new List<string>());
		}

		DiscoveredModel claude = Parse("""
			{"id":"claude-opus-5-5","capabilities":{
			  "effort":{"supported":true,"high":{"supported":true},"low":{"supported":true},"max":{"supported":true},"medium":{"supported":true},"xhigh":{"supported":false}},
			  "thinking":{"supported":true,"types":{"adaptive":{"supported":true},"disabled":{"supported":false}}}}}
			""", true);
		ctx.AssertEqual("low,medium,high,max", Words(claude), "Efforts: Anthropic's capabilities.effort in Anthropic's order, unsupported ones left out");
		ctx.Assert(claude.EffortsListed, "Efforts: listed by the endpoint");
		ctx.Assert(claude.ThinkingRequired, "Efforts: Anthropic's thinking.types.disabled false means thinking cannot be turned off");

		DiscoveredModel budget = Parse("""{"id":"claude-old","capabilities":{"effort":{"supported":false},"thinking":{"supported":true,"types":{"disabled":{"supported":true}}}}}""", true);
		ctx.AssertEqual("low,medium,high,max", Words(budget), "Efforts: an Anthropic model without effort words gets its protocol's budget names");
		ctx.Assert(!budget.EffortsListed && !budget.ThinkingRequired, "Efforts: known to be the protocol's, and thinking can be turned off");

		DiscoveredModel unthinking = Parse("""{"id":"claude-tiny","capabilities":{"thinking":{"supported":false}}}""", true);
		ctx.AssertEqual(string.Empty, Words(unthinking), "Efforts: an Anthropic model that cannot think has no options");

		DiscoveredModel routed = Parse("""{"id":"openai/gpt-x","reasoning":{"supported_efforts":["high","medium","low","minimal"],"default_effort":"medium","mandatory":true}}""", false);
		ctx.AssertEqual("minimal,low,medium,high", Words(routed), "Efforts: OpenRouter's supported_efforts, highest first in, lowest first out");
		ctx.AssertEqual("medium", routed.DefaultEffort, "Efforts: OpenRouter's default_effort");
		ctx.Assert(routed.ThinkingRequired, "Efforts: OpenRouter's mandatory");

		DiscoveredModel anyLevel = Parse("""{"id":"x/any","reasoning":{"supported_efforts":null,"default_effort":"medium","mandatory":false}}""", false);
		ctx.AssertEqual("minimal,low,medium,high,xhigh,max", Words(anyLevel), "Efforts: OpenRouter's null allowlist is every word its gateway takes");

		DiscoveredModel splash = Parse("""{"id":"splash/qwen","reasoning":{"thinks":true,"efforts":["low","medium","xhigh"],"default":"xhigh"}}""", false);
		ctx.AssertEqual("low,medium,xhigh", Words(splash), "Efforts: a server's reasoning.efforts, from the model's template");
		ctx.AssertEqual("xhigh", splash.DefaultEffort, "Efforts: and its default");

		DiscoveredModel coined = Parse("""{"id":"x/coined","reasoning":{"efforts":["quick","none","Deep"]}}""", false);
		ctx.AssertEqual("quick,Deep", Words(coined), "Efforts: words Beast has never seen are kept exactly, none aside");

		DiscoveredModel plain = Parse("""{"id":"llama","object":"model"}""", false);
		ctx.AssertEqual("low,medium,high", Words(plain), "Efforts: a catalog that says nothing gets its protocol's words");
		ctx.Assert(!plain.EffortsListed, "Efforts: and says so");
		DiscoveredModel odd = Parse("""{"id":"odd","reasoning":{"something":1}}""", false);
		ctx.AssertEqual("low,medium,high", Words(odd), "Efforts: an unfamiliar reasoning object is not read as a list");

		List<DiscoveredModel> chatGpt = ChatGptSubscription.ParseCatalog("""
			{"models":[{"slug":"gpt-x","display_name":"GPT-X","context_window":400000,"default_reasoning_level":"medium",
			  "supported_reasoning_levels":[{"effort":"low"},{"effort":"medium"},{"effort":"high"},{"effort":"xhigh"}]},
			 {"slug":"gpt-y","display_name":"GPT-Y"}]}
			""");
		ctx.AssertEqual("low,medium,high,xhigh", chatGpt.Count > 0 ? Words(chatGpt[0]) : string.Empty, "Efforts: the ChatGPT backend's supported_reasoning_levels");
		ctx.AssertEqual("low,medium,high", chatGpt.Count > 1 ? Words(chatGpt[1]) : string.Empty, "Efforts: a backend model listing none gets the Responses protocol's words");

		string cli = "{\"type\":\"control_response\",\"response\":{\"subtype\":\"success\",\"request_id\":\"beast-init\",\"response\":{\"models\":["
			+ "{\"value\":\"opus\",\"resolvedModel\":\"claude-opus-5-5\",\"displayName\":\"Opus 5.5\",\"supportsEffort\":true,\"supportedEffortLevels\":[\"low\",\"medium\",\"high\",\"xhigh\",\"max\"]},"
			+ "{\"value\":\"haiku\",\"resolvedModel\":\"claude-haiku-4-5-20251001\",\"displayName\":\"Haiku 4.5\",\"supportsEffort\":false},"
			+ "{\"value\":\"claude-opus-4-8\",\"resolvedModel\":\"claude-opus-4-8\",\"displayName\":\"Opus 4.8\"}]}}}\n";
		List<DiscoveredModel> subscription = ClaudeCode.ParseCatalog(cli);
		ctx.AssertEqual("low,medium,high,xhigh,max", subscription.Count > 0 ? Words(subscription[0]) : string.Empty, "Efforts: the Claude Code CLI's supportedEffortLevels");
		ctx.AssertEqual(string.Empty, subscription.Count > 1 ? Words(subscription[1]) : "?", "Efforts: a CLI model without effort support has no options");
		ctx.AssertEqual("low,medium,high,xhigh,max", subscription.Count > 2 ? Words(subscription[2]) : string.Empty, "Efforts: one the CLI says nothing about gets its --effort levels");

		ctx.AssertEqual("low,medium,high,xhigh,max", string.Join(",", ModelCatalog.ProtocolEfforts(ClaudeCode.EndpointUrl)), "ProtocolEfforts: the Claude Code CLI's --effort levels");
		ctx.AssertEqual("low,medium,high", string.Join(",", ModelCatalog.ProtocolEfforts("http://localhost:8080/v1/chat/completions")), "ProtocolEfforts: low, medium, high elsewhere");

		List<AutoModelConfig> configured = new List<AutoModelConfig> { new AutoModelConfig { Id = "splash/qwen", Enabled = true } };
		DiscoveredModel       fewer      = Parse("""{"id":"splash/qwen","reasoning":{"efforts":["low","xhigh"],"default":"xhigh"}}""", false);
		ctx.Assert(ModelCatalog.EnabledModelsChanged(new List<DiscoveredModel> { splash }, new List<DiscoveredModel> { fewer }, configured), "CatalogChanged: a change in a model's options is news");
	}

	private static void TestLmStudioEnrichment(TestContext ctx)
	{
		List<DiscoveredModel> models = new List<DiscoveredModel>
		{
			new DiscoveredModel { Id = "qwen2.5-vl-7b" },
			new DiscoveredModel { Id = "untouched", ContextWindow = 4096, Modalities = new List<string> { "text" } }
		};
		JsonArray data = (JsonArray)JsonNode.Parse("""
			[{"id":"qwen2.5-vl-7b","type":"vlm","max_context_length":128000,"loaded_context_length":32768,"capabilities":["tool_use","vision"]}]
			""")!;
		ModelCatalog.ParseLmStudioList(data, models);

		ctx.AssertEqual(32768, models[0].ContextWindow, "LmStudio: loaded_context_length beats max");
		ctx.Assert(models[0].Modalities != null && models[0].Modalities!.Contains("image"), "LmStudio: vlm/vision maps to image");
		ctx.AssertEqual(0m, models[0].CostInput, "LmStudio: local pricing resolves to 0");
		ctx.AssertEqual(4096, models[1].ContextWindow, "LmStudio: known values untouched");
	}

	private static void TestOllamaEnrichment(TestContext ctx)
	{
		// Pinned num_ctx: window taken; vision capability maps to image.
		DiscoveredModel pinned = new DiscoveredModel { Id = "llava" };
		JsonNode showPinned = JsonNode.Parse("""
			{"capabilities":["completion","vision"],"parameters":"num_ctx                        16384\ntemperature                    0.7",
			 "model_info":{"llama.context_length":131072}}
			""")!;
		ModelCatalog.ParseOllamaShow(showPinned, pinned);
		ctx.AssertEqual(16384, pinned.ContextWindow, "Ollama: pinned num_ctx becomes the window");
		ctx.Assert(pinned.Modalities != null && pinned.Modalities!.Contains("image"), "Ollama: vision capability maps to image");

		// No num_ctx: the trained context_length must NOT be trusted as the served window.
		DiscoveredModel unpinned = new DiscoveredModel { Id = "qwen3" };
		JsonNode showUnpinned = JsonNode.Parse("""
			{"capabilities":["completion"],"parameters":"","model_info":{"qwen3.context_length":131072}}
			""")!;
		ModelCatalog.ParseOllamaShow(showUnpinned, unpinned);
		ctx.AssertEqual(0, unpinned.ContextWindow, "Ollama: unpinned window stays unknown (trained max is not the served window)");
		ctx.Assert(unpinned.Modalities != null && !unpinned.Modalities!.Contains("image"), "Ollama: text-only capabilities");
		ctx.AssertEqual(0m, unpinned.CostInput, "Ollama: local pricing resolves to 0");
	}

	private static void TestXaiEnrichment(TestContext ctx)
	{
		List<DiscoveredModel> models = new List<DiscoveredModel>
		{
			new DiscoveredModel { Id = "grok-4" },
			new DiscoveredModel { Id = "grok-4-latest" }
		};
		// Prices are USD cents per 100M tokens: 30000 → $3/Mtok, 150000 → $15/Mtok, 7500 → $0.75/Mtok.
		JsonArray list = (JsonArray)JsonNode.Parse("""
			[{"id":"grok-4","aliases":["grok-4-latest"],
			  "input_modalities":["text","image"],"output_modalities":["text"],
			  "prompt_text_token_price":30000,"completion_text_token_price":150000,
			  "cached_prompt_text_token_price":7500,"long_context_threshold":0}]
			""")!;
		ModelCatalog.ParseXaiList(list, models);

		ctx.AssertEqual(3m, models[0].CostInput, "Xai: prompt price cents/100M normalized to per-Mtok");
		ctx.AssertEqual(15m, models[0].CostOutput, "Xai: completion price normalized");
		ctx.AssertEqual(0.75m, models[0].CostCacheRead, "Xai: cached prompt price normalized");
		ctx.Assert(models[0].Modalities != null && models[0].Modalities!.Contains("image"), "Xai: input modalities declared");
		ctx.AssertEqual(3m, models[1].CostInput, "Xai: alias match enriches too");
		ctx.AssertEqual(0, models[0].ContextWindow, "Xai: window stays unknown (not reported by the API)");
	}

	private static void TestAttachmentRoundTrip(TestContext ctx)
	{
		// A user message with an attachment must survive session persistence, and plain user
		// messages must not grow an attachments property.
		List<CanonicalMessage> messages = new List<CanonicalMessage>
		{
			new UserMessage("plain"),
			new UserMessage("with media", new List<MediaAttachment> { new MediaAttachment("image/png", "QUJD") })
		};
		BeastSession session = new BeastSession("id", "name", "model", "role", "", messages, null, 0m, 0, 0, 0, false);

		string json = JsonSerializer.Serialize(session, BeastJson.Persist.BeastSession);
		BeastSession? loaded = JsonSerializer.Deserialize(json, BeastJson.Persist.BeastSession);

		ctx.AssertNotNull(loaded, "AttachmentRoundTrip: session deserializes");
		UserMessage plain = (UserMessage)loaded!.Messages[0];
		UserMessage media = (UserMessage)loaded.Messages[1];
		ctx.AssertNull(plain.Attachments, "AttachmentRoundTrip: plain message has no attachments");
		ctx.AssertNotNull(media.Attachments, "AttachmentRoundTrip: attachments survive persistence");
		ctx.AssertEqual("image/png", media.Attachments![0].MimeType, "AttachmentRoundTrip: mime survives");
		ctx.AssertEqual("QUJD", media.Attachments[0].Base64Data, "AttachmentRoundTrip: data survives");
	}

	private static void TestChatCompletionsAttachmentParts(TestContext ctx)
	{
		UserMessage media = new UserMessage("look at this", new List<MediaAttachment>
		{
			new MediaAttachment("image/png", "QUJD"),
			new MediaAttachment("audio/wav", "REVG")
		});
		ProtocolChatCompletions protocol = new ProtocolChatCompletions(false, "test-model", null);
		JsonObject native = (JsonObject)Reflect.Instance(protocol, "ToNativeMessage", new[] { typeof(CanonicalMessage) }, new object[] { media })!;

		ctx.AssertEqual("user", native["role"]?.GetValue<string>(), "AttachmentParts: role");
		JsonArray? parts = native["content"] as JsonArray;
		ctx.AssertNotNull(parts, "AttachmentParts: content is a part array");
		ctx.AssertEqual(3, parts!.Count, "AttachmentParts: text + image + audio parts");
		ctx.AssertEqual("text", parts[0]?["type"]?.GetValue<string>(), "AttachmentParts: text part first");
		ctx.AssertEqual("image_url", parts[1]?["type"]?.GetValue<string>(), "AttachmentParts: image part");
		ctx.AssertContains(parts[1]?["image_url"]?["url"]?.GetValue<string>() ?? "", "data:image/png;base64,QUJD", "AttachmentParts: data URI");
		ctx.AssertEqual("input_audio", parts[2]?["type"]?.GetValue<string>(), "AttachmentParts: audio part");
		ctx.AssertEqual("wav", parts[2]?["input_audio"]?["format"]?.GetValue<string>(), "AttachmentParts: audio format from mime");

		// A plain user message keeps the simple string content shape.
		JsonObject plain = (JsonObject)Reflect.Instance(protocol, "ToNativeMessage", new[] { typeof(CanonicalMessage) }, new object[] { new UserMessage("hi") })!;
		ctx.Assert(plain["content"] is JsonValue, "AttachmentParts: plain message stays string content");
	}
}