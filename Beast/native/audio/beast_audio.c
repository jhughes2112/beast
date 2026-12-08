/*
	Beast's sounds: play a WAV, MP3 or FLAC file and return at once. miniaudio's engine decodes and mixes; this file
	keeps a small pool of sounds, frees each one after it ends, and holds the engine from a play until
	beast_audio_release_when_idle finds nothing playing. Windows only: macOS and Linux play sounds with the system's
	own player program.

	The caller serialises every call (PlatformWindows holds a lock); miniaudio's own thread only mixes.

	Compiled twice by build-native.bat: a static library linked into the Native AOT beast.exe, and, with
	BEAST_AUDIO_DLL defined, a DLL for JIT runs (dotnet build, the debugger).
*/

#define MA_NO_ENCODING
#define MA_NO_GENERATION
#define MINIAUDIO_IMPLEMENTATION

// C4244 in miniaudio's WAV loop-point parser: a 64-bit chunk size narrowed to 32 bits, checked against the
// file's own loop count on the next line. Scoped to the vendored header so this file's code still warns.
#pragma warning(push)
#pragma warning(disable: 4244)
#include "miniaudio.h"
#pragma warning(pop)

#ifdef BEAST_AUDIO_DLL
#define BEAST_EXPORT __declspec(dllexport)
#else
#define BEAST_EXPORT
#endif

// Sounds that can play at once; a play past this many is refused, not queued.
#define BEAST_MAX_SOUNDS 8

static ma_engine g_engine;
static int       g_ready = 0;
static ma_sound  g_sounds[BEAST_MAX_SOUNDS];
static int       g_used[BEAST_MAX_SOUNDS];

// Frees every sound that has played to its end, so its slot can be used again.
static void beast_reclaim(void)
{
	for (int i = 0; i < BEAST_MAX_SOUNDS; i++)
	{
		if (g_used[i] && ma_sound_at_end(&g_sounds[i]))
		{
			ma_sound_uninit(&g_sounds[i]);
			g_used[i] = 0;
		}
	}
}

// Starts playing the file at path (UTF-16) and returns 1, or returns 0 when it cannot be opened or decoded,
// no output device is available, or BEAST_MAX_SOUNDS are already playing.
BEAST_EXPORT int beast_audio_play(const wchar_t* path)
{
	int played = 0;
	if (!g_ready && ma_engine_init(NULL, &g_engine) == MA_SUCCESS)
	{
		g_ready = 1;
	}

	if (g_ready)
	{
		beast_reclaim();

		int slot = -1;
		for (int i = 0; i < BEAST_MAX_SOUNDS && slot < 0; i++)
		{
			if (!g_used[i])
			{
				slot = i;
			}
		}

		if (slot >= 0 && ma_sound_init_from_file_w(&g_engine, path, MA_SOUND_FLAG_DECODE, NULL, NULL, &g_sounds[slot]) == MA_SUCCESS)
		{
			if (ma_sound_start(&g_sounds[slot]) == MA_SUCCESS)
			{
				g_used[slot] = 1;
				played       = 1;
			}
			else
			{
				ma_sound_uninit(&g_sounds[slot]);
			}
		}
	}
	return played;
}

// Releases the engine and the output device once every sound has played to its end, and returns 1 when nothing is
// held; returns 0 while a sound still plays. An open output stream keeps Windows from sleeping, so an idle Beast
// must hold none. A later play opens them again.
BEAST_EXPORT int beast_audio_release_when_idle(void)
{
	if (g_ready)
	{
		beast_reclaim();

		int playing = 0;
		for (int i = 0; i < BEAST_MAX_SOUNDS; i++)
		{
			playing |= g_used[i];
		}
		if (!playing)
		{
			ma_engine_uninit(&g_engine);
			g_ready = 0;
		}
	}
	return !g_ready;
}
