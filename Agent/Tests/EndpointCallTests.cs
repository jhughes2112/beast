using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

// call_endpoint against a local server: the key goes in the header and never in the result, JSON comes back as text, a binary
// reply is saved in the workspace, files go up as a form, and the refusals happen before any request.
public static class EndpointCallTests
{
	public static async Task TestAsync(TestContext ctx)
	{
		ctx.Log("  EndpointCallTests");
		TcpListener probe = new TcpListener(IPAddress.Loopback, 0);
		probe.Start();
		int port = ((IPEndPoint)probe.LocalEndpoint).Port;
		probe.Stop();

		List<string> seen     = new List<string>();
		HttpListener listener = new HttpListener();
		listener.Prefixes.Add($"http://127.0.0.1:{port}/");
		listener.Start();
		using CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
		Task serving                      = ServeAsync(listener, seen, cts.Token);

		string previous = Environment.CurrentDirectory;
		string root     = Path.Combine(previous, $"beast-endpointtest-{Guid.NewGuid():N}");
		try
		{
			Directory.CreateDirectory(root);
			File.WriteAllText(Path.Combine(root, "cat.png"), "fake image");
			Directory.SetCurrentDirectory(root);
			Sandbox.Initialize(root);
			await CallsAsync(ctx, port, seen, cts.Token);
		}
		finally
		{
			Directory.SetCurrentDirectory(previous);
			Sandbox.Initialize(previous);
			listener.Stop();
			cts.Cancel();
			await serving;
			Directory.Delete(root, true);
		}
	}

	private static async Task CallsAsync(TestContext ctx, int port, List<string> seen, CancellationToken ct)
	{
		BeastSettings settings = new BeastSettings();
		settings.Providers.Add(new ProviderConfig { BaseUrl = $"http://127.0.0.1:{port}/v1/", ApiKey = "sk-secret-123" });
		string name = $"127.0.0.1:{port}";

		List<(string name, string baseUrl, string key)> endpoints = EndpointCall.Endpoints(settings);
		ctx.Assert(endpoints.Count == 1 && endpoints[0].name == name && endpoints[0].baseUrl == $"http://127.0.0.1:{port}/v1", "Endpoint: named by host and port, the base URL without its last slash");

		ToolResult json = await EndpointCall.CallAsync("e1", settings, name, "", "/images/generations", JsonNode.Parse("{\"prompt\":\"a cat\"}"), null, "", ct);
		ctx.Assert(json.ExitCode == 0 && json.StdOut.Contains("\"created\"", StringComparison.Ordinal), $"Endpoint: a JSON reply comes back as the result — {json.StdOut} {json.StdErr}");
		ctx.Assert(seen.Count > 0 && seen[0] == "POST /v1/images/generations Bearer sk-secret-123 application/json {\"prompt\":\"a cat\"}", $"Endpoint: POST by default, the key as a bearer token, the body as JSON — {Last(seen)}");
		ctx.Assert(!json.StdOut.Contains("sk-secret", StringComparison.Ordinal), "Endpoint: the key is never in the result");

		ToolResult image = await EndpointCall.CallAsync("e2", settings, name, "post", "speech", JsonNode.Parse("{\"input\":\"hi\"}"), null, "out/hello.wav", ct);
		ctx.Assert(image.ExitCode == 0 && image.StdOut == $"Saved the reply to {Path.Combine("out", "hello.wav")} (audio/wav, 4 bytes).", $"Endpoint: a binary reply is saved where asked — {image.StdOut} {image.StdErr}");
		ctx.AssertEqual("RIFF", File.Exists("out/hello.wav") ? File.ReadAllText("out/hello.wav") : "", "Endpoint: the saved file holds the reply");

		ToolResult named = await EndpointCall.CallAsync("e3", settings, name, "POST", "speech", null, null, "", ct);
		ctx.Assert(named.ExitCode == 0 && File.Exists("endpoint-reply.wav"), $"Endpoint: without save_to, the reply is named for its type — {named.StdOut} {named.StdErr}");

		JsonObject files = new JsonObject { ["image"] = "cat.png" };
		ToolResult form  = await EndpointCall.CallAsync("e4", settings, name, "POST", "images/edits", JsonNode.Parse("{\"prompt\":\"add a hat\",\"n\":2}"), files, "", ct);
		string     sent  = Last(seen);
		ctx.Assert(form.ExitCode == 0 && sent.Contains("multipart/form-data", StringComparison.Ordinal) && sent.Contains("add a hat", StringComparison.Ordinal)
			&& sent.Contains("name=n", StringComparison.Ordinal) && sent.Contains("filename=cat.png", StringComparison.Ordinal) && sent.Contains("fake image", StringComparison.Ordinal),
			$"Endpoint: files go up as a form, with the body's values as fields — {sent}");

		ToolResult failed = await EndpointCall.CallAsync("e5", settings, name, "GET", "missing", null, null, "", ct);
		ctx.Assert(failed.ExitCode != 0 && failed.StdErr.StartsWith("Error: HTTP 404: no such path", StringComparison.Ordinal), $"Endpoint: an HTTP error is an error, with its body — {failed.StdErr}");

		int        before  = seen.Count;
		ToolResult unknown = await EndpointCall.CallAsync("e6", settings, "elsewhere:1", "POST", "x",                      null, null, "",              ct);
		ToolResult whole   = await EndpointCall.CallAsync("e7", settings,          name, "POST", "https://evil.example/x", null, null, "",              ct);
		ToolResult outside = await EndpointCall.CallAsync("e8", settings,          name, "POST", "speech",                 null, null, "../escape.wav", ct);
		ToolResult unread  = await EndpointCall.CallAsync("e9", settings, name, "POST", "images/edits", null, new JsonObject { ["image"] = "../../etc/passwd" }, "", ct);
		ctx.Assert(unknown.ExitCode != 0 && unknown.StdErr.Contains("no endpoint is named 'elsewhere:1'", StringComparison.Ordinal), $"Endpoint: an unknown endpoint is refused — {unknown.StdErr}");
		ctx.Assert(                       whole.ExitCode != 0 && whole.StdErr.Contains("not a whole URL", StringComparison.Ordinal), $"Endpoint: a whole URL as the path is refused — {whole.StdErr}");
		ctx.Assert(             outside.ExitCode != 0 && outside.StdErr.Contains("outside the workspace", StringComparison.Ordinal), $"Endpoint: save_to outside the workspace is refused — {outside.StdErr}");
		ctx.Assert(               unread.ExitCode != 0 && unread.StdErr.Contains("outside the workspace", StringComparison.Ordinal), $"Endpoint: a file outside the workspace is not uploaded — {unread.StdErr}");
		ctx.AssertEqual(before, seen.Count, "Endpoint: a refused call sends no request");

		BeastSettings oauth = new BeastSettings();
		oauth.Providers.Add(new ProviderConfig { BaseUrl = "claude-dash-p", ApiKey = "" });
		ctx.AssertEqual(0, EndpointCall.Endpoints(oauth).Count, "Endpoint: a CLI endpoint is not offered");
	}

