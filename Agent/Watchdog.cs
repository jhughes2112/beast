using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;


// Diagnostics for an agent that seems stuck, written to stderr only (the container log); nothing here reaches a model or the
// client. A dedicated thread checks that the thread pool still runs work, and names every operation that has run for long.
public static class Watchdog
{
	// How often the thread pool is checked, and how late a work item may start before that is logged.
	private static readonly TimeSpan kCheckInterval = TimeSpan.FromSeconds(5);
	private static readonly TimeSpan kSlowPool      = TimeSpan.FromSeconds(1);

	// How long the usual operations run before the log names them; each is named again every kRepeat after. A model reply or a
	// build is often minutes long; a command or a catalog that should be quick is named sooner.
	public static readonly  TimeSpan kModelRequest = TimeSpan.FromMinutes(2);
	public static readonly  TimeSpan kShellCommand = TimeSpan.FromMinutes(2);
	public static readonly  TimeSpan kQuick        = TimeSpan.FromSeconds(15);
	private static readonly TimeSpan kRepeat       = TimeSpan.FromMinutes(1);

	private sealed class Operation
	{
		public string   What = string.Empty;
		public long     Started;
		public long     Reported;
		public TimeSpan After;
	}

	private static readonly object                      _lock    = new object();
	private static readonly Dictionary<long, Operation> _running = new Dictionary<long, Operation>();
	private static          long                        _next;
	private static          Thread?                     _thread;

	public static void Start()
	{
		lock (_lock)
		{
			if (_thread == null)
			{
				_thread = new Thread(Run) { IsBackground = true, Name = "Watchdog" };
				_thread.Start();
			}
		}
	}

	// A line in the container log, stamped with the time.
	public static void Log(string text)
	{
		Console.Error.WriteLine($"[{DateTime.UtcNow:HH:mm:ss}] {text}");
	}

	// An operation that has started, named in the log once it has run longer than after; End with the id it returns, in a
	// finally.
	public static long Begin(string what, TimeSpan after)
	{
		long id;
		lock (_lock)
		{
			id           = ++_next;
			_running[id] = new Operation { What = what, Started = Stopwatch.GetTimestamp(), After = after };
		}
		return id;
	}

	// Begin and End as a using: the operation ends however the block is left.
	public readonly struct Scope : IDisposable
	{
		private readonly long _id;

		public Scope(long id)
		{
			_id = id;
		}

		public void Dispose()
		{
			End(_id);
		}
	}

	public static Scope Watch(string what, TimeSpan after)
	{
		return new Scope(Begin(what, after));
	}

	public static void End(long id)
	{
		Operation? done;
		lock (_lock)
		{
			_running.Remove(id, out done);
		}

		// One that was named as long-running is named again when it ends, so the log shows how long it took.
		if (done != null && done.Reported != 0)
		{
			Log($"[watchdog] ended after {Stopwatch.GetElapsedTime(done.Started).TotalSeconds:F0} s: {done.What}");
		}
	}

	// Every operation still running, for the log at shutdown.
	public static void LogRunning(string why)
	{
		List<string> lines = new List<string>();
		lock (_lock)
		{
			foreach ((long _, Operation op) in _running)
			{
				lines.Add($"{Stopwatch.GetElapsedTime(op.Started).TotalSeconds:F0} s: {op.What}");
			}
		}

		Log($"[watchdog] {why}: {lines.Count} operation(s) running");
		foreach (string line in lines)
		{
			Log($"[watchdog]   {line}");
		}
	}

	private static void Run()
	{
		using ManualResetEventSlim ran = new ManualResetEventSlim(false);
		for (; ; )
		{
			Thread.Sleep(kCheckInterval);
			CheckPool(ran);
			ReportLongRunning();
		}
	}

	// Queues a work item and times how long it waits to start. A late start means every pool thread is busy or blocked, which
	// holds up the client's input and every session at once.
	private static void CheckPool(ManualResetEventSlim ran)
	{
		ran.Reset();
		long queued = Stopwatch.GetTimestamp();
		ThreadPool.UnsafeQueueUserWorkItem(static state => ((ManualResetEventSlim)state!).Set(), ran);
		bool     started = ran.Wait(kCheckInterval);
		TimeSpan late    = Stopwatch.GetElapsedTime(queued);
		if (!started || late > kSlowPool)
		{
			string waited = started ? $"{late.TotalMilliseconds:F0} ms" : $"over {kCheckInterval.TotalSeconds:F0} s";
			Log($"[watchdog] thread pool slow: a work item waited {waited}; {ThreadPool.ThreadCount} threads, {ThreadPool.PendingWorkItemCount} items queued");
			LogRunning("while the pool was slow");
		}
	}

	private static void ReportLongRunning()
	{
		List<string> lines = new List<string>();
		long         now   = Stopwatch.GetTimestamp();
		lock (_lock)
		{
			foreach ((long _, Operation op) in _running)
			{
				TimeSpan age = Stopwatch.GetElapsedTime(op.Started, now);
				bool     due = op.Reported == 0 ? age >= op.After : Stopwatch.GetElapsedTime(op.Reported, now) >= kRepeat;
				if (due)
				{
					op.Reported = now;
					lines.Add($"still running after {age.TotalSeconds:F0} s: {op.What}");
				}
			}
		}

		foreach (string line in lines)
		{
			Log($"[watchdog] {line}");
		}
	}
}