using System.Collections.Generic;
using System.Threading;


// The exit code of a beast -p run, from the frames its conversation commits.
public static class DisplayPrintTests
{
	public static void Test(TestContext ctx)
	{
		ctx.AssertEqual(                        0,   ExitCodeOf(FrameType.Output), "DisplayPrint: an answer exits with 0");
		ctx.AssertEqual(DisplayPrint.ExitNoAnswer, ExitCodeOf(FrameType.ToolCall), "DisplayPrint: a turn without a text has no answer");
		ctx.AssertEqual(DisplayPrint.ExitNoAnswer,                   ExitCodeOf(FrameType.Output, FrameType.ToolCall, FrameType.ToolResponse, FrameType.Thinking), "DisplayPrint: a text before the last tool call is no answer");
		ctx.AssertEqual(                        0, ExitCodeOf(FrameType.Output, FrameType.ToolCall, FrameType.ToolResponse, FrameType.Thinking, FrameType.Output), "DisplayPrint: an answer after the work");
		ctx.AssertEqual(DisplayPrint.ExitModelFailed, ExitCodeOf(FrameType.Alert), "DisplayPrint: a model that failed at once");
		ctx.AssertEqual(DisplayPrint.ExitModelFailed, ExitCodeOf(FrameType.Output, FrameType.ToolCall, FrameType.Alert), "DisplayPrint: a text before the failure is no answer");
		ctx.AssertEqual(0, ExitCodeOf(FrameType.Alert, FrameType.Output), "DisplayPrint: another model answered after the failure");
	}

	// Commits the frames after the prompt's echo, lets the run go idle and returns its exit code.
	private static int ExitCodeOf(params FrameType[] frames)
	{
		DisplayPrint display              = new DisplayPrint(new ClientLog(false));
		using CancellationTokenSource cts = new CancellationTokenSource();
		display.SetRequestExit(cts.Cancel);
		display.FollowConversation("root", 0);
		display.OnCommitted("root", "Root", 0, FrameType.User, "prompt");
		int slot = 1;
		foreach (FrameType type in frames)
		{
			display.OnCommitted("root", "Root", slot++, type, $"test {type}");
		}
		display.OnIdle(new List<string>(), true);
		return display.RunAsync(cts.Token).GetAwaiter().GetResult();
	}
}