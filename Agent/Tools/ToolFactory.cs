using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;


// Builds all tools for a given role in one call. Every parameter is used by at least one tool;
// parameters for tools not in role.Tools are never called and may be null.
// Helper-role availability (FileSubagent) is checked upfront to decide which tools exist; a
// tool is silently omitted if its helper role or service is unavailable. Nothing a handler hands
// off to is captured here: roles, providers, and models are looked up when the handler runs, since
// a toolset lives for a whole turn cluster and a /config or /role reload must apply at the next
// handoff, not the next cluster.
// Special tools (assign_work, stop_work, review_work, terminators) require their corresponding
// callbacks to be non-null or they are silently omitted — the role declaring a tool name is
// necessary but not sufficient; the caller must also supply the live callback.
// All terminator tools share one callback shape: a success flag and an output string.
public static class ToolFactory
{
	// The per-agent read_file window. Bounded so a single read cannot flood the context.
	private const int ReadFileMaxLines = 500;

	public static Tool[] BuildForRole(
		SettingsService       settingsService,
		Role                  role,
		LlmRegistry?          registry,
		RoleService?          roleService,
		Session?              session,
		SpawnSummarizer?      spawnSummarizer,
		Action?               onWorkAssigned,
		Action?               onStopWork,
		Action<bool, string>? onTerminate,
		HostCommands?         hostCommands,
		ISessionOrchestrator? orchestrator)
	{
		List<Tool> tools = new List<Tool>();

		// Tool schemas (descriptions, parameters) come from this snapshot; the toolset is rebuilt when
		// a reload lands, so they track config at round granularity. Handlers read settingsService live.
		BeastSettings                  settings    = settingsService.Settings;
		Dictionary<string, ToolConfig> toolConfigs = settingsService.Tools;

		// Check helper-role availability upfront. A tool is omitted when its role is unconfigured or no
		// model is available. GetModelForRole is a lightweight availability check — the job itself is
		// resolved again by name when the tool hands it to the Summarizer, which creates its LlmService.
		Role? fileSubagentRole  = roleService?.GetRole(FileSubagent.RoleName);
		bool  fileSubagentReady = fileSubagentRole != null && registry?.GetModelForRole(fileSubagentRole, string.Empty, 0) != null;

		if (role.Tools.Contains("bash"))
		{
			ToolConfig tc = toolConfigs["bash"];
			Register(tools, "bash", tc.Description, Params(Req(MechanicalCompaction.WhyArgument, "string", tc.Parameters[MechanicalCompaction.WhyArgument]), Req("command", "string", tc.Parameters["command"]), Opt("timeout_seconds", "integer", tc.Parameters["timeout_seconds"]), Opt("run_in_background", "boolean", tc.Parameters["run_in_background"])),
				async (args, toolCallId, ct, transport, sessionId) =>
				{
					string command        = Str(args, "command");
					int?   timeoutSeconds = IntOpt(args, "timeout_seconds");
					return BoolOpt(args, "run_in_background") == true
						? await Background(toolCallId, command, timeoutSeconds, false, session, ct)
						: await ShellTools.BashAsync(toolCallId, command, timeoutSeconds, sessionId, ct);
				});
		}

		// Runs on the user's own machine through the client, never in this container, and only after
		// HallMonitor's judgment (HostCommands). The shell argument lists only the shells the client found
		// on its machine; with no client, or none found, the tool is not offered.
		List<string> hostShells = hostCommands != null ? hostCommands.Shells : new List<string>();
		if (role.Tools.Contains("host_command") && hostCommands != null && hostShells.Count > 0)
		{
			ToolConfig tc        = toolConfigs["host_command"];
			JsonObject shellProp = Req("shell", "string", $"{tc.Parameters["shell"]} Available on this host: {string.Join(", ", hostShells)}.");
			JsonArray  shellEnum = new JsonArray();
			foreach (string shell in hostShells)
			{
				shellEnum.Add((JsonNode?)JsonValue.Create(shell));
			}

			shellProp["enum"] = shellEnum;
			Register(tools, "host_command", tc.Description, Params(Req(MechanicalCompaction.WhyArgument, "string", tc.Parameters[MechanicalCompaction.WhyArgument]), shellProp, Req("command", "string", tc.Parameters["command"]), Opt("timeout_seconds", "integer", tc.Parameters["timeout_seconds"])),
				async (args, toolCallId, ct, transport, sessionId) =>
				{
					string shell          = Str(args, "shell");
					string command        = Str(args, "command");
					int?   timeoutSeconds = IntOpt(args, "timeout_seconds");
					return await hostCommands.RunAsync(sessionId, toolCallId, shell, command, timeoutSeconds, ct);
				});
		}

		if (role.Tools.Contains("apt_install"))
		{
			ToolConfig aptTc = toolConfigs["apt_install"];
			Register(tools, "apt_install", aptTc.Description, Params(Req("packages", "string", aptTc.Parameters["packages"])),
				async (args, toolCallId, ct, transport, sessionId) =>
				{
					string packages = Str(args, "packages");
					return await AptTools.InstallAsync(toolCallId, packages, ct);
				});
		}

		// A read-only role's shell. Where the sandbox can enforce read-only access it is a plain bash under the
		// name models know, since a restricted one trips them (no redirection, no cd); a role that also lists
		// bash keeps that instead. Elsewhere it stays the restricted readonly_bash.
		if (role.Tools.Contains("readonly_bash") && Sandbox.ReadOnlyShellAvailable && !role.Tools.Contains("bash"))
		{
			ToolConfig tc = toolConfigs["bash_read_only"];
			Register(tools, "bash", tc.Description, Params(Req(MechanicalCompaction.WhyArgument, "string", tc.Parameters[MechanicalCompaction.WhyArgument]), Req("command", "string", tc.Parameters["command"]), Opt("timeout_seconds", "integer", tc.Parameters["timeout_seconds"]), Opt("run_in_background", "boolean", tc.Parameters["run_in_background"])),
				async (args, toolCallId, ct, transport, sessionId) =>
				{
					string command        = Str(args, "command");
					int?   timeoutSeconds = IntOpt(args, "timeout_seconds");
					return BoolOpt(args, "run_in_background") == true
						? await Background(toolCallId, command, timeoutSeconds, true, session, ct)
						: await ShellTools.ReadonlyBashAsync(toolCallId, command, timeoutSeconds, sessionId, ct);
				});
		}
		else if (role.Tools.Contains("readonly_bash"))
		{
			ToolConfig tc = toolConfigs["readonly_bash"];
			Register(tools, "readonly_bash", tc.Description, Params(Req(MechanicalCompaction.WhyArgument, "string", tc.Parameters[MechanicalCompaction.WhyArgument]), Req("command", "string", tc.Parameters["command"]), Opt("timeout_seconds", "integer", tc.Parameters["timeout_seconds"])),
				async (args, toolCallId, ct, transport, sessionId) =>
				{
					string command        = Str(args, "command");
					int?   timeoutSeconds = IntOpt(args, "timeout_seconds");
					return await ShellTools.ReadonlyBashAsync(toolCallId, command, timeoutSeconds, sessionId, ct);
				});
		}

		if (role.Tools.Contains("browser_screenshot"))
		{
			ToolConfig tc = toolConfigs["browser_screenshot"];
			Register(tools, "browser_screenshot", tc.Description,
				Params(Req("page", "string", tc.Parameters["page"]), Req("output_path", "string", tc.Parameters["output_path"]), Req("steps", "integer", tc.Parameters["steps"]), Req("step_ms", "number", tc.Parameters["step_ms"]),
					Opt("width", "integer", tc.Parameters["width"]), Opt("height", "integer", tc.Parameters["height"])),
				async (args, toolCallId, ct, transport, sessionId) =>
				{
					return await BrowserScreenshotTool.TakeAsync(toolCallId, Str(args, "page"), Str(args, "output_path"), Str(args, "steps"), Str(args, "step_ms"), IntOpt(args, "width"), IntOpt(args, "height"), sessionId, ct);
				});
		}

		if (role.Tools.Contains("write_file"))
		{
			ToolConfig tc = toolConfigs["write_file"];
			Register(tools, "write_file", tc.Description, Params(Req(MechanicalCompaction.WhyArgument, "string", tc.Parameters[MechanicalCompaction.WhyArgument]), Req("file_path", "string", tc.Parameters["file_path"]), Req("content", "string", tc.Parameters["content"])),
				async (args, toolCallId, ct, transport, sessionId) =>
				{
					string filePath = Str(args, "file_path");
					string content  = Str(args, "content");
					return await FileTools.WriteFileAsync(toolCallId, filePath, content, ct);
				});
		}

		if (role.Tools.Contains("edit_file"))
		{
			ToolConfig tc = toolConfigs["edit_file"];
			Register(tools, "edit_file", tc.Description, Params(Req(MechanicalCompaction.WhyArgument, "string", tc.Parameters[MechanicalCompaction.WhyArgument]), Req("file_path", "string", tc.Parameters["file_path"]), Req("old_text", "string", tc.Parameters["old_text"]), Req("new_text", "string", tc.Parameters["new_text"])),
				async (args, toolCallId, ct, transport, sessionId) =>
				{
					string filePath = Str(args, "file_path");
					string oldText  = Str(args, "old_text");
					string newText  = Str(args, "new_text");
					return await FileTools.EditFileAsync(toolCallId, filePath, oldText, newText, ct);
				});
		}
		if (role.Tools.Contains("ls"))
		{
			ToolConfig tc = toolConfigs["ls"];
			Register(tools, "ls", tc.Description, Params(Req("folder", "string", tc.Parameters["folder"])),
				async (args, toolCallId, ct, transport, sessionId) =>
				{
					string folder = Str(args, "folder");
					return await ShellTools.LsAsync(toolCallId, folder, ct);
				});
		}

		if (role.Tools.Contains("read_file"))
		{
			ToolConfig tc = toolConfigs["read_file"];
			tools.Add(new Tool
			{
				Definition = new ToolDefinition
				{
					Type     = "function",
					Function = new FunctionDefinition
					{
						Name        = "read_file",
						Description = tc.Description,
						Parameters  = Params(
							Req("file_path", "string",  tc.Parameters["file_path"]),
							Opt("offset",    "integer",    tc.Parameters["offset"]),
							Opt("lines",     "integer",     tc.Parameters["lines"])),
					}
				},
				Handler = async (args, toolCallId, ct, transport, sessionId, maxOutputTokens) =>
				{
					string     filePath = Str(args, "file_path");
					string     offset   = Str(args, "offset");
					string     lines    = Str(args, "lines");
					ToolResult raw      = await FileTools.ReadFileAsync(toolCallId, filePath, offset, lines, ReadFileMaxLines, ct);
					return ToolDispatch.MeasureRawResult(raw, maxOutputTokens);
				}
			});
		}

		if (role.Tools.Contains("file_subagent") && fileSubagentReady && spawnSummarizer != null)
		{
			ToolConfig tc = toolConfigs["file_subagent"];
			Register(tools, "file_subagent", tc.Description, Params(Req("file_path", "string", tc.Parameters["file_path"]), Req("prompt", "string", tc.Parameters["prompt"])),
				async (args, toolCallId, ct, transport, sessionId) =>
				{
					string filePath = Str(args, "file_path");
					string prompt   = Str(args, "prompt");
					return await FileSubagent.AskAsync(toolCallId, filePath, prompt, roleService!.GetRole(FileSubagent.RoleName) ?? fileSubagentRole!, spawnSummarizer, ct);
				});
		}

		if (role.Tools.Contains("fetch_url"))
		{
			ToolConfig tc = toolConfigs["fetch_url"];
			Register(tools, "fetch_url", tc.Description, Params(Req("url", "string", tc.Parameters["url"])),
				async (args, toolCallId, ct, transport, sessionId) =>
				{
					string url = Str(args, "url");
					return await WebFetch.FetchAsync(toolCallId, url, ct);
				});
		}

		// The description names the endpoints as they were when this process first built the tool, so it never changes mid-session.
		if (role.Tools.Contains("call_endpoint"))
		{
			ToolConfig tc = toolConfigs["call_endpoint"];
			Register(tools, "call_endpoint", $"{tc.Description} The endpoints: {EndpointCall.Described(settingsService.Settings)}.",
				Params(
					Req("endpoint", "string", tc.Parameters["endpoint"]),
					Opt("method",   "string",   tc.Parameters["method"]),
					Req("path",     "string",     tc.Parameters["path"]),
					Opt("body",     "object",     tc.Parameters["body"]),
					Opt("files",    "object",    tc.Parameters["files"]),
					Opt("save_to",  "string",  tc.Parameters["save_to"])),
				async (args, toolCallId, ct, transport, sessionId) =>
				{
					// A model that sends the body as JSON text gets it read as JSON.
					JsonNode? body = args["body"];
					if (body is JsonValue text && text.TryGetValue(out string? json) && json.TrimStart().StartsWith('{'))
					{
						body = JsonNode.Parse(json);
					}

					return await EndpointCall.CallAsync(toolCallId, settingsService.Settings, Str(args, "endpoint"), Str(args, "method"), Str(args, "path"), body?.DeepClone(), args["files"] as JsonObject, Str(args, "save_to"), ct);
				});
		}

		// The models the endpoints offer, on or off, and asking the user for one that is off.
		if (role.Tools.Contains("list_models") && orchestrator != null)
		{
			ToolConfig listTc = toolConfigs["list_models"];
			Register(tools, "list_models", listTc.Description, Params(Opt("filter", "string", listTc.Parameters["filter"])),
				(args, toolCallId, ct, transport, sessionId) =>
				{
					return Task.FromResult(Answer(toolCallId, orchestrator.ListModels(Str(args, "filter"))));
				});
		}

		if (role.Tools.Contains("model_details") && orchestrator != null)
		{
			ToolConfig detailsTc = toolConfigs["model_details"];
			Register(tools, "model_details", detailsTc.Description, Params(Req("model", "string", detailsTc.Parameters["model"])),
				(args, toolCallId, ct, transport, sessionId) =>
				{
					return Task.FromResult(Answer(toolCallId, orchestrator.ModelDetails(Str(args, "model"))));
				});
		}

		if (role.Tools.Contains("request_model") && orchestrator != null && session != null)
		{
			ToolConfig requestTc = toolConfigs["request_model"];
			Register(tools, "request_model", requestTc.Description,
				Params(Req("model", "string", requestTc.Parameters["model"]), Req("reason", "string", requestTc.Parameters["reason"]), Req("estimate", "string", requestTc.Parameters["estimate"])),
				async (args, toolCallId, ct, transport, sessionId) =>
				{
					return Answer(toolCallId, await orchestrator.RequestModelAsync(session, Str(args, "model"), Str(args, "reason"), Str(args, "estimate"), ct));
				});
		}

		// Which models a role's subagents and tasks run on is the top-level session's choice; a subagent never changes it.
		if (role.Tools.Contains("set_role_models") && orchestrator != null && session != null && !session.IsSubagent)
		{
			ToolConfig roleTc = toolConfigs["set_role_models"];
			Register(tools, "set_role_models", roleTc.Description,
				Params(Req("role", "string", roleTc.Parameters["role"]), ReqArray("models", "string", roleTc.Parameters["models"])),
				(args, toolCallId, ct, transport, sessionId) =>
				{
					return Task.FromResult(Answer(toolCallId, orchestrator.SetRoleModels(session, Str(args, "role"), StrArray(args, "models"))));
				});
		}

		// The native path needs only the session's own model, so the tool is exposed whenever the
		// role names it. The MediaReader role serves the subagent path alone; when it is missing,
		// that path reports so at call time rather than the tool silently vanishing.
		if (role.Tools.Contains("inspect_media") && registry != null && session != null)
		{
			ToolConfig     mediaTc   = toolConfigs["inspect_media"];
			MediaInspector inspector = new MediaInspector();
			tools.Add(new Tool
			{
				Definition = new ToolDefinition
				{
					Type     = "function",
					Function = new FunctionDefinition
					{
						Name        = "inspect_media",
						Description = mediaTc.Description,
						Parameters  = Params(
							ReqArray("file_paths", "string", mediaTc.Parameters["file_paths"]),
							Opt("max_dimension", "integer", mediaTc.Parameters["max_dimension"]),
							Opt("goal",          "string",           mediaTc.Parameters["goal"]),
							Opt("use_subagent",  "boolean",  mediaTc.Parameters["use_subagent"]))
					}
				},
				Handler = async (args, toolCallId, ct, transport, sessionId, maxOutputTokens) =>
				{
					List<string> filePaths    = StrArray(args, "file_paths");
					int          maxDimension = PixelsOpt(args, "max_dimension") ?? 0;
					string       goal         = Str(args, "goal");
					bool         useSubagent  = BoolOpt(args, "use_subagent") ?? false;

					// Resolved per call: a reload republishes the role as a new object, so a captured one
					// would keep the pre-reload model list.
					Role? mediaRole = roleService?.GetRole("MediaReader");
					return await inspector.InspectAsync(toolCallId, filePaths, maxDimension, goal, useSubagent, mediaRole, registry, session, transport, maxOutputTokens, ct);
				}
			});
		}

		// Web search is available when at least one configured provider resolved an API key from a
		// configured endpoint. The tool spends the cheapest one first; a provider whose key is
		// missing simply is not in the list, so the tool disappears rather than failing at call time.
		if (role.Tools.Contains("internet_search") && session != null)
		{
			List<(WebSearchProvider Provider, string ApiKey, string Model)> searchProviders = WebSearchRegistry.ResolveUsable(settings);
			if (searchProviders.Count > 0)
			{
				ToolConfig    tc        = toolConfigs["internet_search"];
				WebSearchTool webSearch = new WebSearchTool();
				tools.Add(new Tool
				{
					Definition = new ToolDefinition
					{
						Type     = "function",
						Function = new FunctionDefinition
						{
							Name        = "internet_search",
							Description = tc.Description,
							Parameters  = Params(
								Req("query", "string", tc.Parameters["query"]),
								Req("goal",  "string",  tc.Parameters["goal"]))
						}
					},
					Handler = async (args, toolCallId, ct, transport, sessionId, maxOutputTokens) =>
					{
						string query = Str(args, "query");
						string goal  = Str(args, "goal");

						// Providers and the WebSearch role's prompt are resolved per call, from live config.
						List<(WebSearchProvider Provider, string ApiKey, string Model)> liveProviders = WebSearchRegistry.ResolveUsable(settingsService.Settings);
						string systemPrompt = roleService != null ? roleService.SummarizerPrompt("WebSearch") : string.Empty;
						return await webSearch.SearchAsync(toolCallId, liveProviders, systemPrompt, query, goal, session, transport, sessionId, maxOutputTokens, ct);
					}
				});
			}
		}

		if (role.Tools.Contains("assign_work") && orchestrator != null && session != null && onWorkAssigned != null)
		{
			ToolConfig tc = toolConfigs["assign_work"];

			// The effort parameter exists only when the Developer role defines named budget sizes, and
			// its text lists them, so the numbers live in roles.json alone.
			Role?      worker     = roleService?.GetRole("Developer");
			JsonObject assignArgs = worker != null && worker.TurnBudgets.Count > 0
				? Params(Req(kNameArgument, "string", tc.Parameters[kNameArgument]), Req("prompt", "string", tc.Parameters["prompt"]), Opt("effort", "string", $"{tc.Parameters["effort"]} Sizes: {EffortSizes(worker)}."))
				: Params(Req(kNameArgument, "string", tc.Parameters[kNameArgument]), Req("prompt", "string", tc.Parameters["prompt"]));
			tools.Add(new Tool
			{
				Definition = new ToolDefinition
				{
					Type     = "function",
					Function = new FunctionDefinition
					{
						Name        = "assign_work",
						Description = tc.Description,
						Parameters  = assignArgs
					}
				},
				Handler = (args, toolCallId, ct, transport, sessionId, maxOutputTokens) =>
				{
					string prompt = Str(args, "prompt");
					if (string.IsNullOrWhiteSpace(prompt))
					{
						return Task.FromResult(new ToolResult(toolCallId, string.Empty, "Error: assign_work requires a 'prompt'.", 1, 0));
					}

					string effort = Str(args, "effort");
					int    turns  = 0;
					if (!string.IsNullOrWhiteSpace(effort))
					{
						// Sizes come from the Developer role in roles.json, resolved per call so a reload applies.
						Role? live = roleService?.GetRole("Developer");
						if (live == null || !TryEffortTurns(live, effort, out turns))
						{
							return Task.FromResult(new ToolResult(toolCallId, string.Empty, $"Error: effort must be one of: {EffortSizes(live)}. Got '{effort}'.", 1, 0));
						}
					}

					onWorkAssigned();
					return Task.FromResult(Delegate(orchestrator, session, "Developer", Str(args, kNameArgument), prompt, turns, toolCallId, "report"));
				}
			});
		}

		// stop_work is paired with assign_work, so a role that cannot delegate never sees it. It is offered
		// whether or not a delegation loop is running: a tool list that changes mid-conversation throws away
		// the provider's cached prompt. Called with no loop to stop, it says so and changes nothing.
		if (role.Tools.Contains("assign_work") && onStopWork != null)
		{
			ToolConfig tc = toolConfigs["stop_work"];
			tools.Add(new Tool
			{
				Definition = new ToolDefinition
				{
					Type     = "function",
					Function = new FunctionDefinition
					{
						Name        = "stop_work",
						Description = tc.Description,
						Parameters  = Params(
							Req("summary", "string", tc.Parameters["summary"]))
					}
				},
				Handler = (args, toolCallId, ct, transport, sessionId, maxOutputTokens) =>
				{
					// The loop cannot end with work still out: its report would land after the summary that claims to cover it.
					List<string> running = session != null ? session.RunningSubagents() : new List<string>();
					if (running.Count > 0)
					{
						return Task.FromResult(new ToolResult(toolCallId, string.Empty, $"Error: stop_work cannot end the work loop while these subagents are still working: {string.Join(", ", running)}. Do not call stop_work again yet. End your turn with a plain-text reply and no tool calls: you will be told when each report is ready.", 1, 0));
					}

					if (session != null && !session.WorkInProgress)
					{
						return Task.FromResult(new ToolResult(toolCallId, string.Empty, "Error: no work loop is running, so there is nothing for stop_work to end; it ends a loop started with assign_work. Reply in plain text instead.", 1, 0));
					}

					string summary = Str(args, "summary");
					onStopWork();
					return Task.FromResult(new ToolResult(toolCallId, summary, string.Empty, 0, ToolDispatch.EstimateTokens(summary)));
				}
			});
		}

		if (role.Tools.Contains("review_work") && orchestrator != null && session != null)
		{
			ToolConfig tc = toolConfigs["review_work"];
			tools.Add(new Tool
			{
				Definition = new ToolDefinition
				{
					Type     = "function",
					Function = new FunctionDefinition
					{
						Name        = "review_work",
						Description = tc.Description,
						Parameters  = Params(
							Req(kNameArgument, "string", tc.Parameters[kNameArgument]),
							Req(     "prompt", "string",      tc.Parameters["prompt"]))
					}
				},
				Handler = (args, toolCallId, ct, transport, sessionId, maxOutputTokens) =>
				{
					string prompt = Str(args, "prompt");
					if (string.IsNullOrWhiteSpace(prompt))
					{
						return Task.FromResult(new ToolResult(toolCallId, string.Empty, "Error: review_work requires a 'prompt'.", 1, 0));
					}

					return Task.FromResult(Delegate(orchestrator, session, "Reviewer", Str(args, kNameArgument), prompt, 0, toolCallId, "verdict"));
				}
			});
		}

		// The mailbox that assign_work and review_work open: collect_report reads what came back, and
		// continue_work sets a delegate that stopped working again. Both are always offered with either,
		// so the tool list never changes, and refuse when there is nothing for them to do.
		if ((role.Tools.Contains("assign_work") || role.Tools.Contains("review_work")) && orchestrator != null && session != null)
		{
			ToolConfig collectTc = toolConfigs["collect_report"];
			tools.Add(new Tool
			{
				Definition = new ToolDefinition
				{
					Type     = "function",
					Function = new FunctionDefinition
					{
						Name        = "collect_report",
						Description = collectTc.Description,
						Parameters  = Params()
					}
				},
				Handler = (args, toolCallId, ct, transport, sessionId, maxOutputTokens) =>
				{
					return Task.FromResult(CollectReport(session, toolCallId));
				}
			});

			ToolConfig continueTc = toolConfigs["continue_work"];
			tools.Add(new Tool
			{
				Definition = new ToolDefinition
				{
					Type     = "function",
					Function = new FunctionDefinition
					{
						Name        = "continue_work",
						Description = continueTc.Description,
						Parameters  = Params(Opt("message", "string", continueTc.Parameters["message"]))
					}
				},
				Handler = (args, toolCallId, ct, transport, sessionId, maxOutputTokens) =>
				{
					(bool ok, string text) = orchestrator.ContinueDelegate(session, Str(args, "message").Trim());
					return Task.FromResult(ok
						? new ToolResult(toolCallId, text, string.Empty, 0, ToolDispatch.EstimateTokens(text))
						: new ToolResult(toolCallId, string.Empty, $"Error: {text}", 1, 0));
				}
			});
		}

		// Tasks, which a client's --task-role turns on (see RoleService.GetRole). Only a top-level session starts them, so a
		// task never starts tasks of its own.
		if (role.Tools.Contains("start_task") && orchestrator != null && session != null && !session.IsSubagent)
		{
			ToolConfig startTc = toolConfigs["start_task"];
			tools.Add(new Tool
			{
				Definition = new ToolDefinition
				{
					Type     = "function",
					Function = new FunctionDefinition
					{
						Name        = "start_task",
						Description = startTc.Description,
						Parameters  = Params(Req("name", "string", startTc.Parameters["name"]), Req("prompt", "string", startTc.Parameters["prompt"]), Opt("model", "string", startTc.Parameters["model"]))
					}
				},
				Handler = (args, toolCallId, ct, transport, sessionId, maxOutputTokens) =>
				{
					return Task.FromResult(StartTask(orchestrator, session, Str(args, "name"), Str(args, "prompt"), Str(args, "model"), toolCallId));
				}
			});

			ToolConfig collectTc = toolConfigs["collect_tasks"];
			tools.Add(new Tool
			{
				Definition = new ToolDefinition
				{
					Type     = "function",
					Function = new FunctionDefinition
					{
						Name        = "collect_tasks",
						Description = collectTc.Description,
						Parameters  = Params()
					}
				},
				Handler = (args, toolCallId, ct, transport, sessionId, maxOutputTokens) =>
				{
					return Task.FromResult(CollectTasks(session, toolCallId));
				}
			});
		}

		// Left out where no commit can succeed (no repository, or no git identity); the Developer prompt
		// tells it to commit only when the tool is present.
		if (role.Tools.Contains("commit_and_rebase") && GitTools.CommitAvailable)
		{
			ToolConfig tc = toolConfigs["commit_and_rebase"];
			tools.Add(new Tool
			{
				Definition = new ToolDefinition
				{
					Type     = "function",
					Function = new FunctionDefinition
					{
						Name        = "commit_and_rebase",
						Description = tc.Description,
						Parameters  = Params(
							Req("message", "string", tc.Parameters["message"]))
					}
				},
				Handler = async (args, toolCallId, ct, transport, sessionId, maxOutputTokens) =>
				{
					string message = Str(args, "message");
					if (string.IsNullOrWhiteSpace(message))
					{
						return new ToolResult(toolCallId, string.Empty, "Error: commit_and_rebase requires a commit 'message'.", 1, 0);
					}

					(bool ok, string transcript) = await GitTools.CommitAndRebaseAsync(message, ct);
					int tokens                   = Math.Max(1, ToolDispatch.EstimateTokens(transcript));
					if (!ok)
					{
						return new ToolResult(toolCallId, string.Empty, transcript, 1, tokens);
					}

					return new ToolResult(toolCallId, transcript, string.Empty, 0, tokens);
				}
			});
		}

		// Terminators are mutually exclusive; the role declares at most one. task_complete and finish_review are
		// checked by name; return_to_caller is the fallback for any subagent that declares neither. Each maps
		// its own parameter names onto the shared (success, output) callback. The termination status is NOT
		// stamped here: the handler may reject the reply (over the output budget) and keep working, so
		// SessionHandler.NotifyComplete stamps it once, when the reply is actually delivered.
		if (role.Tools.Contains("task_complete") && onTerminate != null)
		{
			ToolConfig tc = toolConfigs["task_complete"];

			// attention is offered only where a client runs tasks (--task-role), so Beast's own tool list stays as it is.
			bool       tasks      = roleService != null && roleService.TaskRole.Length > 0;
			JsonObject finishArgs = tasks
				? Params(
					Req("results_of_review_work", "string",  tc.Parameters["results_of_review_work"]),
					Req(               "summary", "string",                 tc.Parameters["summary"]),
					Req(               "success", "boolean",                tc.Parameters["success"]),
					Opt(      kAttentionArgument, "string",        tc.Parameters[kAttentionArgument]))
				: Params(
					Req("results_of_review_work", "string",  tc.Parameters["results_of_review_work"]),
					Req("summary",                "string",                 tc.Parameters["summary"]),
					Req("success",                "boolean",                tc.Parameters["success"]));
			tools.Add(new Tool
			{
				Definition = new ToolDefinition
				{
					Type     = "function",
					Function = new FunctionDefinition
					{
						Name        = "task_complete",
						Description = tc.Description,
						Parameters  = finishArgs
					}
				},
				Handler = (args, toolCallId, ct, transport, sessionId, maxOutputTokens) =>
				{
					string results   = Str(args, "results_of_review_work");
					bool   success   = BoolOpt(args, "success") ?? true;
					string attention = Str(args, kAttentionArgument).Trim().ToLowerInvariant();
					string report    = WithSummary(Str(args, "summary"), results);
					onTerminate(success, attention == "look" || attention == "act" ? WithAttention(report, attention) : report);
					string ack = "Task marked complete.";
					return Task.FromResult(new ToolResult(toolCallId, ack, string.Empty, 0, ToolDispatch.EstimateTokens(ack)));
				}
			});
		}
		else if (role.Tools.Contains("finish_review") && onTerminate != null)
		{
			ToolConfig tc = toolConfigs["finish_review"];
			tools.Add(new Tool
			{
				Definition = new ToolDefinition
				{
					Type     = "function",
					Function = new FunctionDefinition
					{
						Name        = "finish_review",
						Description = tc.Description,
						Parameters  = Params(
							Req("approved", "boolean", tc.Parameters["approved"]),
							Req("comments", "string",  tc.Parameters["comments"]),
							Req("summary",  "string",   tc.Parameters["summary"]))
					}
				},
				Handler = (args, toolCallId, ct, transport, sessionId, maxOutputTokens) =>
				{
					bool? approved = BoolOpt(args, "approved");
					if (approved == null)
					{
						return Task.FromResult(new ToolResult(toolCallId, string.Empty, "Error: finish_review requires 'approved' to be the boolean true or false.", 1, 0));
					}

					string comments = Str(args, "comments");
					onTerminate(approved.Value, WithSummary(Str(args, "summary"), comments));
					string ack = approved.Value ? "Review approved." : "Review rejected.";
					return Task.FromResult(new ToolResult(toolCallId, ack, string.Empty, 0, ToolDispatch.EstimateTokens(ack)));
				}
			});
		}
		else if (onTerminate != null)
		{
			ToolConfig tc = toolConfigs["return_to_caller"];
			tools.Add(new Tool
			{
				Definition = new ToolDefinition
				{
					Type     = "function",
					Function = new FunctionDefinition
					{
						Name        = "return_to_caller",
						Description = tc.Description,
						Parameters  = Params(
							Req("output",  "string",   tc.Parameters["output"]),
							Req("success", "boolean", tc.Parameters["success"]))
					}
				},
				Handler = (args, toolCallId, ct, transport, sessionId, maxOutputTokens) =>
				{
					string output  = Str(args, "output");
					bool   success = BoolOpt(args, "success") ?? true;
					onTerminate(success, output);
					string ack = "Returned to caller.";
					return Task.FromResult(new ToolResult(toolCallId, ack, string.Empty, 0, ToolDispatch.EstimateTokens(ack)));
				}
			});
		}

		RegisterClientTools(tools, role, roleService);
		return tools.ToArray();
	}

