using System.Threading;


// What this agent process has done across every conversation: subagents, compaction stages and media probes included.
// Output tokens are only what providers reported, whether or not the reply was kept. Every Stats frame carries both.
public static class RunTotals
{
	private static long _toolCalls;
	private static long _outputTokens;

	public static long ToolCalls
	{
		get
		{
			return Interlocked.Read(ref _toolCalls);
		}
	}

	public static long OutputTokens
	{
		get
		{
			return Interlocked.Read(ref _outputTokens);
		}
	}

	public static void AddToolCall()
	{
		Interlocked.Increment(ref _toolCalls);
	}

	public static void AddOutputTokens(int tokens)
	{
		Interlocked.Add(ref _outputTokens, tokens);
	}
}