# Developer notes (for whoever maintains this next)

## Layout

```
src/Hoshi.Core/                 The engine. No Jellyfin dependency, so it builds and tests anywhere with .NET + ffmpeg.
  Profiles.cs                   The mixes and every tunable number (compressors, limiter, duck constants). = PROFILES etc. in hoshi.py
  FilterGraph.cs                The audio maths: source -> 5.1 -> stereo bus -> 2.0 and 2.1.  = build_filter_graph
  CommandBuilder.cs             Full ffmpeg argument lists (mix, remux, sample).               = build_cmd / build_remux_cmd / make_sample
  MediaProbe.cs                 ffprobe wrappers; works out which tracks WE generated.         = get_audio_info / get_stream_summary
  RemuxPlanner.cs               mp4 -> mkv rules and verification.                             = remux_plan / verify_remux
  FileProcessor.cs              Per-file pipeline: decide, build, run, verify, replace.        = convert_to_stereo
  LibraryRunner.cs, Scanner.cs  Scan folders, worker pool, summary.                            = main()
  RunMonitor.cs, RunReport.cs   Live state for the dashboard; the end-of-run log ("Hoshi's log").
  ProcessedState.cs             The "already done" memory (path + size). Same JSON shape as the script's state file.
  SampleBuilder.cs              The A-F comparison clip.
src/Jellyfin.Plugin.Hoshi/      Thin shell: settings, dashboard page, API controller, two scheduled tasks, one shared service.
tests/Hoshi.Tests/              Engine tests (real ffmpeg, synthetic films) + identity check against hoshi.py.
tests/JellyfinStubs/            Compiles the real shell sources against stubs of the Jellyfin 12.4 signatures and runs them
                                against fake services. A compile/behaviour check, NOT shipped.
```

## Design decisions carried over from hoshi.py (keep them)

* Channels are addressed by index (c0..c5), never by name, because 5.1 can use back or side surrounds. Do not change the
  indexing without re-testing 5.1, 7.1 and a 5.0 source.
* 7.1 and odd layouts are folded to 5.1 first, so there is one mixing recipe.
* The 2.0 has no LFE in clear/duck/nightmode/balanced; cinema folds LFE in at 0.5. The 2.1 carries it at the fronts' scale.
* The 2.1 is AC-3 because ffmpeg's AAC encoder has no 2.1 layout. New tracks are 48 kHz because AC-3 allows 32/44.1/48 kHz.
* Compressor make-up gain exists because without it voices came out ~2.6 dB quieter than the old mix.
* Ducking splits the music/effects into a ducked copy plus a fixed floor, so the depth is a hard limit and the level
  returns exactly to normal after speech.
* Generated tracks are recognised by the `C2S_GENERATED` stream tag, then by title prefix, then (mp4/mov drop tags and
  titles) by file marker + a 2-channel track followed by a 3-channel one. **These tag names are the contract with
  hoshi.py: do not rename them.**
* Originals are always stream-copied, never re-encoded. The output is verified before the original is touched.

## Deliberate differences from hoshi.py

* **Timing** (`FilterGraph.KeepTiming`): the source is resampled onto its timestamps first. `sidechaincompress` restarts
  them at zero, so never add a filter before this one. hoshi.py does not have this fix yet.
* **2.1 track is optional** (setting; default on). Verification, dispositions and metadata indexes adapt to it.
* **Free-space check** before building the temporary copy (notes item 8 of the script's future ideas).
* **Replace order**: same-name replacement is an atomic rename over the original; for mp4 -> mkv the new file is moved into
  place first and the old one deleted after, so there is never a moment with neither file.
* **File permissions** of the original are copied to the new file on Linux/macOS (ffmpeg creates it as the Jellyfin user).
* **Cancellation**: the ffmpeg process tree is killed, the temporary file removed, the original left alone.
* ffmpeg/ffprobe output is read as UTF-8 and arguments are passed as a list (no shell quoting).
* One run at a time, shared by the dashboard buttons and both scheduled tasks.
* Samples can only be built from files inside a library; the download endpoint only serves `*_SAMPLE.mkv` plain file names.
* Scheduled runs honour *Simulation mode* (default on).
* The terminal-only options (`--sound`, `--ascii`, `--no-color`) became a browser chirp and the dashboard theme.

## Default track and subtitle flags (1.1)

* `FlagPlanner.Plan` compares a file's audio default flags and (when the setting is on) subtitle default / forced flags with the
  settings and returns the minimal list of `FlagChange`s. It is pure, so it is unit-tested without ffmpeg.
* Audio flags are only ever changed on files that hold Hoshi's generated tracks; exactly one audio track is default afterwards.
  Files Hoshi never touched keep their audio flags. Subtitle clearing applies to every scanned video when the setting is on.
* Three ways a flag change is applied: (1) a new mix (`BuildMix`: `-disposition:a:k default|0`, same tokens as before when the
  choice is Stereo, so the hoshi.py identity checks still hold; subtitles via relative `-disposition:s:N -default`);
  (2) an mp4 -> mkv remux (`BuildRemux`); (3) a flag-only pass (`FileProcessor.FixFlagsAsync`) for files with nothing else to do:
  mkvpropedit in place for `.mkv`/`.webm`, else `BuildFlagCopy` (`-map 0 -c copy` + dispositions) verified and moved over the original.
* Dispositions are **relative** (`-default`, `+default`, `-default-forced`) so other flags (SDH, commentary ...) survive.
  Whenever subtitle flags are cleared in mkv output, `-default_mode passthrough` is added, otherwise ffmpeg's Matroska muxer may
  re-mark a track as default by itself. Only for mkv outputs: other muxers reject the option.
* mkvpropedit edits are never interrupted by a cancel, are verified by re-probing, and fall back to the ffmpeg copy if they
  fail or the flags did not stick. A file whose size changes is re-recorded in the state file (same mode).
* `FileStatus.FlagsFixed` / `WouldFixFlags` are counted as changes (library rescan is queued) / simulation rows.
* Keep-original mode: flag-only corrections are skipped for files Hoshi did not make.
* Jellyfin's own per-user *Subtitle mode* / *audio language preference* still decide what is picked when they are not "Default".
* ffprobe's csv writer adds a stray trailing comma for some tracks (AC-3 in mp4): parse JSON, as the engine does (the tests' csv helpers strip it).