	// The short name assign_work and review_work take for the agent they start, shown in the session tree.
	public const string kNameArgument = "name";

	// Starts a delegate and returns at once; its report comes through the mailbox (collect_report). A name
	// left out is made from the prompt's first line rather than refused, which would cost a turn.
	private static ToolResult Delegate(ISessionOrchestrator orchestrator, Session session, string roleName, string name, string prompt, int turns, string toolCallId, string replyKind)
	{
		string shortName = AgentOrchestrator.SnakeName(name);
		if (shortName.Length == 0)
		{
			int newline = prompt.IndexOf('\n');
			shortName   = AgentOrchestrator.SnakeName(newline >= 0 ? prompt.Substring(0, newline) : prompt);
		}

		(bool ok, string text) = orchestrator.StartDelegate(session, roleName, shortName.Length > 0 ? shortName : "task", prompt, turns);
		string started         = $"{text} has started. It works on its own, and its {replyKind} comes to you when it finishes: end your turn now. You will be told when the {replyKind} is ready, and then call collect_report to read it.";
		return ok
			? new ToolResult(toolCallId,      started,     string.Empty, 0,           ToolDispatch.EstimateTokens(started))
			: new ToolResult(toolCallId, string.Empty, $"Error: {text}", 1, Math.Max(1, ToolDispatch.EstimateTokens(text)));
	}

