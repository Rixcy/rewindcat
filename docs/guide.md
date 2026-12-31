# Rewind Cat guide

[Overview](../README.md) · [Apps and audio](#watch-apps-and-isolate-their-audio) ·
[Clips and captions](#use-clips-and-captions) · [Editor](#cut-a-highlight-without-leaving-rewind-cat) ·
[Export](#export-several-versions-of-a-cut) · [Privacy](#what-stays-on-the-device) · [Build and test](#build-and-test)

## Save your first replay

1. [Download the installer from GitHub Releases](https://github.com/Rixcy/rewindcat/releases/latest)
   or [build one from source](#build-and-test).
   These preview builds have no verified publisher signature, so your
   operating system may ask you to approve them.
   - **macOS 15 or later:** open the Apple silicon or Intel disk image, drag
     Rewind Cat to Applications and open it from there. Grant **Screen & System
     Audio Recording** access in System Settings → Privacy & Security when
     prompted. Quit and reopen Rewind Cat if macOS asks.
   - **Windows 10 or 11, x64:** run Setup for your account. Use Windows 11
     for per-app audio. Window capture requires Windows Graphics Capture
     (Windows 10 version 1903 or newer) and a compatible GPU. The library needs
     [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/).
     If it’s missing, install the x64 Evergreen Runtime. For local transcription
     use an AVX2-capable CPU. Setup includes the Visual C++ runtime.
2. New setups default to **Current window**, all system audio, no microphone
   and two minutes. Upgrades keep your existing choice. In **Capture & audio**,
   choose **Main screen** to include everything on the main display or
   **Applications** to record apps separately. Choose 30 seconds, 1, 2 or 5 minutes.
   Changing the duration, capture mode or audio sources clears unsaved replay.
3. Turn on **Start at login** to run in the menu bar or system tray whenever
   you sign in. In **Clips & export**, choose your folder and default export.
   Press **Save settings** for Applications, or **Start replay** for the other
   modes. **Replay on** shows how much time you can save. If windows have
   different replay lengths, look for the time beside each window’s name.
   The speaker and mic icons show which audio goes into your clips.
   You can close the window without stopping replay.
4. Switch to the window you want to capture. Press **⌘⇧9** on Mac or
   **Ctrl+Shift+9** on Windows, or choose **Save replay**. In **Current window**,
   one clip includes the windows you switched between, in order, with the audio
   you selected. The picture may hold briefly while the next window starts.
   Clips spanning several apps are labelled **Multiple apps**. Opening Rewind Cat
   keeps the previous window as the source. If there’s no eligible window,
   replay waits rather than recording your whole screen.
5. Click **Clip saved** to open the MP4 in your video player. The shortcut
   shown there works even after the banner disappears, until you quit. It’s
   **⌘⇧8** on Mac or **Ctrl+Shift+8** on Windows. If 8 is taken, Rewind Cat
   tries 7 instead. If both are taken, use the banner. For a batch, it opens
   the first saved clip. Find the others in **Clips**.

Pausing discards unsaved history. Locking the session, sleep and quitting
also clear it. A manual pause persists across launches.

## Update Rewind Cat

After setup, Rewind Cat checks [GitHub Releases](https://github.com/Rixcy/rewindcat/releases)
at startup and every 24 hours while running. Select **View update** in Clips
or go to **Settings → Updates** and select **Check now**. To stop automatic
checks, turn off **Check for updates automatically** and save your changes.

1. Select **Download update**. You can keep recording while Rewind Cat downloads
   and verifies the installer for your computer.
2. Save any replay or settings you want to keep. Once active jobs finish,
   select **Quit & install**. Quitting clears the unsaved replay buffer.
3. On Windows, follow Setup and reopen Rewind Cat. On Mac, drag Rewind Cat
   into Applications, choose **Replace** and open it from Applications.
   You don’t need to uninstall first. Your saved clips and preferences stay in place.

## Save a clip with your voice

Turn on **Voice trigger** in **Capture & audio** to save without touching the
keyboard. It’s off by default and needs the microphone or a separate audio app.

1. Keep `Jarvis, clip it` and `clip that`, or add your own English phrases, up to
   five. Use 1 to 8 words. Two or more distinctive words work best. Capitals
   and punctuation don’t matter.
2. Under **Listen to**, pick the microphone or any app you record on its own
   track, such as Discord. Rewind Cat never listens to **All** system audio, so a
   game or a song can’t trigger a save there. Anyone you can hear in a
   chosen app can.
3. Under **Save the last**, choose 30 seconds, 1 or 2 minutes, or the full replay.

Pause for a moment, say the phrase and pause again. End with the phrase or add
“please” after it. Rewind Cat ignores “don’t clip that” and “clip that out”.
Similar words can still trigger a save, and an unusual name can be missed, so
try your phrase first. To stop voice saves without turning off the microphone,
turn off **Voice trigger** and select **Save changes**.

Look for **Voice trigger on** in the library or the icon’s menu. After a voice save
it ignores phrases for 20 seconds. It also stops listening while Rewind Cat saves,
transcribes or exports, and whenever replay is paused or the session is locked.

## Control replay from a terminal

Use the [CLI setup and instructions for agents](agents.md) to check the current
sources, save a snip, record a timed clip, look at frames, or trim and export
a clip. The same guide ships as `agents.md` in the Windows install folder or
the Mac app’s `Contents/Resources`.
While Rewind Cat runs, other processes under your account can control replay,
including resuming it after a pause, and convert clips in your save folder.
Quit the app to disable access.

## Watch apps and isolate their audio

In **Applications**, pick up to three open apps or type a name and press Enter.
Names match exactly, ignoring case. You can include `.exe` or `.app`.
Press **Done**, then **Save settings** or **Save changes**. Replay starts
automatically for open windows and waits for the others. Turn on **Start at
login** to watch for them whenever you sign in. Only saving a clip writes video
to disk. Closing an app does not save its session.

Rewind Cat checks every two seconds, even when the library is closed. It
opens no recording devices while waiting for the first matching window. To stop
watching an app, remove it from the list and save. Other selected apps keep
their replay. An empty list captures nothing.

Choose **Pause** in the library or **Pause all capture** from the tray or menu
bar for 15 minutes, an hour or until you resume. Saving settings keeps the pause
in place unless you choose **Save & resume**. Switching to a different capture
mode during a timed pause leaves capture paused until you resume manually.

![Capture & audio settings for a two-minute Port Echo replay with Discord, Microphone and Keep separate tracks enabled.](capture.webp)

Rewind Cat follows the largest capturable window of each matching process,
up to three at once. When two or more windows have replay available, choose
**Open clip saver** in the library. Uncheck any windows you don't want, then
save. You get one MP4 per selected window, ending when you opened the picker.
Recording continues while you choose. Press **Esc** to cancel without saving.
The shortcut still saves all available windows at once.

Save before closing a window or minimizing it on Windows. Losing or replacing
the window clears its buffer. Other apps keep recording, and reopening the
app starts a fresh buffer. Rewind Cat never switches to the desktop on its own.

Choose **Computer audio** separately from the picture:

- **Per app** gives each clip just that app’s sound.
- **Choose…** adds the same sources to every clip. Pick `Discord`
  alone to leave out a separate music player. An absent source stays silent.
  Sound isolation works per app, so it can’t split two tabs in the same browser.
- **All** includes other apps and notifications. **None** skips
  computer audio. You can add the default **Microphone** in any mode.

On macOS and Windows 11, choose up to three audio apps. With two or more
sources, **Keep separate tracks** saves the playback mix first and an extra
track for each source, including the mic if enabled. Turn it off to keep just
the mix. The clip player uses the mix. Transcripts use the separate tracks
when a clip has them, so each line shows who spoke. To change individual
sources later, keep separate tracks on and use **Edit → Detach audio**.

Pause for sensitive content and get permission before recording other people.
Protected video may appear black. If a device disconnects, check the library
warning. Rewind Cat retries failed sources while replay is on.

## Use clips and captions

Under **Clips**, each new replay shows how it was saved: **Voice**, **Shortcut**,
**Manual** (a button or menu) or **CLI** (a command-line request). When one
save captures several apps, each clip shows the same label. Rewind Cat keeps
the label in app data on this device. Older clips and edited copies have no label.

Existing save folders and older Reelback clips still work. For new installs the default folder is `Downloads/Rewind Cat`. A save writes an MP4 first. With
**Save a transcript** on (the default), Rewind Cat transcribes the audio in
English. The video and timestamped transcript share a filename.

```text
Rewind Cat 2026-12-23 20.14.06.251 - Port Echo.mp4
Rewind Cat 2026-12-23 20.14.06.251 - Port Echo.txt
```

With separate tracks, Rewind Cat transcribes each source on its own and merges
the lines by time. The track name follows the times:

```text
[00:00.340 - 00:03.780 | Discord] They are right behind us.
[00:02.810 - 00:04.250 | Microphone] I can see them.
```

Under **Clips & export**, turn off any **Tracks to transcribe** that you don’t
want in future transcripts and captions, such as loud game audio. With every
track off, the clip saves without a transcript. For a clip without text, choose
its tracks beside **Transcribe**. Once a transcript has two or more speakers,
the same buttons show or hide each one in the transcript, playback captions
and exports. They never change the TXT file. Clips with one track, and
transcripts from earlier versions, have no names. To transcribe a clip again,
move its TXT file out of the folder and press **Refresh clips**.

### Find a moment

Open **Clips** and press <kbd>⌘F</kbd> on macOS or <kbd>Ctrl+F</kbd> on Windows.
Type an app name or a phrase from a single transcript line. Search ignores
capitalization and looks in the current save folder. When you have clips from
several apps, choose one under the search box to narrow the results.

Press **Enter** to open the first matching line or click a timestamp under a
clip. Mint diamonds above the playback bar mark matching lines in that replay.
Use the arrows beside **Transcript** to move between them. In the search box,
**Esc** clears the text first, then the app filter.

### Play or export a clip

Click any transcript line to jump to it. **CC** toggles playback captions.
Right-click a clip to edit it, copy the video or transcript, transcribe a clip
without text, show it in Finder or Explorer, or export a copy. Keep Rewind Cat’s
original filenames so the library can find them. Changing folders leaves
previously saved files in place.

Point at a transcript line and press the pencil to correct it, or the bin to
delete it. **Enter** saves to the TXT file and **Esc** cancels. **CC** and
later exports use your wording. Captions already burned into a video don’t change.

To cut out something that was said, click its first line and Shift-click the
last, or drag across the lines. **Clip selection** opens the editor with just
that part of the replay and 0.3 seconds either side. If you had already
started a cut of that replay, undo brings it back until you leave the editor.

**Default export** preselects a format each time you export a copy. Originals
stay in MP4. **Export** writes to `Exports` under the save folder. MP4, MOV
and MKV keep separate tracks. M4A and Discord use just the playback mix.
Discord keeps the video at original quality if it fits, otherwise adjusts
resolution and bitrate and checks against 10,000,000 bytes. It never posts
to Discord. For permanent subtitles, enable **Burn in captions**
on an export. **Burn captions into video** in Settings permanently captions
future saves instead. Leave that off to keep clean originals. Review automatic
transcripts for errors before sharing.

### Censor swearing

To mute a word once, choose **Censor** beside **Transcript**. Click the word
you want to hide, or choose **Select swears**. Click a starred word to restore
it. Play the clip to check the timing, then choose **Save copy**. The new clip
shows stars in the transcript and captions and mutes that moment on every
audio track. The original stays in **Clips**. If there’s no transcript yet,
choose **Transcribe** first.

For automatic filtering, turn on **Settings → Clips & export → Censor swearing**.
Rewind Cat checks for common English swear words on this device, even with
**Save a transcript** off. New replays save only the censored version. Exports
and saved cuts use the filter too, including `reelbackctl trim` and
`reelbackctl export`. Existing clips stay as they are, so use **Export**
instead of **Copy** to filter one before sharing.

Check the result: speech recognition can miss words, and older or edited
lines may need estimated timing. Neither option removes captions already
in the picture.

## Cut a highlight without leaving Rewind Cat

1. In **Clips**, choose a replay. Click a transcript line or seek to the
   moment you want, then press **Edit**. Replay keeps running, so you can
   still save a new recording with the global shortcut.
2. Move the playhead to the first frame to keep and press **I**. Move to
   the end and press **O**. Or drag either edge of the clip. Hold the edge
   still to zoom in, then adjust it a frame at a time. **Space** plays the
   cut. **←** and **→** step one frame, or one second with **Shift**.
3. To remove a section in the middle, press **S** at each end, select the
   section and press **Delete**. The gap closes. Drag clips to reorder them.
   Double-click another recording in **Media** to add it at the end.
4. **Detach audio** puts each recorded source on its own track and drops
   the redundant mix. Select a sound to trim or move it, press **M** to
   mute it, or set its volume from 0 to 200%. Add music and effects under
   the picture. Sound stops at the end of the video.
5. Press **C** to crop. **9:16** makes a vertical video for Shorts, Reels
   or TikTok and applies to every clip. Drag the frame to choose what each
   clip shows. **Freeform** lets you drag any edge.
6. Press **B** and drag across a name, address or chat to blur it. The box
   covers the whole clip unless you press **Start here** or **End here**.
   With several clips, **All clips** copies the box to each one. It stays
   where you put it, so check that moving things don’t slip out.
7. **Save cut** creates a new MP4 in Clips with the edited sound. If
   transcripts are on, the cut keeps your saved lines, including corrections,
   with new timestamps. Rewind Cat transcribes the whole mix again if any sound
   you can hear is imported or has no transcript, or if you detached the audio
   and muted, trimmed or moved only some of the voices. Those new lines have
   no speaker names.
   Your original recording, separate tracks and text stay untouched.

Each replay has its own automatic draft. Return to it with **Edit** on the
original. The **Editor** button at the top opens a separate timeline for
the current save folder, even if you haven’t recorded anything. **Import**,
paste or drop local video and audio files, including MP4, MOV, MKV, WebM,
AVI, WMV, MP3 and WAV. Keep source files in place. **Clear** empties the
timeline without deleting media. Undo and redo last until you leave the editor.

| Windows | Mac | Action |
| --- | --- | --- |
| Ctrl+O | ⌘O | Import media |
| Ctrl+C / Ctrl+V | ⌘C / ⌘V | Copy and paste a clip |
| Ctrl+Z / Ctrl+Shift+Z | ⌘Z / ⌘⇧Z | Undo and redo |
| Ctrl+scroll | ⌘+scroll | Zoom near the pointer |
| Ctrl+S | ⌘S | Save cut to Clips |
| Ctrl+E | ⌘E | Export the timeline |

## Export several versions of a cut

Select **Export** in the editor, name the cut and check one or more presets.
For example, choose Discord for a copy up to 10 MB and YouTube for a
high-quality version. Both use the edited mix. Turn on a matching
TXT transcript or burn captions into the picture. Choose the destination
folder, then **Export**. Copy a finished file directly into a chat or show
it in Finder or Explorer. Nothing uploads automatically.

<img src="export.webp" width="550" alt="The 12-second Bridge flyby cut with Discord, YouTube, Save transcript and Burn in captions selected.">

Star presets to select them next time. With no stars, the editor uses your
default export when available. Edit a preset or add your own. Choose MP4,
MOV, MKV or audio-only M4A. For video, choose quality or a file size limit.
Rewind Cat checks the actual size before saving. You can cancel individual
versions and close the window while the others finish.

This preview accepts sources up to two hours long and exports timelines up
to 20 minutes with at most 64 video and audio clips combined, and 16 blur
boxes on each clip. The first picture, after any crop, sets the shape. HDR
sources convert to SDR for preview and export.

## What stays on the device

Capture, speech detection, transcription, editing and export run locally.
Rewind Cat never uploads your media and needs no account. [Update checks](#update-rewind-cat)
contact GitHub for public release information without sending a device ID,
settings or clips. Recording and editing work offline. Choose a folder
outside iCloud, OneDrive or other sync services if you want clips to stay only
on this computer. Clips and transcripts are ordinary, unencrypted files.

Rewind Cat keeps H.264 video (up to 1920 × 1080 at 30 fps) and 48 kHz audio
in memory. It evicts old packets by time and size. At two minutes the limit
is 120 MiB of buffered media per picture, up to 360 MiB for three pictures.
The process, encoders and saves need additional memory. Rewind Cat shares
common audio inputs and skips silent samples. Each extra window needs its
own encoder. Software encoding can use more CPU than hardware encoding.
Clips start on a decodable frame, so a full replay can be around one second
shorter, or shorter still if the byte limit wins.

With the voice trigger on, Rewind Cat also keeps the last six seconds of each chosen
input in memory. When someone finishes a short phrase, the bundled speech model
checks it on this computer and discards the sound and text. Neither is written to disk.

Recording alone writes no replay media to disk. Saves and exports use temporary
files. The editor may also make local previews for imported files or isolated
audio. It removes those previews when you leave the editor and cleans up
interrupted jobs on the next launch. Drafts store edits and file locations,
not a copy of the footage. Rewind Cat keeps word positions and times for the
censor tool separately from the TXT file, without a second copy of the text.
These timings, preferences, drafts and working files live in
`~/Library/Application Support/Reelback` on Mac or `%LOCALAPPDATA%\Reelback`
on Windows. Quit before uninstalling. Removing the app leaves your saved
clips, drafts and preferences in place.

## Build and test

Run these commands from the checkout root with a .NET 10-compatible SDK,
Node.js 22.12 or later and npm. The packaging script uses Bash, curl, unzip,
shasum and the two variable fonts in `Fonts/`. It builds the adapted
[CleanCut](https://github.com/Rixcy/CleanCut) timeline with Svelte and Vite,
verifies the media tools and model files and bundles the runtime. See
[THIRD_PARTY.md](../THIRD_PARTY.md) for sources and notices.

```sh
# On a Mac with Xcode, Python 3 and venv:
./build.sh osx-arm64
./build.sh osx-x64

# On Linux with NSIS 3.11 (amd64-unicode), GNU find and ImageMagick 7:
./build.sh win-x64
```

Installers go to `build/`. The Mac builds use ad hoc signing
without notarization. Windows Setup is unsigned. Before a public release, test
on physical Windows hardware, sign both installers and notarize the Mac app.

For an update, bump `Version` in `Directory.Build.props` before building.
Attach `RewindCat-win-x64.exe`, `RewindCat-osx-arm64.dmg` and
`RewindCat-osx-x64.dmg` to a public GitHub release tagged with that version
(for example, `v0.4.0`). Mark it as the latest stable release. The updater
requires a newer version, the exact asset name and GitHub’s SHA-256 digest.
It ignores drafts and prereleases.

```sh
# Fast checks use a controlled clock and no live capture devices.
npm --prefix Editor ci
npm --prefix Editor run check
npm --prefix Editor test
dotnet run --project Tests -c Release

# Audio/video integration on an Apple silicon Mac after packaging:
contents="build/osx-arm64/Rewind Cat.app/Contents"
dotnet run --project Tests -c Release -- \
  "$contents/MacOS" "$contents/Resources" /path/to/whisper.cpp/samples/jfk.wav
```

To check the CLI against synthetic pictures, use a separate build of the
command and the folder containing FFmpeg and ffprobe. For example, on Linux
with both tools in `/usr/bin` and libx264 and libass available, run:

```sh
dotnet build Cli -c Release
dotnet run --project Tests -c Release -- --cli /usr/bin Cli/bin/Release/net10.0/reelbackctl
```

To save a clip with a synthetic voice trigger, pass the folder containing FFmpeg
and ffprobe:

```sh
dotnet run --project Tests -c Release -- --voice /usr/bin
```

For the audio/video integration run, use the public [`jfk.wav` speech fixture](https://github.com/ggml-org/whisper.cpp/blob/master/samples/jfk.wav).
On Windows, pass the installed app directory for both the tools and models
directories. The tests use synthetic pictures to check simultaneous saves,
isolated tracks, caption timing, drafts, frame order, audio overlays, file
size limits, batch exports and cancellation without recording your screen.

### Check Minimize on macOS

1. Start replay, open a test clip in the editor and make a trim without saving it.
2. Click the yellow Minimize button. The window should disappear without
   leaving a thumbnail in the Dock. The cat should stay in the menu bar.
3. Move a test window on the recorded screen, then use the save shortcut.
   Rewind Cat should stay hidden.
4. From the cat menu, choose **Open Rewind Cat**. Check that one window
   comes forward with the trim intact. Play the new clip and check that it
   includes the movement.
5. Pause replay and repeat with **⌘M**. Reopen the window and check that
   replay is still paused. Close the window, reopen it from the cat menu,
   then quit and check that the icon disappears.

## Preview the homepage

Run `bash Site/build.sh` from the repository root and open `build/site/index.html`.
Only the contents of `build/site/` belong on the static host for
`https://rewindcat.com/`. The desktop WebView is separate.
