using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

// request_model's question to the user: a model that is off, why the assistant wants it, and what it expects the job to cost.
// Only a client that can show the question offers the tool (--model-requests); Beast's terminal has no such dialog.
//
//   agent -> client  {"kind":"model-ask","id","sessionId","model","name","endpoint","price","reason","estimate"}
//   agent -> client  {"kind":"model-ask-cancel","id"}     the tool call ended first; take the question down
//   client -> agent  /model-answer <id> <yes|no>
public sealed class ModelRequests
{
	private static bool _clientAsks;

	private readonly ITransportServer _transport;
	private readonly object           _lock = new object();
	private readonly Dictionary<string, TaskCompletionSource<bool>> _asks = new Dictionary<string, TaskCompletionSource<bool>>(StringComparer.Ordinal);

	public ModelRequests(ITransportServer transport)
	{
		_transport = transport;
	}

	// Set once at startup when the client shows model questions; request_model is offered only then.
	public static void EnableClientAsks()
	{
		_clientAsks = true;
	}

	public static bool ClientAsks { get { return _clientAsks; } }

	// Puts the request to the user and waits for the answer, however long it takes; a cancelled tool call takes it back.
	public async Task<bool> AskAsync(string sessionId, ModelEntry model, string reason, string estimate, CancellationToken ct)
	{
		string                     id       = Guid.NewGuid().ToString("N");
		TaskCompletionSource<bool> answered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		lock (_lock)
		{
			_asks[id] = answered;
		}

		JsonObject frame = new JsonObject
		{
			["kind"]      = "model-ask",
			["id"]        = id,
			["sessionId"] = sessionId,
			["model"]     = model.Id,
			["name"]      = model.Name,
			["endpoint"]  = model.Endpoint,
			["price"]     = model.Price,
			["reason"]    = reason,
			["estimate"]  = estimate
		};
		_transport.Config(sessionId, frame.ToJsonString());

		bool yes;
		try
		{
			yes = await answered.Task.WaitAsync(ct);
		}
		catch (OperationCanceledException)
		{
			_transport.Config(sessionId, new JsonObject { ["kind"] = "model-ask-cancel", ["id"] = id }.ToJsonString());
			throw;
		}
		finally
		{
			lock (_lock)
			{
				_asks.Remove(id);
			}
		}

		return yes;
	}

	// "/model-answer <id> <yes|no>" from the client; false for any other line.
	public bool HandleInbound(string content)
	{
		bool handled = content.StartsWith("/model-answer ", StringComparison.Ordinal);
		if (handled)
		{
			string[]                    parts = content.Substring("/model-answer ".Length).Trim().Split(' ', 2);
			TaskCompletionSource<bool>? ask   = null;
			if (parts.Length == 2)
			{
				lock (_lock)
				{
					_asks.TryGetValue(parts[0], out ask);
				}

				ask?.TrySetResult(string.Equals(parts[1], "yes", StringComparison.OrdinalIgnoreCase));
			}
		}

		return handled;
	}
}