	// Hands over a delegate's report exactly as it gave it, and empties the mailbox.
	private static ToolResult CollectReport(Session session, string toolCallId)
	{
		Mailbox?   waiting = session.Mailbox;
		Mailbox?   mail    = session.TakeMail();
		ToolResult result;
		if (mail != null)
		{
			result = mail.Success
				? new ToolResult(toolCallId, mail.Report, string.Empty, 0, Math.Max(1, mail.Tokens))
				: new ToolResult(toolCallId, string.Empty, mail.Report, 1, Math.Max(1, ToolDispatch.EstimateTokens(mail.Report)));
		}
		else if (waiting != null)
		{
			result = new ToolResult(toolCallId, string.Empty, $"Error: {waiting.Name} is still working, so there is no report yet. End your turn and wait: you will be told when it is ready.", 1, 0);
		}
		else
		{
			result = new ToolResult(toolCallId, string.Empty, "Error: no report is waiting. Reports arrive from work handed out with assign_work or review_work.", 1, 0);
		}
		return result;
	}

	// A name left out is made from the prompt's first line, as Delegate does, rather than refused.
	private static ToolResult StartTask(ISessionOrchestrator orchestrator, Session session, string name, string prompt, string model, string toolCallId)
	{
		string title = name.Replace('\r', ' ').Replace('\n', ' ').Trim();
		int    line  = prompt.IndexOf('\n');
		title        = title.Length > 0 ? title : (line >= 0 ? prompt.Substring(0, line) : prompt).Trim();
		title        = title.Length > 80 ? title.Substring(0, 80) : title;
		ToolResult result;
		if (string.IsNullOrWhiteSpace(prompt))
		{
			result = new ToolResult(toolCallId, string.Empty, "Error: start_task requires a 'prompt'.", 1, 0);
		}
		else
		{
			(bool ok, string text) = orchestrator.StartTask(session, title, prompt, model.Trim());
			string started         = $"The task {text} has started and works on its own. You are told when it finishes; then call collect_tasks to read its report.";
			result                 = ok
				? new ToolResult(toolCallId,      started,     string.Empty, 0,           ToolDispatch.EstimateTokens(started))
				: new ToolResult(toolCallId, string.Empty, $"Error: {text}", 1, Math.Max(1, ToolDispatch.EstimateTokens(text)));
		}
		return result;
	}

