![Rewind Cat: Save what just happened. A pixel cat watches the sunset over a neon city.](docs/rewind-cat.webp)

# Instant replay and clip editing for macOS and Windows

**Rewind Cat** is a free, open-source screen recorder with a built-in clip editor.
Turn on replay, then press one shortcut to save the last two minutes of video
and audio as an MP4. Search the English transcript for a spoken line, jump to
that moment and trim or caption the clip offline.

[Download Rewind Cat for macOS or Windows](https://github.com/Rixcy/rewindcat/releases/latest)
or [build from source](docs/guide.md#build-and-test)
under the [MIT License](LICENSE).

[User guide](docs/guide.md) ·
[Updates](docs/guide.md#update-rewind-cat) ·
[CLI for agents](docs/agents.md) ·
[Privacy](docs/guide.md#what-stays-on-the-device) ·
[Website](https://rewindcat.com/)

## Save your first replay

[Set up Rewind Cat](docs/guide.md#save-your-first-replay) on **macOS 15+** or
**Windows 10/11 (x64)**.

1. In **Capture & audio**, choose **Current window**, turn on **Microphone**
   and select **Start replay**.
2. Switch to the window you want to record. Wait for **Replay on**, then say
   “Please tell me you clipped that.” Give it a few seconds and press
   <kbd>⌘⇧9</kbd> on Mac or <kbd>Ctrl+Shift+9</kbd> on Windows.
3. Click **Clip saved** to watch the MP4, or press <kbd>⌘⇧8</kbd> on Mac or
   <kbd>Ctrl+Shift+8</kbd> on Windows. Once the English transcript appears
   in **Clips**, search for `clipped` and select the timestamp to play back your line.

Rewind Cat saves what’s already in memory, even if it’s only a few seconds.
The MP4 and matching `.txt` transcript go to `Downloads/Rewind Cat` by default.

## From two minutes to a 12-second highlight

In this example from the fictional game *Port Echo*, a [search for `clipped`](docs/guide.md#find-a-moment)
turns up two matches. At **0:32** someone clipped the railing. At **1:53**
you hear “Please tell me you clipped that” as the helicopter flies past.

![The Clips library shows both matches beside a helicopter flying past a bridge. The Discord line at 1:53 is highlighted in the transcript.](Site/assets/library.webp)

To include the warning, click **“Chopper on your left!”** at **1:48**.
Choose **Edit** and press <kbd>I</kbd> to keep the last 12 seconds.
**Save cut** creates a new clip and leaves the original intact.

![The editor shows the 12-second cut with the playhead five seconds in and separate waveforms for Discord and the microphone.](docs/timeline.webp)

In **Export**, select **Discord** and **YouTube** to [export two versions at once](docs/guide.md#export-several-versions-of-a-cut).
The Discord copy fits within 10 MB. Both files stay on your computer.

## Control what goes into a clip

- **Record up to three apps** instead of the whole screen. One shortcut saves
  a separate MP4 for each app. You can also [save by voice](docs/guide.md#save-a-clip-with-your-voice).
- **Keep chat, skip the music.** On macOS and Windows 11,
  [choose Discord and your mic](docs/guide.md#watch-apps-and-isolate-their-audio)
  and enable **Keep separate tracks**. Choose **Detach audio** in the editor
  to adjust each volume.
- **Mute a word.** Choose **Censor**, click the word in the transcript and
  select **Save copy**. You can also [filter swearing automatically](docs/guide.md#censor-swearing)
  in audio and captions.

## Use the command line

With Rewind Cat running, [add the bundled CLI to your path](docs/agents.md#find-the-command).
Run `reelbackctl status`. If `canSave` is `true`, try saving the last 15 seconds.

```sh
reelbackctl snip 15
```

You’ll get local file paths as JSON. Use `reelbackctl record 10` for the
**next** 10 seconds or
`reelbackctl search "clipped"` to find saved lines, even while replay is paused.

## License

Rewind Cat is available under the [MIT License](LICENSE).
[Bundled third-party software](THIRD_PARTY.md) keeps its own licenses.
