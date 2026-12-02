using System;


// How VT key sequences decode: a modified Enter keeps its modifiers, so Shift+Enter can insert a newline.
public static class VtKeysTests
{
	public static void Test(TestContext ctx)
	{
		ctx.Log("  VtKeysTests");
		TestModifiedEnter(ctx);
		TestMouseDrag(ctx);
		TestTextInRect(ctx);
	}

	// A drag reports the left button held; SGR's release ('m') and X10's button-3 press end it.
	private static void TestMouseDrag(TestContext ctx)
	{
		ConsoleInputEvent? drag = VtKeys.DecodeSgrMouse("32;10;5", 'M');
		ctx.Assert(drag != null && drag.Value.Type == InputEventType.MouseMove && drag.Value.LeftHeld, "VtKeys: SGR motion with button 0 is a drag");

		ConsoleInputEvent? hover = VtKeys.DecodeSgrMouse("35;10;5", 'M');
		ctx.Assert(hover != null && hover.Value.Type == InputEventType.MouseMove && !hover.Value.LeftHeld, "VtKeys: SGR motion with no button is a hover");

		ConsoleInputEvent? release = VtKeys.DecodeSgrMouse("0;10;5", 'm');
		ctx.Assert(release != null && release.Value.Type == InputEventType.MouseUp && release.Value.Col == 9 && release.Value.Row == 4, "VtKeys: SGR left release is MouseUp");

		ConsoleInputEvent x10 = VtKeys.DecodeX10Mouse((char)(32 + 3), (char)(32 + 10), (char)(32 + 5));
		ctx.Assert(x10.Type == InputEventType.MouseUp, "VtKeys: X10 button-3 press is a release");
	}

	// The rectangle's characters only, trailing spaces dropped, a wide glyph's reserved cell not repeated.
	private static void TestTextInRect(TestContext ctx)
	{
		Screen screen = new Screen(12, 3, new Cell(' ', null, null, CellStyle.None));
		screen.WriteText(0, 0, "int x = 1;",  null, null, CellStyle.None);
		screen.WriteText(0, 1, "  return x;", null, null, CellStyle.Bold);
		screen.WriteText(0, 2, "a中b",         null, null, CellStyle.None);

		ctx.AssertEqual("x = 1;\nturn x",  DisplayScreen.TextInRect(screen, new Rect(4, 0, 6, 2)), "TextInRect: a rectangle, not whole lines");
		ctx.AssertEqual("a中b",            DisplayScreen.TextInRect(screen, new Rect(0, 2, 12, 1)), "TextInRect: a wide glyph is copied once");
	}

	private static void TestModifiedEnter(TestContext ctx)
	{
		ConsoleInputEvent? kitty = VtKeys.CsiToEvent("13;2", 'u');
		ctx.Assert(kitty != null && kitty.Value.Key.Key == ConsoleKey.Enter && kitty.Value.Key.Modifiers == ConsoleModifiers.Shift, "VtKeys: ESC[13;2u is Shift+Enter");

		ConsoleInputEvent? xterm = VtKeys.CsiToEvent("27;2;13", '~');
		ctx.Assert(xterm != null && xterm.Value.Key.Key == ConsoleKey.Enter && xterm.Value.Key.Modifiers == ConsoleModifiers.Shift, "VtKeys: ESC[27;2;13~ is Shift+Enter");

		ConsoleInputEvent? altEnter = VtKeys.CsiToEvent("13;3", 'u');
		ctx.Assert(altEnter != null && altEnter.Value.Key.Key == ConsoleKey.Enter && altEnter.Value.Key.Modifiers == ConsoleModifiers.Alt, "VtKeys: ESC[13;3u is Alt+Enter");

		ConsoleInputEvent? f9 = VtKeys.CsiToEvent("20", '~');
		ctx.Assert(f9 != null && f9.Value.Key.Key == ConsoleKey.F9, "VtKeys: ESC[20~ is still F9");
	}
}