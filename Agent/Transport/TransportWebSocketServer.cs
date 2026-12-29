using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

// WebSocket server transport for the Agent.  Listens on the given port, accepts exactly one client,
// and exposes the ITransportServer interface for the orchestrator.
public class TransportWebSocketServer : ITransportServer, IAsyncDisposable
{
	private readonly int                     _port;
	private          HttpListener            _listener = new HttpListener();
	private          WebSocket?              _ws;
	private readonly Channel<string>         _frames   = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
	private readonly Channel<string>         _outbound = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
	private          Task?                   _writeTask;
	private readonly CancellationTokenSource _cts = new CancellationTokenSource();

	public TransportWebSocketServer(int port)
	{
		_port = port;
	}

	// Registers the http://*:{port}/ URL ACL via an elevated netsh call (UAC prompt).
	// Returns true if the ACL was added successfully, false if the user cancelled.
	private bool EnsureUrlAcl()
	{
		ProcessStartInfo psi = new ProcessStartInfo
		{
			FileName        = "netsh",
			Arguments       = $"http add urlacl url=http://*:{_port}/ user=Everyone",
			Verb            = "runas",
			UseShellExecute = true,
			CreateNoWindow  = true,
			WindowStyle     = ProcessWindowStyle.Hidden,
		};
		try
		{
			using Process p = Process.Start(psi)!;
			p.WaitForExit();
			return p.ExitCode == 0;
		}
		catch (Win32Exception)
		{
			return false;
		}
	}

	// Starts listening, accepts the first client, begins the receive loop.
	// Blocks until a client connects.
	public async Task AcceptAsync(CancellationToken cancellationToken)
	{
		_listener.Prefixes.Add($"http://*:{_port}/");
		try
		{
			_listener.Start();
		}
		catch (HttpListenerException ex) when (ex.ErrorCode == 5 && OperatingSystem.IsWindows())
		{
			Console.Error.WriteLine("[ws-server] Access denied â€” requesting URL ACL registration (UAC prompt)...");
			if (!EnsureUrlAcl())
			{
				throw new InvalidOperationException($"Could not register URL ACL for port {_port}. User cancelled UAC prompt.");
			}
			// The failed Start() leaves the listener in a broken state; replace it.
			_listener = new HttpListener();
			_listener.Prefixes.Add($"http://*:{_port}/");
			_listener.Start();
		}
		Console.Error.WriteLine($"[ws-server] Listening on port {_port}");

		// SIGTERM before a client connects stops the wait too.
		HttpListenerContext ctx = await _listener.GetContextAsync().WaitAsync(cancellationToken);
		if (!ctx.Request.IsWebSocketRequest)
		{
			ctx.Response.StatusCode = 400;
			ctx.Response.Close();
			throw new InvalidOperationException("Non-WebSocket connection rejected.");
		}

		HttpListenerWebSocketContext wsCtx = await ctx.AcceptWebSocketAsync(null);
		_ws = wsCtx.WebSocket;
		Console.Error.WriteLine($"[ws-server] Client connected from {ctx.Request.RemoteEndPoint}");

		_          = RecvLoop(_cts.Token);
		_writeTask = WriteLoop(_cts.Token);
	}

	private async Task RecvLoop(CancellationToken token)
	{
		byte[] buf = new byte[65536];
		System.Collections.Generic.List<byte> msg = new System.Collections.Generic.List<byte>(65536);
		try
		{
			while (!token.IsCancellationRequested && _ws != null && _ws.State == WebSocketState.Open)
			{
				WebSocketReceiveResult result = await _ws.ReceiveAsync(new ArraySegment<byte>(buf), token);
				if (result.MessageType == WebSocketMessageType.Close)
				{
					break;
				}

				// Accumulate fragments until EndOfMessage so large messages arrive intact.
				msg.AddRange(new ArraySegment<byte>(buf, 0, result.Count));
				if (!result.EndOfMessage)
				{
					continue;
				}

				string text = Encoding.UTF8.GetString(msg.ToArray());
				msg.Clear();
				_frames.Writer.TryWrite(text);
			}
		}
		catch (OperationCanceledException) { }
		catch (Exception ex)
		{
			Console.Error.WriteLine($"[ws-server] RecvLoop error: {ex}");
			try
			{ Error("", $"WebSocket receive error: {ex}"); }
			catch { }
		}
		_frames.Writer.TryComplete();
	}

	private void Send(FrameType type, string sessionId, string text)
	{
		// Wire format: N|sessionId|content (empty sessionId produces N||content for orchestrator frames).
		_outbound.Writer.TryWrite($"{(byte)type}|{sessionId}|{text}");
	}

	public void Output(string sessionId, string text)
	{
		Send(FrameType.Output, sessionId, text);
	}

	public void Error(string sessionId, string text)
	{
		Send(FrameType.Error, sessionId, text);
	}

	public void Alert(string sessionId, string text)
	{
		Send(FrameType.Alert, sessionId, text);
	}

	public void Status(string sessionId, string text)
	{
		Send(FrameType.Status, sessionId, text);
	}

	public void Thinking(string sessionId, string text)
	{
		Send(FrameType.Thinking, sessionId, text);
	}

	public void System(string sessionId, string text)
	{
		Send(FrameType.System, sessionId, text);
	}

