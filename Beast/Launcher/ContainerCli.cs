using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;


// The container runtime's command line: docker, or podman, which takes the same commands and prints the same
// inspect JSON. The CLI follows the user's own setup (the active Docker context, Colima, rootless Docker, a
// Podman machine), so beast never needs to know where the daemon's socket is. macOS prefers podman when both
// are installed; everywhere else docker comes first. Chosen once per run.
internal static class ContainerCli
{
	private const int ProbeTimeoutMs = 5000;

	private static readonly object  Gate = new object();
	private static          string? _program;

	// The program beast runs: the first of the candidates that answers --version, or docker when none does,
	// so the error the user sees names the usual runtime.
	internal static string Program
	{
		get
		{
			lock (Gate)
			{
				if (_program == null)
				{
					_program = Choose();
				}
				return _program;
			}
		}
	}

	private static string Choose()
	{
		string[] candidates = OperatingSystem.IsMacOS() ? new string[] { "podman", "docker" } : new string[] { "docker", "podman" };
		string   chosen     = string.Empty;
		foreach (string candidate in candidates)
		{
			if (chosen.Length == 0 && Answers(candidate))
			{
				chosen = candidate;
			}
		}
		if (chosen.Length == 0)
		{
			chosen = "docker";
		}

		return chosen;
	}

	// True when the program is on the PATH and exits 0 for --version.
	private static bool Answers(string program)
	{
		bool answers = false;
		try
		{
			ProcessStartInfo psi = new ProcessStartInfo
			{
				FileName               = program,
				RedirectStandardOutput = true,
				RedirectStandardError  = true,
				UseShellExecute        = false,
				CreateNoWindow         = true
			};
			psi.ArgumentList.Add("--version");
			using Process process       = Process.Start(psi)!;
			process.OutputDataReceived += (sender, e) => { };
			process.ErrorDataReceived  += (sender, e) => { };
			process.BeginOutputReadLine();
			process.BeginErrorReadLine();
			if (process.WaitForExit(ProbeTimeoutMs))
			{
				process.WaitForExit();
				answers = process.ExitCode == 0;
			}
			else
			{
				process.Kill(true);
			}
		}
		catch (Win32Exception)
		{
			// Not on the PATH.
		}
		return answers;
	}

	// Runs one CLI command to completion. A program that cannot be started reads as exit code -1 with the reason
	// in StdErr. Cancellation kills the command and throws.
	internal static async Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(List<string> args, CancellationToken cancellationToken)
	{
		(int ExitCode, string StdOut, string StdErr) result;
		ProcessStartInfo psi = new ProcessStartInfo
		{
			FileName               = Program,
			RedirectStandardOutput = true,
			RedirectStandardError  = true,
			UseShellExecute        = false,
			CreateNoWindow         = true
		};
		foreach (string arg in args)
		{
			psi.ArgumentList.Add(arg);
		}

		Process? process    = null;
		string   startError = $"{Program} could not be started.";
		try
		{
			process = Process.Start(psi);
		}
		catch (Win32Exception ex)
		{
			startError = $"{Program} could not be started: {ex.Message}. Install Docker or Podman and make sure it is on the PATH.";
		}

		if (process != null)
		{
			using (process)
			{
				Task<string> stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
				Task<string> stderr = process.StandardError.ReadToEndAsync(cancellationToken);
				try
				{
					await process.WaitForExitAsync(cancellationToken);
				}
				catch (OperationCanceledException)
				{
					process.Kill(true);
					throw;
				}
				result = (process.ExitCode, await stdout, await stderr);
			}
		}
		else
		{
			result = (-1, string.Empty, startError);
		}

		return result;
	}

	// Runs one CLI command to completion on this thread, for callers with nothing to cancel. A program that
	// cannot be started reads as exit code -1 with the reason in StdErr.
	internal static (int ExitCode, string StdOut, string StdErr) Run(List<string> args)
	{
		(int ExitCode, string StdOut, string StdErr) result;
		ProcessStartInfo psi = new ProcessStartInfo
		{
			FileName               = Program,
			RedirectStandardOutput = true,
			RedirectStandardError  = true,
			UseShellExecute        = false,
			CreateNoWindow         = true
		};
		foreach (string arg in args)
		{
			psi.ArgumentList.Add(arg);
		}

		try
		{
			using Process process       = Process.Start(psi)!;
			StringBuilder stdout        = new StringBuilder();
			StringBuilder stderr        = new StringBuilder();
			process.OutputDataReceived += (sender, e) => Append(stdout, e.Data);
			process.ErrorDataReceived  += (sender, e) => Append(stderr, e.Data);
			process.BeginOutputReadLine();
			process.BeginErrorReadLine();
			process.WaitForExit();
			lock (stdout)
			{
				lock (stderr)
				{
					result = (process.ExitCode, stdout.ToString(), stderr.ToString());
				}
			}
		}
		catch (Win32Exception ex)
		{
			result = (-1, string.Empty, $"{Program} could not be started: {ex.Message}. Install Docker or Podman and make sure it is on the PATH.");
		}
		return result;
	}

	private static void Append(StringBuilder text, string? line)
	{
		if (line != null)
		{
			lock (text)
			{
				text.Append(line).Append('\n');
			}
		}
	}

	// Runs a command that must succeed and returns its trimmed output; a failure throws with the CLI's own message.
	internal static async Task<string> RunCheckedAsync(List<string> args, CancellationToken cancellationToken)
	{
		(int exitCode, string stdout, string stderr) = await RunAsync(args, cancellationToken);
		if (exitCode != 0)
		{
			throw new InvalidOperationException($"{Program} {args[0]} failed: {stderr.Trim()}");
		}

		return stdout.Trim();
	}
}