	// Every finished task's report, in the order the tasks started, and the names of those still working. Empties the slots read.
	private static ToolResult CollectTasks(Session session, string toolCallId)
	{
		List<Mailbox> finished = session.TakeTasks();
		List<string>  working  = new List<string>();
		foreach (Mailbox task in session.Tasks)
		{
			working.Add(task.Name);
		}

		StringBuilder text   = new StringBuilder();
		int           tokens = 0;
		foreach (Mailbox task in finished)
		{
			text.Append($"## {task.Name} ({(task.Success ? "finished" : "failed")})\n{task.Report}\n\n");
			tokens += task.Success ? task.Tokens : ToolDispatch.EstimateTokens(task.Report);
		}

		if (working.Count > 0)
		{
			text.Append($"Still working: {string.Join(", ", working)}.");
		}

		string     body   = text.ToString().Trim();
		ToolResult result = finished.Count > 0
			? new ToolResult(toolCallId, body, string.Empty, 0, Math.Max(1, tokens))
			: new ToolResult(toolCallId, string.Empty, working.Count > 0 ? $"Error: no task has finished yet. {body} You are told when one finishes." : "Error: no task reports are waiting. Reports come from tasks started with start_task.", 1, 0);
		return result;
	}

	// bash with run_in_background: a job needs the session it reports back to. Tools built without one (a
	// test, a tool list made for display) have no job to give a notice to, so they say so.
	private static async Task<ToolResult> Background(string toolCallId, string command, int? timeoutSeconds, bool readOnlyUser, Session? session, CancellationToken ct)
	{
		return session != null
			? await ShellTools.BashInBackgroundAsync(toolCallId, command, timeoutSeconds, readOnlyUser, session, ct)
			: new ToolResult(toolCallId, string.Empty, "Error: run_in_background is not available here; run the command without it.", 1, 0);
	}

