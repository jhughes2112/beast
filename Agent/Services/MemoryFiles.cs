using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;

// Files the model keeps across sessions, named by a client with --memory-file (Beastmaster's USER.md, RULES.md and the like).
// Every role with tools sees each file's text in its system prompt as it was when the session began; the prompt never changes
// after that, for the prompt cache, so a file that changes later is announced by a note on the next user message instead. The
// file tools refuse to make one longer than kMaxBytes. The shell can still write them; the cap keeps honest writes small.
public static class MemoryFiles
{
	public const int kMaxBytes = 10240;

	private static readonly List<string> _paths = new List<string>();

	// The file versions each session has been told about already, keyed by session id, so a change is noted once.
	private static readonly ConcurrentDictionary<string, HashSet<string>> _noted = new ConcurrentDictionary<string, HashSet<string>>(StringComparer.Ordinal);

	public static void Configure(List<string> paths)
	{
		_paths.Clear();
		foreach (string path in paths)
		{
			_paths.Add(Path.GetFullPath(path));
			Console.Error.WriteLine($"[Memory] memory file: {path}");
		}
	}

	public static IReadOnlyList<string> Paths { get { return _paths; } }

	// The section the system prompt ends with; "" when no files are configured.
	public static string PromptSection()
	{
		StringBuilder section = new StringBuilder();
		if (_paths.Count > 0)
		{
			section.Append("# Memory files\n\n");
			section.Append($"You keep these files across sessions with your file tools. Each holds at most {kMaxBytes / 1024} KB: a longer write is refused, ");
			section.Append("so prune stale or minor lines first. Read a file again just before you change it, since other sessions write them ");
			section.Append("too, and change it with small edits. Below is each file as it was when this conversation began. When one changes ");
			section.Append("later, a note in a user message says so.\n");
			foreach (string path in _paths)
			{
				section.Append('\n').Append(Block(path, Read(path))).Append('\n');
			}
		}

		return section.ToString();
	}

	// The text the prompt shows for one file.
	private static string Block(string path, string text)
	{
		string shown = text.Trim().Length > 0 ? text.TrimEnd() : "(empty)";
		return $"<file path=\"{path}\">\n{shown}\n</file>";
	}

	private static string Read(string path)
	{
		string text = string.Empty;
		try
		{
			if (File.Exists(path))
			{
				text = File.ReadAllText(path);
			}
		}
		catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
		{
			Console.Error.WriteLine($"[Memory] {path} unreadable: {ex.Message}");
		}

		// The prompt never carries more than the cap, whatever the shell wrote.
		return text.Length > kMaxBytes ? $"{text.Substring(0, kMaxBytes)}\n(cut at {kMaxBytes / 1024} KB)" : text;
	}

	// An error when content would make a memory file longer than the cap; "" for any other file or a write that fits.
	public static string RefuseLong(string path, string content)
	{
		string error = string.Empty;
		int    bytes = Encoding.UTF8.GetByteCount(content);
		if (bytes > kMaxBytes && _paths.Contains(Path.GetFullPath(path)))
		{
			error = $"Error: {path} is a memory file and holds at most {kMaxBytes / 1024} KB; this write is {(bytes + 1023) / 1024} KB. Prune stale or minor lines and write it again.";
		}

		return error;
	}

	// A line for each memory file that differs from what this session's system prompt shows and was not noted before; "" when
	// none. A session whose prompt has no memory section gets no notes.
	public static string ChangeNotes(string sessionId, string systemPrompt)
	{
		StringBuilder   notes = new StringBuilder();
		HashSet<string> seen  = _noted.GetOrAdd(sessionId, static (string _) => new HashSet<string>(StringComparer.Ordinal));
		foreach (string path in _paths)
		{
			string block = Block(path, Read(path));
			if (systemPrompt.Contains($"<file path=\"{path}\">", StringComparison.Ordinal) && !systemPrompt.Contains(block, StringComparison.Ordinal))
			{
				bool fresh;
				lock (seen)
				{
					fresh = seen.Add(block);
				}

				if (fresh)
				{
					notes.Append($"[Note: {path} changed since this conversation began. Read it again before you rely on it or change it.]\n");
				}
			}
		}

		return notes.ToString().TrimEnd();
	}
}