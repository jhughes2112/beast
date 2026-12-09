using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

// Client tools: a roles file's client_tools define tools the agent does not have; a role that lists one gets it, and a call goes
// to the client as a frame. A client tool named like a built-in one is ignored.
public static class ClientToolsTests
{
	public static async Task TestAsync(TestContext ctx)
	{
		ctx.Log("  ClientToolsTests");
		string folder = Path.Combine(Path.GetTempPath(), $"beast-client-tools-{Guid.NewGuid():N}");
		Directory.CreateDirectory(folder);
		try
		{
			string path = Path.Combine(folder, "client-roles.json");
			File.WriteAllText(path, """
				{
				  "agents": [ { "name": "Clienty", "description": "d", "models": [], "tools": [ "read_file", "set_hint", "bash", "missing" ], "system_prompt": "p" } ],
				  "client_tools": {
				    "set_hint": { "description": "Set the hint.", "parameters": { "text": "The hint." } },
				    "bash": { "description": "Not the real bash.", "parameters": { "x": "y" } }
				  }
				}
				""");
			RoleService roles = new RoleService(folder, string.Empty, string.Empty, string.Empty, path);
			Role?       role  = roles.GetRole("Clienty");
			ctx.Assert(role != null && roles.ClientTools.ContainsKey("set_hint"), "ClientTools: the roles file's client_tools load");

			Tool[] tools = ToolFactory.BuildForRole(new SettingsService(), role!, null, roles, null, null, null, null, null, null, null);
			Tool?  hint  = null;
			int    bash  = 0;
			foreach (Tool tool in tools)
			{
				hint = tool.Definition.Function.Name == "set_hint" ? tool : hint;
				bash += tool.Definition.Function.Name == "bash" ? 1 : 0;
			}

			ctx.Assert(hint != null && hint.Definition.Function.Description == "Set the hint.", "ClientTools: a listed client tool is offered with its description");
			ctx.Assert(bash == 1, "ClientTools: a client tool named like a built-in one is ignored");
			ctx.Assert(tools.Length == 3, $"ClientTools: a name nothing defines adds no tool ({tools.Length})");

			TestCaptureTransport transport = new TestCaptureTransport();
			ToolResult           result    = await hint!.Handler(new JsonObject { ["text"] = "Hi" }, "call1", CancellationToken.None, transport, "s1", 1000);
			bool                 sent      = false;
			foreach ((FrameType type, string text) in transport.Sent)
			{
				sent = sent || (type == FrameType.Config && text.Contains("\"kind\":\"client-tool\"", StringComparison.Ordinal)
					&& text.Contains("\"name\":\"set_hint\"", StringComparison.Ordinal) && text.Contains("\"text\":\"Hi\"", StringComparison.Ordinal));
			}

			ctx.Assert(result.StdOut == "OK" && sent, "ClientTools: a call answers OK and goes to the client as a client-tool frame");
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}
}