	// Every tool that ends a subagent's work and returns its reply. A role declares at most one.
	public static bool IsTerminator(string toolName)
	{
		return toolName == "task_complete" || toolName == "finish_review" || toolName == "return_to_caller";
	}

	// The terminators that return a Developer's or Reviewer's report to its caller, and the one-line summary
	// each takes. return_to_caller has none: it answers the small helper jobs, whose answer is the result.
	public const string ReportSummaryArgument = "summary";

	public static bool IsReportTerminator(string toolName)
	{
		return toolName == "task_complete" || toolName == "finish_review";
	}

	// A subagent's report as its caller receives it: the one-line summary first (SummaryPrefix), where a
	// compacted history keeps it, then the full report. A summary left out is taken from the report's first
	// line rather than refused: a refusal costs a turn, and on a forced final turn it can cost them all.
	private static string WithSummary(string summary, string report)
	{
		string line = summary.Trim();
		if (line.Length == 0)
		{
			line        = report.TrimStart();
			int newline = line.IndexOf('\n');
			line        = newline >= 0 ? line.Substring(0, newline) : line;
		}

		line = line.Replace('\r', ' ').Replace('\n', ' ').Trim();
		if (line.Length > MechanicalCompaction.kMaxSummaryChars)
		{
			line = line.Substring(0, MechanicalCompaction.kMaxSummaryChars);
		}

		return $"{MechanicalCompaction.SummaryPrefix}{line}\n\n{report}";
	}