## Dashboard saving (1.1)

The page tracks a `dirty` flag (any `input`/`change` inside the settings panel). Simulate / Run for real / Redo call
`ensureSaved()` first: the settings are saved only if dirty, and a failed save blocks the run with an alert. `beforeunload`
asks for confirmation when closing the tab with unsaved edits; leaving through Jellyfin's own navigation cannot be intercepted
reliably, which is why the run buttons save first.

## Testing status

Verified (see `tests/`):
* Filter graphs and full ffmpeg command lines are identical to hoshi.py's for all 5 profiles x 5 channel counts x 2.1 on/off
  (100 graphs) and 30 mix command lines.
* Every profile x layout (5.1, 7.1, 5.0, 4.0) x 2.1 on/off is accepted by ffmpeg 6.1.1.
* Track layout/order/default flags, original track bit-identical, skip on re-run, redo, 2.1 optional, 7.1/5.0/4.0 sources,
  mono/stereo untouched, titled commentary track kept, damaged files rejected, keep-original, dry run, low disk space,
  cancellation (single file and whole run), permissions kept.
* mp4 -> mkv: mov_text to SRT, data track dropped, cover art dropped, name clash listed, stereo mp4 remux-only,
  already-processed mp4 tags/titles restored, `.mov` keep-original, truncated mp4 left untouched.
* Files made by hoshi.py are skipped by the plugin and vice versa.
* Shell: library selection, music libraries excluded, simulation default, live run, rescan queued once, redo, single-run
  lock, cancel, persistence of the last log, sample building and download safety, missing ffmpeg fails the task.
* Dashboard page: runs in a headless DOM against a mocked client (`tests/Dashboard`); server-supplied text is never inserted as HTML.
* 1.1 flags: planner logic; each default-audio choice on new mixes (2.1 absent falls back to 2.0); subtitles off with and without
  forced; already-processed files corrected without redo by both mkvpropedit and the ffmpeg copy with video, every audio and
  subtitle track bit-identical, chapters and attachments kept, Hoshi's tags/titles/marker and the state-file entry intact, flipping
  back and forth, idempotent re-runs; stereo-only files; keep-original rules; mkvpropedit failure -> ffmpeg fallback; low disk space;
  mp4 -> mkv and mp4 kept as mp4; library run/summary/rescan; settings -> engine through the real service; dashboard save-before-run.

**NOT verified (be honest with yourself about these):**
* **1.1 flags with Jellyfin's own ffmpeg (7.x/8.x) and real mkvpropedit versions other than v82.** The relative `-disposition`
  syntax and `-default_mode passthrough` were tested on ffmpeg 6.1.1 only.
* **That Jellyfin and your players pick tracks as expected after the flags change** (it follows the flags and each user's playback
  settings; not tested against a running server). Jellyfin needs the library rescan Hoshi queues to see the new flags.
* Flag edits on files in use by a player, on network shares and on Windows.
* **How any profile actually sounds on a real film.** Cinema in particular has only been checked by measurement on synthetic
  signals. Use the comparison clip.
* **The plugin against the real Jellyfin packages.** The sandbox could not reach NuGet, so the shell was compiled against
  stubs copied from the v12.4 source. If `dotnet build` complains, the fix is most likely a using or a signature.
* **The dashboard page inside the real Jellyfin 12 web client** (the `ApiClient` / `Dashboard` helpers were mocked).
* ffmpeg newer than 6.1.1 (Jellyfin ships its own; 7.x/8.x), Windows, macOS, playback of the 2.1 AC-3 track in Jellyfin
  or on a soundbar, and very large (50 GB+) 4K remuxes or spinning-disk behaviour with several workers.
* The sample download reads the whole clip into the browser's memory; fine for 2 minutes of a normal film, heavy for a
  600 s clip of a 4K remux.

## Ideas not built

* Skip files that are being played right now (check active sessions).
* Check the new audio is not silent (measure level) before replacing.
* A per-item "build comparison clip" action in the Jellyfin item menu (needs the File Transformation plugin to inject UI).

## Resumable Redo (1.1.4.0)

`BuildStamp` (tag `HOSHI_BUILD`) records mix version, profile, duck depth, 2.1 and build time inside each file.
When a fix changes how the audio sounds, raise `BuildStamp.CurrentVersion` and return that number from
`RequiredVersion` for the affected profiles only, so Redo rebuilds just those.