	private static string Last(List<string> seen)
	{
		return seen.Count > 0 ? seen[seen.Count - 1] : "";
	}

	// Records each request as "METHOD path auth type body" and answers by path.
	private static async Task ServeAsync(HttpListener listener, List<string> seen, CancellationToken ct)
	{
		while (listener.IsListening && !ct.IsCancellationRequested)
		{
			HttpListenerContext? context = null;
			try
			{
				context = await listener.GetContextAsync();
			}
			catch (Exception ex) when (ex is HttpListenerException || ex is ObjectDisposedException)
			{
				context = null;
			}

			if (context != null)
			{
				using StreamReader reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
				string body               = await reader.ReadToEndAsync(ct);
				string path               = context.Request.Url!.AbsolutePath;
				string type               = (context.Request.ContentType ?? "").Split(';')[0];
				seen.Add($"{context.Request.HttpMethod} {path} {context.Request.Headers["Authorization"]} {(type == "multipart/form-data" ? context.Request.ContentType : type)} {body}".Trim());
				(int status, string replyType, string reply) = path switch
				{
					"/v1/images/generations" => (200, "application/json", "{\"created\":1,\"data\":[]}"),
					"/v1/images/edits"       => (200, "application/json", "{\"created\":2}"),
					"/v1/speech"             => (200, "audio/wav",        "RIFF"),
					_                        => (404, "text/plain",       "no such path"),
				};

				byte[] bytes                 = Encoding.UTF8.GetBytes(reply);
				context.Response.StatusCode  = status;
				context.Response.ContentType = replyType;
				await context.Response.OutputStream.WriteAsync(bytes, ct);
				context.Response.Close();
			}
		}
	}
}