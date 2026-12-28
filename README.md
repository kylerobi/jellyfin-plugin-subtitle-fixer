# Subtitle Timing Fix

A Jellyfin plugin that moves subtitles that are too early or too late to the right time. Someone picks **Fix the timing** for an episode or movie; the plugin listens to a small part of the audio, finds the same moment in the subtitles, and moves the whole file by the difference.

- **Only when asked.** Nothing runs in the background or during library scans.
- **Where people find it.** With [Jellyfin Enhanced](https://github.com/n00bcodr/Jellyfin-Enhanced), it's in the **Report issue** window, under **Subtitles**. Where that isn't offered, it's in the ⋮ menu of an episode or movie.
- **Little work for the server.** It listens to about half a minute near the start and another near the end instead of the whole video, one video at a time.
- **Different languages.** If the audio and the subtitles are in the same language, it recognizes the words. If they aren't, it compares when people talk with when lines appear.
- **Subtitles made for another film speed** (such as 25 instead of 23.976 frames per second) are stretched to fit.
- **Leaves the file alone when it isn't sure.** The video is then listed in the settings, where an administrator can match a line by hand.
- **Undo.** Every original is kept. The person who asked for a fix, and administrators, can undo it.

## What it can't do

- Picture subtitles (Blu-ray PGS, DVD VobSub) have no text times to change.
- Subtitles for another cut of the video, with scenes added or removed, need more than one shift. The plugin says so and changes nothing.
- The option shows in Jellyfin's web client and in apps built on it. Other apps don't load it, but they do play the fixed subtitles.
- Automatic fixing needs Jellyfin on Linux (x64 or arm64), which includes the Docker image. On other systems the plugin loads, but only shifting by hand is available.

## Install

Needs Jellyfin 12.

1. In Jellyfin, open **Dashboard → Plugins → Repositories**, click **+** and add:
   - Name: `KyleRobi Beta`
   - URL: `https://raw.githubusercontent.com/kylerobi/jellyfin-plugin-repo/main/manifest-beta.json`
2. Install **Subtitle Timing Fix** from the catalog and restart Jellyfin. The download is about 21 MB, because the speech engine comes with it.
3. Reload the web client.

Jellyfin must be allowed to write in the folder where the subtitles are.

## What happens to the files

- **Subtitle files next to the video** (`.srt`, `.vtt`, `.ass`, `.ssa`) are changed in place. Only the times change; text, styling and encoding stay as they were. If the file is a hard link or a symbolic link, the other copy isn't touched.
- **Subtitles inside the video** aren't touched. The moved copy is saved as a new track called **Timing fixed**, next to the video or in Jellyfin's metadata folder, depending on the library's setting.

Start the video again after a fix; a player that is already open keeps the old times.

## Match by hand

**Dashboard → Subtitle Timing Fix** lists what the plugin couldn't match. You can also pick any other video, or press **Match again by hand** on a subtitle it already changed.

1. Press play and listen for a sentence that's in the list.
2. Press **Said now** next to that line at the moment it starts.
3. Play again and watch the preview. Use the small steps to fine-tune, then save.

If the lines are right at the start but wrong near the end, mark a second line near the end, and the speed is corrected too.

## Settings

| Setting | What it does |
| --- | --- |
| Speech model | How well words are recognized. It's downloaded from huggingface.co the first time (75, 142 or 466 MB) and checked against its published checksum. Until it's there, the plugin compares speech with lines, which needs no download. |
| Turn speech into text on | The graphics card, the processor, or whichever is faster on this server. |
| Processor threads | 0 uses half of them, at most 4. |
| Only administrators can fix subtitles | Off by default: everyone can fix the subtitles of videos they can see, and a fix counts for everyone. |
| Always show the option in the ⋮ menu too | Also when the report window offers it. |

Audio is processed on the server and never sent anywhere.

### Graphics card

The speech engine uses Vulkan, which works with Intel, NVIDIA and AMD cards. In Docker, Jellyfin needs the same access as for transcoding:

- **Intel and AMD:** pass `/dev/dri` to the container. The drivers are part of Jellyfin's ffmpeg package.
- **NVIDIA:** use the NVIDIA runtime with `NVIDIA_DRIVER_CAPABILITIES=all`. The usual `compute,video,utility` leaves Vulkan out.

Without a usable card, or if its driver fails, the processor does the work. If a driver ever takes Jellyfin down, the plugin notices after the restart and stops using the card until you press **Try the graphics card again**.

## Build

`./build.sh` builds with the .NET SDK image into `dist/`. Copy the three DLLs and the `runtimes` folder into `plugins/Subtitle Timing Fix_<version>/`.

## Included software

- [whisper.cpp](https://github.com/ggml-org/whisper.cpp) and [Whisper.net](https://github.com/sandrohanea/whisper.net) 1.9.1 (MIT): the speech engine. `runtimes/` holds the unchanged Linux files of the Whisper.net.Runtime, Whisper.net.Runtime.NoAvx and Whisper.net.Runtime.Vulkan packages.
- [Silero VAD](https://github.com/snakers4/silero-vad) v6.2.0 (MIT): the voice detector.
- libgomp from GCC (GPL 3 with the GCC Runtime Library Exception), which Jellyfin's Docker image doesn't have.

The plugin itself is licensed under the [GPL 3](LICENSE).