	// task_complete's optional attention: look (the user should see the result) or act (the user must do something). It rides in
	// the report as the line after the summary (AttentionPrefix), which the client's task-report frame reads.
	public const string kAttentionArgument = "attention";
	public const string AttentionPrefix    = "Attention: ";

	private static string WithAttention(string report, string attention)
	{
		int newline = report.IndexOf('\n');
		return newline >= 0
			? $"{report.Substring(0, newline)}\n{AttentionPrefix}{attention}{report.Substring(newline)}"
			: $"{report}\n{AttentionPrefix}{attention}";
	}

	// The attention a report carries on its second line: look, act, or "none".
	public static string ReportAttention(string report)
	{
		string[] lines = report.TrimStart().Split('\n', 3);
		return lines.Length > 1 && lines[1].StartsWith(AttentionPrefix, StringComparison.Ordinal) ? lines[1].Substring(AttentionPrefix.Length).Trim() : "none";
	}

	// The turn count of a named budget size on the role, matched case-insensitively.
	private static bool TryEffortTurns(Role role, string effort, out int turns)
	{
		bool found = false;
		turns      = 0;
		foreach ((string name, int budget) in role.TurnBudgets)
		{
			if (string.Equals(name, effort.Trim(), StringComparison.OrdinalIgnoreCase))
			{
				turns = budget;
				found = true;
			}
		}
		return found;
	}

