using System;
using System.Collections.Generic;
using System.IO;

// Memory files: the prompt section shows each file, a write past the cap is refused, and a change after the prompt was made is
// noted once per session.
public static class MemoryFilesTests
{
	public static void Test(TestContext ctx)
	{
		ctx.Log("  MemoryFilesTests");

		string folder = Path.Combine(Path.GetTempPath(), $"beast-memory-{Guid.NewGuid():N}");
		string user   = Path.Combine(folder, "USER.md");
		string rules  = Path.Combine(folder, "RULES.md");
		Directory.CreateDirectory(folder);
		try
		{
			File.WriteAllText(user, "- 2026-12-09: prefers short answers\n");
			MemoryFiles.Configure(new List<string> { user, rules });

			string prompt = MemoryFiles.PromptSection();
			ctx.Assert(prompt.Contains($"<file path=\"{user}\">\n- 2026-12-09: prefers short answers\n</file>", StringComparison.Ordinal), "MemoryFiles: the prompt shows a file's text");
			ctx.Assert(prompt.Contains($"<file path=\"{rules}\">\n(empty)\n</file>", StringComparison.Ordinal), "MemoryFiles: a missing file shows as empty");

			ctx.AssertEqual("", MemoryFiles.RefuseLong(user, new string('a', MemoryFiles.kMaxBytes)), "MemoryFiles: a write at the cap is allowed");
			ctx.Assert(MemoryFiles.RefuseLong(user, new string('a', MemoryFiles.kMaxBytes + 1)).Length > 0, "MemoryFiles: a write past the cap is refused");
			ctx.AssertEqual("", MemoryFiles.RefuseLong(Path.Combine(folder, "other.md"), new string('a', MemoryFiles.kMaxBytes + 1)), "MemoryFiles: other files have no cap");

			ctx.AssertEqual("", MemoryFiles.ChangeNotes("s1", prompt), "MemoryFiles: no note while the files match the prompt");
			File.WriteAllText(user, "- 2026-12-09: prefers short answers\n- 2026-12-09: lives in Austin\n");
			string note = MemoryFiles.ChangeNotes("s1", prompt);
			ctx.Assert(note.Contains(user, StringComparison.Ordinal) && !note.Contains(rules, StringComparison.Ordinal), "MemoryFiles: a changed file is noted, by path");
			ctx.AssertEqual("", MemoryFiles.ChangeNotes("s1", prompt), "MemoryFiles: the same change is noted once");
			ctx.Assert(MemoryFiles.ChangeNotes("s2", prompt).Length > 0, "MemoryFiles: each session hears of the change");
			ctx.AssertEqual("", MemoryFiles.ChangeNotes("s3", "a prompt with no memory section"), "MemoryFiles: a session without the section gets no notes");
		}
		finally
		{
			MemoryFiles.Configure(new List<string>());
			Directory.Delete(folder, true);
		}
	}
}