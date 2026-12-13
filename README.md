# Hoshi for Jellyfin

*The communications officer for your media library.*

Hoshi adds dialogue-friendly stereo audio to surround-sound videos **without ever discarding the original audio**.
For every video whose main audio track is surround (3+ channels), the file ends up with:

1. **Stereo 2.0** (AAC 256k): new, first and default. For a stereo soundbar or TV.
2. **2.1** (AC-3 384k): new, optional. The same mix with the film's bass on its own channel, for systems with a subwoofer.
3. **Your original track(s)**: copied untouched (5.1 / 7.1 / commentary / other languages).

Video, subtitles, chapters and attachments are stream-copied, so there is no quality loss, no GPU use, and it is fast.
This plugin is a port of `hoshi.py`; the two are interchangeable: files made by one are recognised by the other.

## Install (Jellyfin 12.x, bare install)

```bash
./scripts/package.sh                       # needs the .NET 10 SDK and internet access for NuGet
sudo mkdir -p /var/lib/jellyfin/plugins/Hoshi_1.0.0.0
sudo cp dist/Hoshi_1.0.0.0/*.dll /var/lib/jellyfin/plugins/Hoshi_1.0.0.0/
sudo systemctl restart jellyfin
```

Windows: copy the two DLLs into `%ProgramData%\Jellyfin\Server\plugins\Hoshi_1.0.0.0\` and restart the service.

**Both DLLs are required** (`Jellyfin.Plugin.Hoshi.dll` is the plugin, `Hoshi.Core.dll` is the engine).

### One thing to set up: write permission

Jellyfin runs as the `jellyfin` user. Hoshi replaces files in your library folders, so that user must be able to
write there, or every file will fail with a permission error (the originals are then left untouched). For example:

```bash
sudo setfacl -R -m u:jellyfin:rwX /path/to/your/media     # or add jellyfin to the group that owns the media
sudo setfacl -R -d -m u:jellyfin:rwX /path/to/your/media   # so new files inherit it
```

## Using it

Open **Dashboard > Hoshi** (it appears in the admin sidebar; if not, **Dashboard > Plugins > Hoshi**).

* **Simulate** shows what would happen and changes nothing. **Run for real** does it. **Cancel** stops cleanly:
  the current file is left as it was and its temporary copy is removed.
* **Redo** rebuilds the tracks Hoshi made earlier (after choosing another profile). The original tracks are never touched.
* **Scheduled Tasks > Hoshi** has a nightly scan at 03:00 and a separate "redo" task with no schedule.
  **The nightly scan only simulates until you switch off *Simulation mode*** in the settings: read Hoshi's log
  after the first night, then switch it off.
* **Libraries**: all video libraries, or tick the ones you want. Music, book and photo libraries are never touched.
* **Comparison clip**: search a film, pick a start time (a quiet conversation followed by loud action works best) and
  build ONE short video holding every profile as its own audio track (A clear... E cinema, F the untouched original).
  Play it, switch audio tracks, choose by ear. Nothing in your library is changed. The clip is also a quick way to
  check the mixes work on your server's ffmpeg before you run the library.

### Mix profiles

| Profile | What it does |
|---|---|
| `cinema` (default) | Voices clear, action not thin: fuller fronts/surrounds, the film's bass folded into the 2.0, firmer compression, plus ducking. |
| `clear` | Centre (dialogue) at twice the front level, surrounds lower, gentle compression. |
| `duck` | Like clear, plus music/effects dip automatically while someone speaks. |
| `nightmode` | Jellyfin's Nightmode Dialogue downmix: very clear voices, quiet music and effects, no compression. |
| `balanced` | The mix of the earlier script versions (centre 0.6, fronts 0.45, surrounds 0.3, limiter only). |

### MP4 to MKV

`.mp4`, `.m4v` and `.mov` files are remuxed to `.mkv` (no re-encoding) because mp4 cannot store track titles.
If a file cannot be remuxed safely (a subtitle type mkv cannot hold, an `.mkv` of the same name already there, a
damaged file, failed verification) it is **left untouched** and listed with the reason in Hoshi's log ("yellow alert").
`mov_text` subtitles become SRT, non-media data tracks (e.g. timecode) and embedded cover art are dropped and mentioned.

**Heads-up:** Jellyfin treats a renamed file as a new item, so watched state and manual metadata of remuxed files may
not carry over. Turn *Remux* off in the settings if that matters. Radarr/Sonarr need their own rescan after a rename.

### Safety

A new file is built next to the original, then verified (expected tracks and layout, matching duration, and for remuxes
the same video/audio/subtitle counts) **before** the original is touched. Any failure leaves the original as it was.
Hoshi also checks there is enough free disk space for the temporary copy, and keeps the original file's permissions.

## Tests

```bash
# 1. The engine against real ffmpeg and synthetic films (needs ffmpeg + ffprobe on PATH):
dotnet run --project tests/Hoshi.Tests                       # 119 checks, including identity with hoshi.py
# 2. The plugin shell (real service, tasks and API controller) against fake Jellyfin services:
dotnet run --project tests/JellyfinStubs                     # 41 checks
```

`tests/ref/py_ref.json` holds the original script's filter graphs and ffmpeg commands (regenerate with
`python3 tests/ref/dump_reference.py /path/to/hoshi.py tests/ref/py_ref.json`); the C# engine is checked against it
token for token. See `DEVELOPER_NOTES.md` for what is and is not verified.