	// "small = 30 turns, large = 120 turns" for a role's named budget sizes; empty when it has none.
	private static string EffortSizes(Role? role)
	{
		List<string> sizes = new List<string>();
		if (role != null)
		{
			foreach ((string name, int budget) in role.TurnBudgets)
			{
				sizes.Add($"{name} = {budget} turns");
			}
		}
		return string.Join(", ", sizes);
	}

	// Registers a tool in the list, wrapping the handler with MeasureRawResult so output is always
	// fit to the caller's token budget. Used only for tools whose handlers return raw ToolResults.
	// The role's tools that the agent does not have but a roles file defines in client_tools. A call goes to the client as
	// {"kind":"client-tool","sessionId","name","arguments"} and answers "OK" at once. Every parameter is a required string. A
	// client tool named like a built-in one is ignored.
	private static void RegisterClientTools(List<Tool> tools, Role role, RoleService? roleService)
	{
		Dictionary<string, ToolConfig> builtIn = ToolService.Defaults();
		foreach (string name in role.Tools)
		{
			if (roleService != null && !builtIn.ContainsKey(name) && roleService.ClientTools.TryGetValue(name, out ToolConfig? config))
			{
				List<JsonObject> parameters = new List<JsonObject>();
				foreach ((string parameter, string text) in config.Parameters)
				{
					parameters.Add(Req(parameter, "string", text));
				}

				string tool = name;
				Register(tools, tool, config.Description, Params(parameters.ToArray()),
					(args, toolCallId, ct, transport, sessionId) =>
					{
						JsonObject frame = new JsonObject { ["kind"] = "client-tool", ["sessionId"] = sessionId, ["name"] = tool, ["arguments"] = args.DeepClone() };
						transport.Config(sessionId, frame.ToJsonString());
						return Task.FromResult(new ToolResult(toolCallId, "OK", string.Empty, 0, 1));
					});
			}
		}
	}

