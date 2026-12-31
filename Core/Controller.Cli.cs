namespace Reelback;

internal sealed partial class Controller
{
    private CancellationTokenSource? recording;

    public void Listen(string directory) => ControlServer.Start(directory, Control, lifetime.Token);

    private async Task<object> Control(ControlRequest command, CancellationToken client)
    {
        client.ThrowIfCancellationRequested();
        if (command.Action == "status") return StatusReply();
        if (settings.Enabled == null) throw new InvalidOperationException("Complete setup in Rewind Cat first.");
        if (suspended) throw new InvalidOperationException("Unlock the session before controlling replay.");
        if (command.Seconds > settings.Seconds)
            throw new ArgumentException($"The configured replay limit is {settings.Seconds} seconds.");

        if (command.Clip != null) return await Convert(command, client);

        SaveResult result;
        switch (command.Action)
        {
            case "pause":
                SetReplay(false);
                return StatusReply();
            case "start":
                SetReplay(true);
                if (ReadStatus().State == "blocked")
                    throw new InvalidOperationException(error ?? capture?.Warning ?? "Replay is blocked.");
                return StatusReply();
            case "snip":
                result = await Save("cli", command.Seconds);
                break;
            case "record":
                result = await Record(command.Seconds!.Value, client);
                break;
            case "search":
                string folder = settings.Folder;
                var matches = await Task.Run(() => index.Search(folder, command.Query), client);
                return new
                {
                    ok = true, query = command.Query,
                    clips = matches.Select(item => new
                    {
                        item.Clip.Source, video = item.Clip.Video,
                        transcript = item.Clip.HasText ? item.Clip.Text : null,
                        cues = item.Cues
                    })
                };
            default: throw new ArgumentException("Unknown command.");
        }
        return new
        {
            ok = result.Error == null, error = result.Error,
            clips = result.Clips.Select(item => new
            {
                item.Source, item.Seconds, video = item.Clip.Video, transcript = item.Clip.HasText ? item.Clip.Text : null
            })
        };
    }

    private object StatusReply()
    {
        var (sources, _, state, warning, canSave) = ReadStatus();
        return new
        {
            ok = true, state = settings.Enabled == null ? "setup" : suspended ? "suspended" : state,
            running = capture != null, recording = recording != null, saving, exporting, canSave, warning,
            limit = settings.Seconds, settings.CurrentWindow, settings.Applications, settings.SystemAudio, settings.MatchAudio,
            settings.AudioApps, settings.Mic, sources, waitingAudio = capture?.WaitingAudio
        };
    }

    // Run one of these at a time, including exports from the library, so queued
    // conversions can't use up the listeners that status and pause need.
    private async Task<object> Convert(ControlRequest command, CancellationToken client)
    {
        if (exporting) throw new InvalidOperationException("Another export is running. Retry when it finishes.");
        var current = settings;
        var clip = Clip.FindFile(current.Folder, command.Clip!);
        exporting = true;
        Update();
        try
        {
            await processing.WaitAsync(client);
            try
            {
                using var job = media.Begin();
                var source = await Task.Run(() => media.Describe(clip.Video, client), client);
                var range = ClipRange.Within(source, command.From, command.To);
                return command.Action switch
                {
                    "frames" => await SaveFrames(job, clip, source, range, command, client),
                    "trim" => await Trim(job, clip, source, range, command.Name ?? "Trim", current, client),
                    _ => await ExportCopy(job, clip, source, command.From == null && command.To == null ? null : range,
                        command.Format ?? current.ExportFormat, command.Burn, current, client),
                };
            }
            finally { processing.Release(); }
        }
        finally { exporting = false; Update(); }
    }

    private async Task<object> SaveFrames(Media.Job job, Clip clip, EditSource source, ClipRange range,
        ControlRequest command, CancellationToken token)
    {
        string exports = ExportsFolder(clip);
        int? count = command.Count ?? (command.Interval == null && !command.Scene ? 10 : null);
        var frames = await Task.Run(() => media.Frames(job, clip.Video, source, range, command.Interval, count,
            ControlRequest.MaxFrames, token), token);
        string stem = Path.Combine(exports, clip.Id + " - Frames"), folder = stem;
        for (int n = 2; Path.Exists(folder); n++) folder = $"{stem} ({n})";
        Directory.CreateDirectory(folder);
        try
        {
            // The work folder can be on another volume, so move files, not the folder.
            var saved = frames.Select((frame, i) =>
            {
                string path = Path.Combine(folder, FormattableString.Invariant($"frame-{i + 1:0000}-{frame.Seconds:0.000}s.png"));
                File.Move(frame.File, path);
                return new { seconds = frame.Seconds, path };
            }).ToArray();
            return new { ok = true, frames = saved };
        }
        catch { Directory.Delete(folder, true); throw; }
    }

