using System;
using System.IO;
using System.Threading;


public static class ShellToolsTests
{
	public static void Test(TestContext ctx)
	{
		ctx.Log("  ShellToolsTests");

		string tempDir = Path.Combine(Path.GetTempPath(), $"kanbeast_shell_{Guid.NewGuid():N}");
		Directory.CreateDirectory(tempDir);

		try
		{
			TestEdgeCases(ctx);
			TestRunCommand(ctx);
			TestRecursiveGrep(ctx);
		}
		finally
		{
			if (Directory.Exists(tempDir))
			{
				Directory.Delete(tempDir, true);
			}
		}
	}

	private static void TestEdgeCases(TestContext ctx)
	{
		// Empty command.
		ToolResult emptyCmd = ShellTools.BashAsync("testid", "", null, string.Empty, CancellationToken.None).GetAwaiter().GetResult();
		ctx.Assert(emptyCmd.StdErr.Contains("Error") && emptyCmd.StdErr.Contains("empty"), "ShellTools: empty command returns error");

		// Non-existent working directory - can't test this easily without changing CWD
	}

	// Recursive grep is refused before it runs; any other grep, and rg, is left alone.
	private static void TestRecursiveGrep(TestContext ctx)
	{
		string[] refused =
		{
			"grep -r foo .",
			"grep -rn 'foo' src",
			"cd /workspace && grep -inR foo",
			"egrep --recursive 'a|b' .",
			"grep -d recurse foo .",
			"grep --directories=recurse foo .",
			"grep -drecurse foo .",
			"/usr/bin/grep -r foo .",
			"find . -name '*.cs' | xargs grep -lr foo",
			"rgrep foo .",
			"echo hi; grep -A3 -r foo .",
			"cd /workspace && grep -rn \"CanonicalPrefixBytes\\|ReadPrefix\" --include=*.cs -l . | grep -v obj/ | grep -v bin/",
		};
		foreach (string command in refused)
		{
			ctx.Assert(ShellTools.HasRecursiveGrep(command), $"ShellTools: recursive grep refused: {command}");
		}

		string[] allowed =
		{
			"grep foo file.txt",
			"ls | grep -i foo",
			"grep -e '-r' file.txt -n",
			"grep 'a -r b' file.txt",
			"grep -m5 foo file.txt",
			"git grep -r foo",
			"rg -r bar foo .",
			"ls -R | grep foo",
			"dotnet build 2>&1 | grep -E 'error|warn'",
		};
		foreach (string command in allowed)
		{
			ctx.Assert(!ShellTools.HasRecursiveGrep(command), $"ShellTools: grep allowed: {command}");
		}

		ToolResult result = ShellTools.BashAsync("testid", "grep -r foo .", null, string.Empty, CancellationToken.None).GetAwaiter().GetResult();
		ctx.Assert(result.ExitCode == 1 && result.StdErr.Contains("rg"), "ShellTools: recursive grep refused with a pointer to rg");
	}

	private static void TestRunCommand(TestContext ctx)
	{
		// Simple echo — may or may not work depending on WSL/bash availability.
		ToolResult echoResult = ShellTools.BashAsync("testid2", "echo hello", null, string.Empty, CancellationToken.None).GetAwaiter().GetResult();
		// Successful run has output in stdout; failures have errors in stderr.
		bool validResponse = echoResult.StdOut.Contains("hello") || !string.IsNullOrEmpty(echoResult.StdErr);
		ctx.Assert(validResponse, "ShellTools: echo returns valid response format");

		// If the command succeeded, verify output was captured.
		if (string.IsNullOrEmpty(echoResult.StdErr))
		{
			ctx.Assert(echoResult.StdOut.Contains("hello"), "ShellTools: echo output captured");
		}
	}
}