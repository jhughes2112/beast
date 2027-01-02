using System;
using System.Threading;

// How long a streamed request may wait for the model with nothing arriving. It runs only while this request waits for output, so
// a tool call or a subagent never counts. Two limits apply. Until the first output the model may be reading a long prompt, waiting
// behind another request, or thinking inside a forced tool call, so the model's whole request timeout applies. Once output has
// begun, the next token is due soon.
public sealed class SilenceLimit : IDisposable
{
	// Long enough for a server that holds back a whole tool call until it parses: 10,800 tokens at 18 tok/s.
	public const int kBetweenOutputSeconds = 600;

	private readonly LlmModel                _model;
	private readonly CancellationToken       _caller;
	private readonly CancellationTokenSource _cts;

	public int               Seconds { get; private set; }
	public CancellationToken Token
	{
		get
		{
			return _cts.Token;
		}
	}

	public SilenceLimit(LlmModel model, CancellationToken caller)
	{
		_model  = model;
		_caller = caller;
		_cts    = CancellationTokenSource.CreateLinkedTokenSource(caller);
		Seconds = ProtocolHelpers.RequestTimeoutSeconds(model);
		_cts.CancelAfter(TimeSpan.FromSeconds(Seconds));
	}

	// The model sent something: the wait starts again. Keep-alive comments and pings are not from the model and do not count.
	public void Heard(bool outputBegan)
	{
		int seconds = ProtocolHelpers.RequestTimeoutSeconds(_model);
		Seconds     = outputBegan ? Math.Min(seconds, kBetweenOutputSeconds) : seconds;
		_cts.CancelAfter(TimeSpan.FromSeconds(Seconds));
	}

	// The failure to report for a cancelled request, or null when the caller cancelled it.
	public ProtocolResult? Failure()
	{
		return _caller.IsCancellationRequested ? null : ProtocolHelpers.SilenceFailure(_model, Seconds);
	}

	public void Dispose()
	{
		_cts.Dispose();
	}
}