using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

// call_endpoint: an HTTP request to one of the configured model endpoints, made for the model, which cannot read the keys (the
// sandbox seals the settings). The Agent adds the base URL and the key; the model gives the method, the path, a JSON body, files
// to upload and where to save a binary reply. An endpoint is named by its base URL's host and port, such as peachy.local:8000.
// Only HTTP endpoints with a plain key are offered: subscriptions sign in another way.
public static class EndpointCall
{
	private const int kMaxText = 30000;

	private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };

	// The names in the tool's description, fixed by the first build in this process, so a session's tool list stays stable.
	private static string? _described;

	// The configured HTTP endpoints, auto ones first, as (name, base URL, key).
	public static List<(string name, string baseUrl, string key)> Endpoints(BeastSettings settings)
	{
		List<(string name, string baseUrl, string key)> endpoints = new List<(string name, string baseUrl, string key)>();
		foreach (AutoProviderConfig auto in settings.Auto)
		{
			Add(endpoints, auto.BaseUrl, auto.ApiKey, auto.AccessToken != null);
		}

		foreach (ProviderConfig manual in settings.Providers)
		{
			Add(endpoints, manual.BaseUrl, manual.ApiKey, false);
		}

		return endpoints;
	}

	private static void Add(List<(string name, string baseUrl, string key)> endpoints, string baseUrl, string key, bool oauth)
	{
		bool web  = Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
		bool seen = false;
		foreach ((string name, string _, string _) in endpoints)
		{
			seen = seen || (uri != null && name == uri.Authority);
		}

		if (web && !oauth && !seen)
		{
			endpoints.Add((uri!.Authority, baseUrl.TrimEnd('/'), key));
		}
	}

	// The tool description's list of endpoint names, as the first call in this process found them.
	public static string Described(BeastSettings settings)
	{
		if (_described == null)
		{
			List<string> names = new List<string>();
			foreach ((string name, string baseUrl, string _) in Endpoints(settings))
			{
				names.Add($"{name} ({baseUrl})");
			}

			_described = names.Count > 0 ? string.Join(", ", names) : "none are configured";
		}

		return _described;
	}

	public static async Task<ToolResult> CallAsync(string toolCallId, BeastSettings settings, string endpointName, string method, string path, JsonNode? body, JsonObject? files, string saveTo, CancellationToken ct)
	{
		(string name, string baseUrl, string key)? endpoint = null;
		foreach ((string name, string baseUrl, string key) candidate in Endpoints(settings))
		{
			endpoint = candidate.name.Equals(endpointName.Trim(), StringComparison.OrdinalIgnoreCase) ? candidate : endpoint;
		}

		string     verb = method.Trim().Length > 0 ? method.Trim().ToUpperInvariant() : "POST";
		ToolResult result;
		if (endpoint == null)
		{
			result = Failed(toolCallId, $"Error: no endpoint is named '{endpointName}'. The configured endpoints: {Described(settings)}.");
		}
		else if (path.Contains("://", StringComparison.Ordinal))
		{
			result = Failed(toolCallId, "Error: path is the part after the endpoint's base URL, such as /images/generations, not a whole URL.");
		}
		else if (saveTo.Trim().Length > 0 && Sandbox.Confine(saveTo.Trim(), true, false).Path == null)
		{
			// Checked before the request, which may cost money, rather than after it.
			result = Failed(toolCallId, Sandbox.Confine(saveTo.Trim(), true, false).Error);
		}
		else
		{
			string url = $"{endpoint.Value.baseUrl}/{path.TrimStart('/')}";
			result     = await SendAsync(toolCallId, endpoint.Value.baseUrl, endpoint.Value.key, verb, url, body, files, saveTo, ct);
		}

		return result;
	}

	private static async Task<ToolResult> SendAsync(string toolCallId, string baseUrl, string key, string verb, string url, JsonNode? body, JsonObject? files, string saveTo, CancellationToken ct)
	{
		ToolResult result;
		try
		{
			HttpResponseMessage response;
			try
			{
				response = await Http.SendAsync(Request(baseUrl, key, verb, url, body, files), HttpCompletionOption.ResponseHeadersRead, ct);
			}
			catch (HttpRequestException) when (url.Contains("host.docker.internal", StringComparison.OrdinalIgnoreCase))
			{
				// A native run reaches a server on this machine at localhost, as ProtocolProxy does.
				string local = url.Replace("host.docker.internal", "localhost", StringComparison.OrdinalIgnoreCase);
				response     = await Http.SendAsync(Request(baseUrl, key, verb, local, body, files), HttpCompletionOption.ResponseHeadersRead, ct);
			}

			using (response)
			{
				result = await ReplyAsync(toolCallId, response, saveTo, ct);
			}
		}
		catch (Exception ex) when (ex is HttpRequestException || ex is IOException || ex is ArgumentException || ex is InvalidOperationException)
		{
			result = Failed(toolCallId, $"Error: the request did not complete: {ex.Message}");
		}
		catch (TaskCanceledException) when (!ct.IsCancellationRequested)
		{
			result = Failed(toolCallId, "Error: the endpoint did not answer within 15 minutes.");
		}

		return result;
	}

	// The request with the key the endpoint expects: x-api-key for Anthropic, a bearer token for the rest. Files make it a
	// multipart form, with the body's top-level values as text fields.
	private static HttpRequestMessage Request(string baseUrl, string key, string verb, string url, JsonNode? body, JsonObject? files)
	{
		HttpRequestMessage request = new HttpRequestMessage(new HttpMethod(verb), url);
		if (key.Length > 0 && baseUrl.Contains("anthropic.com", StringComparison.OrdinalIgnoreCase))
		{
			request.Headers.Add("x-api-key",                  key);
			request.Headers.Add("anthropic-version", "2023-06-01");
		}
		else if (key.Length > 0)
		{
			request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
		}

		if (files != null && files.Count > 0)
		{
			MultipartFormDataContent form = new MultipartFormDataContent();
			if (body is JsonObject fields)
			{
				foreach ((string fieldName, JsonNode? fieldValue) in fields)
				{
					form.Add(new StringContent(fieldValue is JsonValue value && value.TryGetValue(out string? text) ? text : fieldValue?.ToJsonString() ?? ""), fieldName);
				}
			}

			foreach ((string fileField, JsonNode? filePath) in files)
			{
				string           path       = Confined(filePath?.ToString() ?? "", false);
				ByteArrayContent content    = new ByteArrayContent(File.ReadAllBytes(path));
				content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
				form.Add(content, fileField, Path.GetFileName(path));
			}

			request.Content = form;
		}
		else if (body != null && verb != "GET")
		{
			request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
		}

		return request;
	}

	// JSON or text comes back as the result; anything else is saved under the workspace, at saveTo or a name from its type.
	private static async Task<ToolResult> ReplyAsync(string toolCallId, HttpResponseMessage response, string saveTo, CancellationToken ct)
	{
		string     type    = response.Content.Headers.ContentType?.MediaType ?? "";
		bool       textual = type.Length == 0 || type.StartsWith("text/", StringComparison.Ordinal) || type.Contains("json", StringComparison.Ordinal) || type.Contains("xml", StringComparison.Ordinal);
		int        status  = (int)response.StatusCode;
		ToolResult result;
		if (textual || !response.IsSuccessStatusCode)
		{
			string text = await response.Content.ReadAsStringAsync(ct);
			text        = text.Length > kMaxText ? $"{text.Substring(0, kMaxText)}\n[cut at {kMaxText} characters]" : text;
			result      = response.IsSuccessStatusCode
				? new ToolResult(toolCallId, text, string.Empty, 0, Math.Max(1, ToolDispatch.EstimateTokens(text)))
				: Failed(toolCallId, $"Error: HTTP {status}: {text}");
		}
		else
		{
			string target = Confined(saveTo.Trim().Length > 0 ? saveTo.Trim() : $"endpoint-reply{Extension(type)}", true);
			Directory.CreateDirectory(Path.GetDirectoryName(target) ?? ".");
			using (FileStream file = File.Create(target))
			{
				await response.Content.CopyToAsync(file, ct);
			}

			string saved = $"Saved the reply to {Path.GetRelativePath(Environment.CurrentDirectory, target)} ({type}, {new FileInfo(target).Length} bytes).";
			result       = new ToolResult(toolCallId, saved, string.Empty, 0, ToolDispatch.EstimateTokens(saved));
		}

		return result;
	}

	private static string Confined(string path, bool write)
	{
		(string? resolved, string error) = Sandbox.Confine(path, write, false);
		if (resolved == null)
		{
			throw new ArgumentException(error.StartsWith("Error: ", StringComparison.Ordinal) ? error.Substring("Error: ".Length) : error);
		}

		return resolved;
	}

	private static string Extension(string type)
	{
		return type switch
		{
			"image/png"   => ".png",
			"image/jpeg"  => ".jpg",
			"image/webp"  => ".webp",
			"audio/mpeg"  => ".mp3",
			"audio/wav"   => ".wav",
			"audio/x-wav" => ".wav",
			"video/mp4"   => ".mp4",
			_             => ".bin",
		};
	}

	private static ToolResult Failed(string toolCallId, string text)
	{
		return new ToolResult(toolCallId, string.Empty, text, 1, Math.Max(1, ToolDispatch.EstimateTokens(text)));
	}
}