	// A tool's text answer: one that starts with "Error:" is a failure.
	private static ToolResult Answer(string toolCallId, string text)
	{
		bool failed = text.StartsWith("Error:", StringComparison.Ordinal);
		return failed
			? new ToolResult(toolCallId, string.Empty,         text, 1, Math.Max(1, ToolDispatch.EstimateTokens(text)))
			: new ToolResult(toolCallId,         text, string.Empty, 0,              ToolDispatch.EstimateTokens(text));
	}

	private static void Register(List<Tool> tools, string name, string description, JsonObject parameters, Func<JsonObject, string, CancellationToken, ITransportServer, string, Task<ToolResult>> handler)
	{
		tools.Add(new Tool
		{
			Definition = new ToolDefinition
			{
				Type     = "function",
				Function = new FunctionDefinition { Name = name, Description = description, Parameters = parameters }
			},
			Handler = async (args, toolCallId, ct, transport, sessionId, maxOutputTokens) =>
			{
				ToolResult raw = await handler(args, toolCallId, ct, transport, sessionId);
				return ToolDispatch.MeasureRawResult(raw, maxOutputTokens);
			}
		});
	}

	private static JsonObject Params(params JsonObject[] props)
	{
		JsonObject properties = new();
		JsonArray  required   = new();

		foreach (JsonObject prop in props)
		{
			string name       = (string)prop["_name"]!;
			bool   isRequired = (bool)prop["_required"]!;
			prop.Remove("_name");
			prop.Remove("_required");
			properties[name] = prop;
			if (isRequired)
			{
				required.Add((JsonNode)name);
			}
		}

		JsonObject schema = new()
		{
			["type"]       = "object",
			["properties"] = properties
		};

		if (required.Count > 0)
		{
			schema["required"] = required;
		}

		return schema;
	}

	private static JsonObject Req(string name, string type, string description)
	{
		return new JsonObject { ["_name"] = name, ["_required"] = true, ["type"] = type, ["description"] = description };
	}

	private static JsonObject Opt(string name, string type, string description)
	{
		return new JsonObject { ["_name"] = name, ["_required"] = false, ["type"] = type, ["description"] = description };
	}

	private static JsonObject OptArray(string name, string itemType, string description)
	{
		return new JsonObject { ["_name"] = name, ["_required"] = false, ["type"] = "array", ["items"] = new JsonObject { ["type"] = itemType }, ["description"] = description };
	}

	private static JsonObject ReqArray(string name, string itemType, string description)
	{
		return new JsonObject { ["_name"] = name, ["_required"] = true, ["type"] = "array", ["items"] = new JsonObject { ["type"] = itemType }, ["description"] = description };
	}

	// The strings of an array argument; empty when it is missing or not an array.
	private static List<string> StrArray(JsonObject args, string key)
	{
		List<string> values = new List<string>();
		if (args.TryGetPropertyValue(key, out JsonNode? node) && node is JsonArray array)
		{
			foreach (JsonNode? item in array)
			{
				if (item != null)
				{
					values.Add(item.ToString());
				}
			}
		}
		return values;
	}

	private static string Str(JsonObject args, string key)
	{
		if (args.TryGetPropertyValue(key, out JsonNode? node) && node != null)
		{
			return node.ToString();
		}

		return string.Empty;
	}

	private static int? IntOpt(JsonObject args, string key)
	{
		if (args.TryGetPropertyValue(key, out JsonNode? node) && node != null && int.TryParse(node.ToString(), out int v))
		{
			return v;
		}

		return null;
	}

	// A pixel count however the model spelled it: "1024", 1024, "1024px" and "1024.0" all read as 1024.
	// Null when the argument is missing or holds no digits.
	private static int? PixelsOpt(JsonObject args, string key)
	{
		int? pixels = null;
		if (args.TryGetPropertyValue(key, out JsonNode? node) && node != null)
		{
			string text  = node.ToString();
			int    start = 0;
			while (start < text.Length && !char.IsAsciiDigit(text[start]))
			{
				start++;
			}

			int stop = start;
			while (stop < text.Length && char.IsAsciiDigit(text[stop]))
			{
				stop++;
			}

			if (int.TryParse(text.AsSpan(start, stop - start), out int value))
			{
				pixels = value;
			}
		}
		return pixels;
	}

	// Returns null when the argument is missing or not a parseable boolean, so callers can surface a malformed
	// value loudly instead of having it silently collapse to false.
	private static bool? BoolOpt(JsonObject args, string key)
	{
		if (args.TryGetPropertyValue(key, out JsonNode? node) && node != null && bool.TryParse(node.ToString(), out bool v))
		{
			return v;
		}

		return null;
	}
}