    private async Task<object> Trim(Media.Job job, Clip clip, EditSource source, ClipRange range, string name,
        Settings current, CancellationToken token)
    {
        name = CutExports.Name(name);
        var (video, cues) = await PrepareCopy(job, clip, source, range, current, current.Transcribe, token);
        var captions = current.Burn && cues is { Length: > 0 } ? cues : null;
        string file = await Task.Run(() => media.Encode(job, video, "mp4", captions, token, range), token);
        double seconds = await Task.Run(() => media.Describe(file, token).Duration, token);
        var trimmed = Clip.New(clip.Folder, DateTime.Now, name);
        File.Move(file, trimmed.Video);
        try { if (cues != null) trimmed.WriteTranscript(data, cues); }
        finally { ListClips(); }
        return new { ok = true, video = trimmed.Video, transcript = cues == null ? null : trimmed.Text, seconds };
    }

    private async Task<object> ExportCopy(Media.Job job, Clip clip, EditSource source, ClipRange? range, string format,
        bool burn, Settings current, CancellationToken token)
    {
        if (format == "m4a" && burn) throw new ArgumentException("Burned captions need a video format.");
        if (format == "m4a" && source.Tracks.Length == 0) throw new ArgumentException("There is no audio in this clip.");
        ExportsFolder(clip);
        bool caption = burn && !source.Burned;
        var (video, cues) = await PrepareCopy(job, clip, source, range ?? ClipRange.Within(source, null, null),
            current, caption, token);
        var captions = caption ? cues ?? [] : null;
        string file = await Task.Run(() => media.Encode(job, video, format, captions, token, range), token);
        double seconds = await Task.Run(() => media.Describe(file, token).Duration, token);
        file = MoveToExports(clip, format, file);
        return new { ok = true, file, bytes = new FileInfo(file).Length, seconds };
    }

    // Preserve saved corrections. Track exclusions apply to new text, never
    // to the audio check, even for a copy with no captions or transcript.
    private async Task<(string Video, Cue[]? Cues)> PrepareCopy(Media.Job job, Clip clip, EditSource source,
        ClipRange range, Settings current, bool text, CancellationToken token)
    {
        if (!text && !current.CensorSwearing) return (clip.Video, null);
        var cues = clip.Cues(data) is { } saved
            ? Media.Carry([new(clip.Video, range.From, range.To, 0) { Cues = saved }], []) : null;
        var skip = current.SkipTracks ?? [];
        bool transcribe = text && cues == null && source.Tracks.Length > 0 && source.Voices(skip).Length > 0;
        if (current.CensorSwearing)
        {
            var clean = await Task.Run(() => media.CensorClip(job, clip.Video, cues, token, range), token);
            if (transcribe) return (clean.File, [.. clean.Cues.Where(c => !skip.Contains(c.Speaker, StringComparer.OrdinalIgnoreCase))]);
            return (clean.File, text && cues != null ? clean.Cues : null);
        }
        if (transcribe) cues = [.. await Task.Run(() => media.Transcribe(clip.Video, skip, token, range), token)];
        return (clip.Video, cues);
    }

    // A command must not write outside the save folder through a link.
    private static string ExportsFolder(Clip clip)
    {
        var exports = Directory.CreateDirectory(Path.Combine(clip.Folder, "Exports"));
        return exports.Attributes.HasFlag(FileAttributes.ReparsePoint)
            ? throw new IOException("Exports is a link. Replace it with a folder in your save folder.") : exports.FullName;
    }

    private async Task<SaveResult> Record(int seconds, CancellationToken client)
    {
        if (recording != null) throw new InvalidOperationException("A timed recording is already running.");
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(client);
        recording = timer;
        Task<SaveResult> save;
        try
        {
            long since = TimeProvider.System.GetTimestamp();
            Start();
            Update();
            await Task.Delay(TimeSpan.FromSeconds(seconds), timer.Token);
            timer.Token.ThrowIfCancellationRequested();
            // Save freezes the packets before its first await. Release temporary
            // devices immediately, even if captions take several more minutes.
            save = Save("cli", seconds, since);
        }
        finally
        {
            recording = null;
            if (settings.Enabled == false) Stop();
        }
        return await save;
    }
}
