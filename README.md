# Subtitle Fixer

A Jellyfin plugin that moves subtitles that are too early or too late to the right time. Someone picks **Fix the timing** for an episode or movie; the plugin listens to a small part of the audio, finds the same moment in the subtitles, and moves the whole file by the difference.

It was called Subtitle Timing Fix up to version 1.1.0. Updating keeps the settings, the history and the originals.

- **Only when asked.** Nothing runs by itself, unless you turn on the check of new movies and episodes.
- **One or many.** Administrators can also sync a season, a whole show or everything at once.
- **Where people find it.** With [Jellyfin Enhanced](https://github.com/n00bcodr/Jellyfin-Enhanced), it's in the **Report issue** window, under **Subtitles**. Where that isn't offered, it's in the ⋮ menu of an episode or movie. While watching, the video player's subtitle menu has **Sync these subtitles**.
- **Little work for the server.** It listens to about half a minute near the start and another near the end instead of the whole video. You choose how many it does at the same time.
- **Different languages.** If the audio and the subtitles are in the same language, it recognizes the words. If they aren't, it compares when people talk with when lines appear.
- **Subtitles made for another film speed** (such as 25 instead of 23.976 frames per second) are stretched to fit.
- **Differences that change along the video**, for example because a moment was cut or added, are followed: it listens at a few more places and moves every line by what fits there.
- **Leaves the file alone when it isn't sure.** The video is then listed in the settings, where an administrator can match a line by hand.
- **Preview.** Administrators can play half a minute of a video with what is said next to what the subtitles have there, to see whether they belong together.
- **Undo.** Originals are kept for 30 days, or as long as you choose. The person who asked for a fix, and administrators, can undo it.

## What it can't do

- Picture subtitles (Blu-ray PGS, DVD VobSub) have no text times to change.
- Subtitles for a longer cut of the video keep the lines of scenes this video doesn't have; those flash by at the cut. When there are too many of them, or it isn't clear where the videos differ, the plugin says so and changes nothing. With audio in another language, it finds such jumps by when people talk: up to five of them, at least three minutes apart, in videos of ten minutes or more.
- The option shows in Jellyfin's web client and in apps built on it. Other apps don't load it, but they do play the fixed subtitles.
- Automatic fixing needs Jellyfin on Linux (x64 or arm64), which includes the Docker image. On other systems the plugin loads, but only shifting by hand is available.

## Install

Needs Jellyfin 12.

1. In Jellyfin, open **Dashboard → Plugins → Repositories**, click **+** and add:
   - Name: `KyleRobi`
   - URL: `https://raw.githubusercontent.com/kylerobi/jellyfin-plugin-repo/main/manifest.json`
2. Install **Subtitle Fixer** from the catalog and restart Jellyfin. The download is about 21 MB, because the speech engine comes with it.
3. Reload the web client.

**Tabs and Menus:** Subtitle Fixer is meant to run together with [Tabs and Menus](https://github.com/kylerobi/jellyfin-plugin-tabs-and-menus). If that plugin is missing, the settings page offers to install it; if you still have Custom Tabs, it offers to replace it and keeps your tabs and settings. Subtitle Fixer works without it too.

Jellyfin must be allowed to write in the folder where the subtitles are.

## What happens to the files

- **Subtitle files next to the video** (`.srt`, `.vtt`, `.ass`, `.ssa`) are changed in place. Only the times change; text, styling and encoding stay as they were. If the file is a hard link or a symbolic link, the other copy isn't touched.
- **Subtitles inside the video** aren't touched. The moved copy is saved as a new track called **Timing fixed**, next to the video or in Jellyfin's metadata folder, depending on the library's setting.

## While watching

Choose the subtitles in the video player, open the subtitle menu again and press **Sync these subtitles**. The video keeps playing, and the moved subtitles appear by themselves, with **Undo** next to the result. For subtitles inside the video, and ones burned into the picture, the video reloads for a moment at the same place.

After a fix from anywhere else, start the video again; a player that is already open keeps the old times.

## Sync a season, a show or everything

**Dashboard → Subtitle Fixer** has three tabs: **Sync now**, **Settings** and **History**.

In **Sync now**, search for a show and press **Sync all episodes**, or **Seasons** to pick one season or episode. **Sync everything** checks every movie and episode.

- Several subtitles are checked at the same time if the server can handle it (see **Subtitles checked at the same time** below). The tab shows how far it is and whether the graphics card or the processor recognizes the words, and **Stop** ends it. **Resume** carries on with a stopped sync later, from the same place. After a restart of Jellyfin it carries on where it was.
- It waits while someone is watching (you can turn that off), and fixes that people ask for are done in between.
- Nobody looks at each result, so it's more careful than a single fix: subtitles that are less than a second off are left alone, and so are ones you matched by hand.
- Subtitles inside the videos are skipped unless you tick the option. They're nearly always right, and getting them out means reading each whole video.
- The next sync only checks subtitles that are new or changed, unless you tick **Check ones again that were checked before**.
- **History** lists everything that was moved. **Undo all** puts back the originals of a whole sync, as far as they're still kept: the newest 2,000 fixes, for 30 days unless you change it.

### In Jellyfin's tasks

While a sync or **Try all again** runs, it's also shown under Jellyfin's running tasks, with its progress and a stop button. In **Dashboard → Scheduled Tasks** you can start **Sync subtitles** yourself or give it a schedule: it carries on with a stopped sync, or checks everything that is new or changed.

### Subtitles for another video

When the plugin hears clear speech in several places and none of it is in the subtitles, it says they're for another video. For an episode, it also looks through the subtitle files of the same season, and names the episode whose files have the right lines.

- **Preview** plays half a minute of the video, with what is said next to what the subtitles have there.
- **Move to S01E05** gives the file to the episode it's for, when the plugin found that by listening to the closest episodes of the season. The file gets that episode's name, and its timing is corrected there. A wrong file that is in the way moves on to its own episode, so files can swap places; if its episode isn't known, it's replaced. A right file stays, and the new one goes next to it with "Moved" in its name. **Move all** does this for the whole list.
- To do this by itself, choose when under **Settings → Move wrong subtitles to the right episode by themselves**: only for new episodes and new subtitle files, or for everything that is checked. It's off by default. Finding the episode takes up to about two minutes for each wrong file, and nothing for the others. During a sync, it waits until the season is done. **History** can undo each move as a whole.
- **Delete file** deletes a subtitle file next to the video, and **Delete all** those for other videos. A copy is kept as long as fixes are, so **History** can put them back.

A subtitle downloader such as Bazarr can download the same file again, unless you block it there.

### Subtitles in another language than the audio

When listening isn't clear enough, the plugin looks at the subtitles inside the video, which are nearly always on time. Lines in any language appear at about the same moments, so the file can follow those, also when they're pictures (Blu-ray, DVD).

### Forced subtitles

Forced subtitles only have the few lines spoken in another language. That's usually too little to match by listening, so the plugin looks for the same lines in the video's **full subtitles in the same language**. It matches those to the audio and puts the forced lines at the same places.

- The full subtitles can be a file next to the video or a track inside it. A sync only uses the ones inside when you tick the option for subtitles inside the videos.
- They don't need the right times themselves, and the wording may differ a little.
- Without full subtitles it still tries by listening. That works when the lines are in the language that is spoken and close together; otherwise the file is left alone. Once there are full subtitles, the next sync tries again.
- Forced subtitles that a sync can't match aren't listed under **Couldn't be matched**. You can still match them by hand from **Sync now** by searching for the video.

### New movies and episodes

Turn on **Settings → Check new movies and episodes by themselves** to check each one about two minutes after it's added. Subtitle files that are added later, for example by a subtitle downloader, are checked too. New videos go before the rest of a running sync and don't wait for people who are watching.

### Only some languages

Under **Settings → Subtitle languages** you can limit new videos, seasons, shows and **Sync everything** to the languages you pick. A single subtitle that someone picks is always checked.

## Match by hand

The **Sync now** tab also lists what the plugin couldn't match, with **Try again** and **Match by hand**. **Try all again** does the whole list in the background, which is useful after an update of the plugin. Subtitles that are deleted, or whose video is, disappear from the list by themselves. A single try is a little less strict than a sync of many, so it can find a match that the sync left alone. You can search for any other video there too, and **History** has **Match again by hand** for subtitles that were moved.

1. Press play and listen for a sentence that's in the list.
2. Press **Said now** next to that line at the moment it starts.
3. Play again and watch the preview. Use the small steps to fine-tune, then save.

If the lines are right at the start but wrong near the end, mark a second line near the end, and the speed is corrected too.

## Settings

| Setting | What it does |
| --- | --- |
| Speech model | How well words are recognized. It's downloaded from huggingface.co the first time (75, 142 or 466 MB) and checked against its published checksum. Until it's there, the plugin compares speech with lines, which needs no download. A model that [Live Subtitles](https://github.com/kylerobi/jellyfin-plugin-live-subtitles) already downloaded is used from there. |
| Turn speech into text on | The graphics card, the processor, or whichever is faster on this server. |
| Processor threads | Shared by the subtitles that a sync checks at the same time; a single fix that someone asks for gets all of them. 0 uses at most half of the processor, and at most 4 for each subtitle. |
| Subtitles checked at the same time | **Automatic** looks at the processor threads and the available memory and picks 1 to 4. You can also choose 1 to 8. Only one uses the graphics card at a time; the others read audio and look for speech meanwhile. More helps most when reading the videos is slow, such as over a network. |
| Days that a fix can be undone | 30. After that, a fix leaves the history and its kept original is deleted; the moved subtitles stay. 0 has no time limit. At most the newest 2,000 fixes are kept. |
| Only administrators can fix subtitles | Off by default: everyone can fix the subtitles of videos they can see, and a fix counts for everyone. |
| Always show the option in the ⋮ menu too | Also when the report window offers it. |
| Check new movies and episodes by themselves | Off by default. See [New movies and episodes](#new-movies-and-episodes). |
| Move wrong subtitles to the right episode by themselves | Off (default), only for new episodes and new subtitle files, or for everything that is checked. See [Subtitles for another video](#subtitles-for-another-video). |
| Subtitle languages | All by default. See [Only some languages](#only-some-languages). |

Audio is processed on the server and never sent anywhere.

### Graphics card

The speech engine uses Vulkan, which works with Intel, NVIDIA and AMD cards. In Docker, Jellyfin needs the same access as for transcoding:

- **Intel and AMD:** pass `/dev/dri` to the container. The drivers are part of Jellyfin's ffmpeg package.
- **NVIDIA:** use the NVIDIA runtime with `NVIDIA_DRIVER_CAPABILITIES=all`. The usual `compute,video,utility` leaves Vulkan out.

A virtual machine that hides AVX2 from its programs, as Proxmox's default processor types do, can use the card too. Giving it the processor type `host` still makes everything that runs on the processor faster.

Without a usable card, or if its driver fails, the processor does the work. If the card gives an error or a driver takes Jellyfin down, the plugin uses the processor for a while and then tries the card again by itself: 10 minutes after an error and an hour after a crash, and later each time it goes wrong again (at most a week). **Try the graphics card again** does it right away. When **Turn speech into text on** is set to the processor, the card is never tried. Restarting Jellyfin normally doesn't count as a problem.

## Build

`./build.sh` builds with the .NET SDK image into `dist/`. Copy the three DLLs and the `runtimes` folder into `plugins/Subtitle Fixer_<version>/`.

## Included software

- [whisper.cpp](https://github.com/ggml-org/whisper.cpp) and [Whisper.net](https://github.com/sandrohanea/whisper.net) 1.9.1 (MIT): the speech engine. `runtimes/` holds the unchanged Linux files of the Whisper.net.Runtime, Whisper.net.Runtime.NoAvx and Whisper.net.Runtime.Vulkan packages.
- [Silero VAD](https://github.com/snakers4/silero-vad) v6.2.0 (MIT): the voice detector.
- libgomp from GCC (GPL 3 with the GCC Runtime Library Exception), which Jellyfin's Docker image doesn't have.

The plugin itself is licensed under the [GPL 3](LICENSE).
