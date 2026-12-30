# Working on this repository

Jellyfin plugin (C#, `Jellyfin.Plugin.SubtitleTimingFix/`) that moves subtitles to the right time after listening to a little of the audio. Targets **Jellyfin 12 / .NET 10 only**; automatic fixing on Linux only. See README.md.

## How it works

- `Timing/Aligner.cs` decides. Same language: `TextMatcher` finds recognized words in the subtitles, near the start and near the end. Otherwise, or when that isn't clear: `SpeechTimer` compares when people talk with when lines appear. Not clear means the file is left alone and listed for matching by hand. Never loosen the limits without checking for wrong matches: a wrong shift is worse than none.
- When start and end differ and no film speed explains it, `Aligner.AlongAsync` listens at more places, halving the stretch where the difference changes, and returns `Alignment.Points` (piecewise shifts). One place that disagrees with its surroundings is dropped. When the video lacks a scene, `JumpAsync` leaves its lines out, which squeezes them into the cut (`MostExtra` limits how many). Test this with `AlignRequest.Many` too: syncs go another way there. Use `Alignment.Apply`, not `Scale`/`Offset`.
- **Forced subtitles** (`FixQueue.AlignTrackAsync`): `Timing/LineMatcher.cs` finds their lines in the full subtitles of the same video and language, which are matched to the audio first. Without those it only compares words. Measured and dropped, because they accepted wrong films: the speech pattern at the forced lines alone (hence `Aligner.MinLines`), and Whisper's English translation of the audio.
- **Songs:** the voice detector already ignores nearly all singing; only rap often counts as talking. Replacing songs by silence, as a perfect music detector would, changed no result, so there's no such detector. Leaving long stretches without talking out of the speech pattern accepted a wrong film.
- **Roll-up captions** repeat the line before above each new one. `SubtitleDocument.LeaveOutRepeated` drops the repeats, or everything lands one line (about 3 s) off.
- **Other subtitles in the video** (`Timing/OtherSubtitles.cs`), only after listening failed: same language by words, else by when lines appear (picture subtitles too, from ffprobe's packets). `Fits` checks every stretch of the file, because the best position can be right for most of it only. 0 of 110 wrong pairs accepted; measure again after changing limits.
- **Wrong video** (`OtherVideoException`): three places with clear speech and no match. `Aligner` first checks that the audio really is in the language its file says, since recognizing English in Japanese audio gives plenty of wrong words. Such failures have `Wrong` set and can be deleted together, so never set it on a guess.
- **Moving to the right episode:** `FixQueue.HomeAsync` finds where a wrong file belongs by listening to the closest episodes (what was heard is kept in memory, `_listened`), and `SubtitleStore.AddFailure` also learns it from the episode that needs the file (`OwnerKey`). `EpisodeMover` plans all files together and `SubtitleStore.Move` does all or nothing, under one `SyncId` so it can be undone together; run alone (`FixQueue.AloneAsync`), or a fix could write old lines over a moved file. A failure's `Content` hash guards against files that changed since. `MoveWrong` (off, new, all) decides when; a sync only listens to other episodes when it may then move (`FindsHome`), since that takes long. By itself it never moves a file twice (`WasMovedHere`), or two episodes could hand it back and forth.
- **Jumps without words** (`SpeechTimer.AcrossJumps`): one difference per minute, where a jump has to be worth it, then each stretch has to fit by itself. In 102 tries with cut films in 24-minute pieces it fixed 70 and got none wrong; 0 of 314 wrong pairs were accepted (weakest stretch 4.5 at most, the limit is 5). It also runs when one difference was clear but part of the video didn't fit it, which used to leave that part wrong.
- **Called Subtitle Timing Fix up to 1.1.0.152.** Only the name people see changed. The plugin id, the DLL, the namespace, the `SubtitleTimingFix` routes, settings file and data folder, the task keys and the zip's name keep the old one: settings, history and Live Subtitles (which looks in that folder) depend on them. The repository was renamed too: never create one under the old name, which would end the redirects. Jellyfin only clears out old versions with the same name, so `OldNameRemover` deletes the old one.
- **Time:** reading takes longest (ffmpeg reads the whole video for that part, not only the sound), then the words. `Aligner._voices` keeps where people talk, so nothing is checked for voices twice: get them with `VoicesAsync`. In syncs, words are compared before the 8 and 14 part steps when the language is surely the same. Audio without a language: after two clear places in another language than the subtitles', no more words are compared, and `FixQueue._spoken` remembers it for the video's other subtitles.
- `SubtitleDocument` rewrites only the times; every other byte stays as it was.
- `FixQueue` does a few jobs at a time (`Lanes`: a limit that can change, never the same file twice, `null` runs alone). `Specs` chooses the number when the setting is 0. The graphics card is used by one at a time (`SpeechEngine.GpuLane`), which also keeps the `gpu-busy` file right. The model downloads in the background; until it's there, only the speech pattern is used.
- `BulkSync` checks a season, a show or everything through the same turns (`FixQueue.CheckAsync`), speech pattern first (`AlignRequest.Many`). Its place is in `sync.json` (`Position`, plus `Ahead` for videos after it that are done too), so it carries on after a restart; `checked.json` holds what was checked, by file and its time. Undoing marks the file as checked, or the next sync would move it again. It never overrules a match by hand. New videos (`CheckNew`) wait in `new.json` until nothing has changed for two minutes and Jellyfin has read the file, then go before the rest of a running sync; `SUBTITLETIMINGFIX_TEST_SETTLE` shortens the wait (minutes).
- `RunningTasks.cs` shows a sync or a retry as a Jellyfin task. The tasks only follow the work (`TaskStarter` starts them); `Follow` keeps one that comes too late from starting a new sync, and a task that ends because Jellyfin stops must not stop the sync, or it wouldn't carry on after the restart.
- **With Live Subtitles** (kylerobi/jellyfin-plugin-live-subtitles, which makes subtitles from the sound with a copy of this speech engine): `ModelStore` also looks in that plugin's folder, and waits for a download that is going on there; that plugin does the same with this one's folder. Both take turns on the graphics card through a semaphore in `AppDomain` data (`KyleRobi.SpeechGpuLane`). Keep these names, the file names and `runtimes/` the same in both. It also reads `checked.json` and `history.json` (`Changes` with `Written`, `ByHand`, `Failures` with `Key`) to see which subtitles were synced, so keep those files, fields and the form of the keys.
- `GpuChoice` keeps the measured speeds and a "busy" file, so a driver crash that takes Jellyfin down turns the graphics card off for a while (`AfterCrash`, longer each time, so a bad driver can't end Jellyfin over and over). A normal stop clears the file, unless one use has gone on for `Hanging`. Drivers that crashed while they were loaded aren't loaded until the wait is over, and that needs a restart, because they can only be loaded once.
- **Stream numbers:** Jellyfin 12 counts external subtitles first, so its indexes change when a subtitle is added, and they aren't ffmpeg's. Use `Track.IndexInFile` for ffmpeg and `Track.Id` for requests. Jellyfin also caches subtitles it took out of a video under these numbers, so after a renumbering it returns another language: read them with `AudioReader.SubtitlesAsync`, and `SubtitleStore.Refresh` deletes that cache.
- **In the player** (`client.js`): Jellyfin's `playbackManager` comes from its webpack modules (found by what the module contains, so it survives new ids). Choosing the track off and on loads the file again. After a new file, `show` renumbers the streams the player knows and sets the audio track, which makes most browsers start the stream again. The menu entry keeps the chosen track's `data-id`, so Jellyfin does nothing with it itself.
- **No AVX2** (common in virtual machines): only `libggml-cpu` of the Vulkan build needs it, so `SpeechEngine.WithoutAvx2` loads that file from the NoAvx build. Test with `DOTNET_EnableAVX2=0`.
- Jellyfin's API leaves out null values, so in the web files test with `!x`, not `x === null`.
- **whisper.cpp can end the whole process** (a failed WHISPER_ASSERT takes Jellyfin down, no exception): timing words (DTW) in under 0.16 s of audio does. `SpeechEngine.ReadAsync` avoids it with a single segment, a word limit and a minimum clip length; keep all three. After changing whisper.cpp or these options, run hundreds of clips through it.
- Jellyfin's Docker image has no libgomp (shipped in `runtimes/`), and its Vulkan loader and Intel/AMD drivers are in `/usr/lib/jellyfin-ffmpeg/lib`.
- No Windows native libraries in the zip: Jellyfin tries to load every `.dll` it finds.
- The settings page and `client.js` must show file names and titles with `textContent` only.

## Test builds before pull requests

The maintainer tests every change on their own server **before** a PR is opened, through the beta catalog (no zip files):
1. Commit on the working branch and push. **Don't open a PR yet.**
2. Ask the maintainer, then push the same commit to `beta`. The workflow publishes `beta-<version>` and adds it to `manifest-beta.json` (KyleRobi Beta catalog). Tell them the version and what to test.
3. Open the PR only after they confirm it works.

Test builds are numbered `<latest release>.<100 + commit count>` (`0.1.0.<n>` before the first release).

## Testing

- Docker `jellyfin/jellyfin:latest` with the build output in `/config/plugins/SubtitleTimingFix_<v>/`, next to Jellyfin Enhanced. Its report window needs a Seerr answer; a small stand-in server is enough.
- `SUBTITLETIMINGFIX_TEST_MODELS` replaces the address the speech models come from. `SUBTITLETIMINGFIX_TEST_VULKAN=1` uses Vulkan without a graphics card (Mesa's llvmpipe).
- Measure matching with real videos that have correct subtitles: shift them, fix them, compare with the original. Live captions are late by themselves and unsuitable.

## Releases

- v0.x are betas; v1.0.0 is the first production release.
- Releases happen after the PR is merged, from the latest `main`, with the **Publish release** button, only after asking the maintainer and getting a yes each time:
  `gh api -X POST repos/kylerobi/jellyfin-plugin-subtitle-fixer/actions/workflows/build.yml/dispatches -f ref=main -f 'inputs[release_version]=X.Y.Z' -f 'inputs[changelog]=What changed, for people updating'`
- Never delete or recreate a release after the workflow ran; never edit `manifest.json` by hand except to remove a broken entry or reword a changelog. A release's version can't be reused.
- After any beta or release, refresh the catalog: `gh api -X POST repos/kylerobi/jellyfin-plugin-repo/actions/workflows/update-catalog.yml/dispatches -f ref=main`.
- Changelogs are for users, in plain words (`Changelog:` lines in commit messages; `Changelog: none` to skip).

## Tabs and Menus notice

The settings page starts with a notice that asks for the Tabs and Menus plugin (`needsTabsAndMenus`). Every plugin of the catalog has the same block; its source is `docs/needs-tabs-and-menus.html` in jellyfin-plugin-tabs-and-menus. Change it there first, then copy it. A production release with it has to come after Tabs and Menus 2.1.0.
