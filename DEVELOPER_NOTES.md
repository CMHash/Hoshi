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
* Dashboard page: runs in a headless DOM against a mocked client; server-supplied text is never inserted as HTML.

**NOT verified (be honest with yourself about these):**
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
