using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using TextCopy;


// Windows: the Win32 console for input (native mouse records, bracketed paste, VT keys), the Win32 clipboard
// for files and screenshots, TextCopy for clipboard text, and miniaudio (native/audio/beast_audio.c) for sounds.
internal sealed class PlatformWindows : IPlatform
{
	// Serialises every call into beast_audio, which keeps no lock of its own.
	private static readonly object SoundLock = new object();
	private static          bool   _releasing;

	[DllImport("beast_audio", CharSet = CharSet.Unicode)]
	private static extern int beast_audio_play(string path);

	[DllImport("beast_audio")]
	private static extern int beast_audio_release_when_idle();

	public void EnterTerminalModes()
	{
		WindowsConsole.EnableVirtualTerminal();
	}

	public void ReapplyTerminalModes()
	{
		WindowsConsole.ReapplyModes();
	}

	public void RestoreTerminalModes()
	{
		WindowsConsole.Restore();
	}

	public ConsoleInputEvent? ReadInput(int timeoutMs)
	{
		return WindowsConsole.ReadInputWithTimeout(timeoutMs);
	}

	public void DiscardPendingInput()
	{
		WindowsConsole.DiscardPendingInput();
	}

	public int ReadCursorColumn(long deadline)
	{
		return WindowsConsole.ReadCursorColumn(deadline);
	}

	public string GetClipboardText()
	{
		return ClipboardService.GetText() ?? string.Empty;
	}

	public void SetClipboardText(string text)
	{
		ClipboardService.SetText(text);
	}

	public List<string> GetClipboardFiles()
	{
		return ClipboardMedia.GetFiles();
	}

	public string SaveClipboardImage(string folder)
	{
		return ClipboardMedia.SaveImage(folder);
	}

	// Plays the first existing candidate (WAV, MP3 or FLAC) and returns at once; miniaudio mixes it on its own
	// thread. A missing or unplayable file is not fatal and plays nothing, as does a JIT run without beast_audio.dll.
	public void PlaySound(IReadOnlyList<string> candidates)
	{
		string soundFile = SoundCandidates.FirstExisting(candidates);
		if (soundFile.Length > 0)
		{
			try
			{
				lock (SoundLock)
				{
					// A failed play may still have opened the device, so the release check runs either way.
					beast_audio_play(soundFile);
					if (!_releasing)
					{
						_releasing = true;
						_          = ReleaseWhenIdleAsync();
					}
				}
			}
			catch (DllNotFoundException)
			{
			}
			catch (EntryPointNotFoundException)
			{
			}
		}
	}

	// Closes the output device once every sound has finished, checking each second: an open stream keeps Windows
	// from sleeping.
	private static async Task ReleaseWhenIdleAsync()
	{
		bool released = false;
		while (!released)
		{
			await Task.Delay(1000);
			lock (SoundLock)
			{
				released = beast_audio_release_when_idle() != 0;
				if (released)
				{
					_releasing = false;
				}
			}
		}
	}
}