	public void User(string sessionId, string text)
	{
		Send(FrameType.User, sessionId, text);
	}

	public void Debug(string sessionId, string text)
	{
		Send(FrameType.Debug, sessionId, text);
	}

	// Hand-built node instead of an anonymous type: anonymous types have no source-generated
	// metadata and would need the reflection serializer, which Native AOT does not have.
	public void Stats(string sessionId, string model, string role, int promptTokens, int completionTokens, decimal totalCost, int maxContext, int contextTokens, int cachedTokens, long workedMs)
	{
		Send(FrameType.Stats, sessionId, new JsonObject
		{
			["model"]            = model,
			["role"]             = role,
			["promptTokens"]     = promptTokens,
			["completionTokens"] = completionTokens,
			["totalCost"]        = totalCost,
			["maxContext"]       = maxContext,
			["contextTokens"]    = contextTokens,
			["cachedTokens"]     = cachedTokens,
			["workedMs"]         = workedMs,
			["runToolCalls"]     = RunTotals.ToolCalls,
			["runOutputTokens"]  = RunTotals.OutputTokens
		}.ToJsonString());
	}

	public void Completions(string sessionId, string json)
	{
		Send(FrameType.Completions, sessionId, json);
	}

	public void Config(string sessionId, string json)
	{
		Send(FrameType.Config, sessionId, json);
	}

	public void Idle(string sessionId, bool subagent)
	{
		Send(FrameType.Idle, sessionId, subagent ? "subagent" : string.Empty);
	}

	public void Busy(string sessionId)
	{
		Send(FrameType.Busy, sessionId, string.Empty);
	}

	public void Activity(string sessionId, string kind, int processes)
	{
		Send(FrameType.Activity, sessionId, $"{kind} {processes}");
	}

	public void ToolCallWithId(string sessionId, string callId, string text)
	{
		Send(FrameType.ToolCall, sessionId, callId + "\x01" + text);
	}

	public void ToolResponseWithId(string sessionId, ToolResult result)
	{
		Send(FrameType.ToolResponse, sessionId, result.Id + "\x01" + result.ExitCode + "\x01" + result.StdOut + "\x01" + result.StdErr);
	}

	public void SessionAnnounce(string sessionId, string json)
	{
		Send(FrameType.SessionAnnounce, sessionId, json);
	}

	public void SessionActivate(string sessionId)
	{
		Send(FrameType.SessionActivate, sessionId, string.Empty);
	}

	public void SessionStatus(string sessionId, string status)
	{
		Send(FrameType.SessionStatus, sessionId, status);
	}

	public void PendingQueue(string sessionId, string[] lines)
	{
		Send(FrameType.PendingQueue, sessionId, string.Join("\n", lines));
	}

	public void Unqueued(string sessionId, string text)
	{
		Send(FrameType.Unqueued, sessionId, text);
	}

	public void StreamStart(string sessionId, string tag)
	{
		Send(FrameType.StreamStart, sessionId, tag);
	}

	public void StreamChunk(string sessionId, string chunk)
	{
		Send(FrameType.StreamChunk, sessionId, chunk);
	}

	public void StreamEnd(string sessionId, string tag)
	{
		Send(FrameType.StreamEnd, sessionId, tag);
	}

	// One failed send loses that frame, never the loop: a loop that ended here left the agent taking input and doing the work
	// while the client heard nothing more, which looks like a hang.
	private async Task WriteLoop(CancellationToken token)
	{
		try
		{
			while (await _outbound.Reader.WaitToReadAsync(token))
			{
				while (_outbound.Reader.TryRead(out string? frame))
				{
					if (_ws == null || _ws.State != WebSocketState.Open)
					{
						continue;
					}

					byte[] bytes = Encoding.UTF8.GetBytes(frame);
					try
					{
						await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token);
					}
					catch (Exception ex) when (ex is not OperationCanceledException)
					{
						Watchdog.Log($"[ws-server] send of a {bytes.Length} byte frame failed (socket {_ws.State}): {ex.Message}");
					}
				}
			}
		}
		catch (OperationCanceledException) { }
		catch (Exception ex)
		{
			Watchdog.Log($"[ws-server] WriteLoop stopped, the client gets no more frames: {ex}");
		}
	}

	public async Task<string?> ReadAsync(CancellationToken cancellationToken)
	{
		try
		{
			bool ok = await _frames.Reader.WaitToReadAsync(cancellationToken);
			if (!ok)
			{
				return null;
			}

			_frames.Reader.TryRead(out string? frame);
			return frame;
		}
		catch (OperationCanceledException)
		{
			throw;
		}
	}

	public async ValueTask DisposeAsync()
	{
		// Bound the graceful close so shutdown can't hang; _cts may already be cancelled here.
		if (_ws != null && _ws.State == WebSocketState.Open)
		{
			using CancellationTokenSource closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

			try
			{
				await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", closeCts.Token);
			}
			catch { }
		}

		_cts.Cancel();
		_outbound.Writer.TryComplete();

		if (_writeTask != null)
		{
			try
			{
				await _writeTask.WaitAsync(TimeSpan.FromSeconds(2));
			}
			catch { }
		}

		_listener.Stop();
		_ws?.Dispose();
		_cts.Dispose();
	}
}