using System.Text.Json;

namespace Reelback;

// Commands, including the native tray and shortcut, run on the UI thread.
// Only the capture callbacks and media jobs run off that thread.
internal sealed partial class Controller : IDisposable
{
    private readonly IDesktop desktop;
    private readonly Preferences prefs;
    private readonly Media media;
    private readonly Updates? updates;
    private readonly string data;
    private readonly CutExports cuts;
    private readonly ClipIndex index = new();
    private readonly string triggerFile;
    private readonly Dictionary<string, string> triggers = [];
    private EditorSession? editor;
    private readonly SynchronizationContext ui = SynchronizationContext.Current!;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim processing = new(1), posters = new(1);
    private readonly HashSet<string> transcribing = [];
    private readonly System.Threading.Timer heartbeat;
    private Settings settings;
    private CaptureSet? capture;
    private (string? Name, Replay Replay)[]? pendingClips;
    private DateTime saverOpened;
    private readonly Func<string[], ISpeech> speech;
    private VoiceTrigger? voice;
    private bool saving, exporting, suspended, shortcut, login, visible;
    private string? chosenFolder, error, lastSave;
    private Clip? lastClip;
    private DateTime lastSaveAt;
    private CancellationTokenSource previews = new();
    public bool Busy => recording != null || saving || exporting || cuts.Busy || transcribing.Count != 0;
    private bool CanInstall() => visible && !suspended && !Busy && pendingClips == null && editor == null;

    public Controller(IDesktop desktop, string data, Media media, Func<string[], ISpeech>? speech = null, Updates? updates = null)
    {
        this.updates = updates;
        this.speech = speech ?? media.Listen;
        this.desktop = desktop;
        this.media = media;
        this.data = data;
        cuts = new(desktop, media, data, processing, Send, ListClips, lifetime.Token);
        prefs = new(data, desktop.Downloads);
        settings = prefs.Read();
        triggerFile = Path.Combine(data, "triggers.json");
        try
        {
            if (File.Exists(triggerFile)) triggers = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(triggerFile)) ?? [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { } // Older clips can be unlabelled.
        heartbeat = new(_ => ui.Post(_ => Tick(), null), null, 1000, 1000);
    }

    public void Launch(bool background)
    {
        try
        {
            media.CleanInterruptedJobs();
            login = desktop.OpenAtLogin;
            if (settings.Enabled == true) Start();
        }
        catch (Exception e) { error = e.Message; }
        if (!background || settings.Enabled == null || error != null) desktop.Show();
        Tick();
    }

    private void Tick()
    {
        if (lifetime.IsCancellationRequested) return;
        if (!suspended && settings.PausedUntil <= DateTimeOffset.UtcNow)
        {
            try { SetReplay(true); }
            catch (Exception e)
            {
                settings = settings with { PausedUntil = null };
                Stop(e.Message);
            }
        }
        else Update();
    }

    private void Start()
    {
        if (suspended || capture != null) return;
        error = null;
        shortcut = desktop.RegisterShortcut(settings.Applications is [] ? "" : settings.Shortcut);
        capture = new(desktop, settings, TimeProvider.System);
    }

    private void Stop(string? reason = null)
    {
        recording?.Cancel();
        pendingClips = null;
        StopVoice();
        capture?.Dispose();
        capture = null;
        desktop.RegisterShortcut("");
        shortcut = false;
        error = reason;
        lastSave = null;
        Update();
    }

    private void StopVoice()
    {
        voice?.Dispose();
        voice = null;
    }

    // A timed recording can run while replay is paused. Don't listen then.
    private void SyncVoice()
    {
        bool wanted = capture != null && settings.Enabled == true && settings.Applications is not [] && settings.VoiceTrigger;
        if (voice != null && (!wanted || !voice.Settings.SameVoice(settings))) StopVoice();
        if (wanted && voice == null)
        {
            voice = new(settings, speech, () => saving || exporting || processing.CurrentCount == 0,
                (source, phrase) => ui.Post(_ => _ = Heard(source, phrase), null), TimeProvider.System);
            voice.Start();
        }
        if (capture != null) capture.Voice = voice;
    }

    private async Task Heard(VoiceTrigger source, string phrase)
    {
        // Replay may have paused, or the shortcut started a save, since then.
        if (source != voice || saving) return;
        try
        {
            int? limit = settings.VoiceSeconds is int seconds ? Math.Min(seconds, settings.Seconds) : null;
            var result = await Save("voice", limit, phrase: phrase);
            if (result.Clips.Count == 0) source.Rearm();
            if (result.Error != null) throw new IOException(result.Error);
        }
        catch (Exception e)
        {
            if (lifetime.IsCancellationRequested) return;
            error = e.Message;
            Update();
        }
    }

    public void Suspend(bool value)
    {
        if (suspended == value) return;
        suspended = value;
        if (value) Stop();
        else if (settings.Enabled == true) { Start(); Update(); }
    }

    private void Toggle()
    {
        if (settings.Enabled == null) { desktop.Show(); return; }
        SetReplay(capture == null);
    }

    private void SetReplay(bool enabled, int minutes = 0)
    {
        var next = settings with { Enabled = enabled, PausedUntil = minutes == 0 ? null : DateTimeOffset.UtcNow.AddMinutes(minutes) };
        if (!enabled) Stop();
        prefs.Write(next);
        settings = next;
        if (enabled) Start();
        Update();
    }

    private void Apply(JsonElement message)
    {
        Settings next = message.GetProperty("settings").Deserialize<Settings>(Preferences.Json)!;
        // A draft can predate a pause from the tray. Only an explicit resume
        // may lift it, and a timer must never resume a different capture mode.
        bool resume = next.Applications is { Length: > 0 } && message.TryGetProperty("resume", out var r) && r.GetBoolean();
        next = next with
        {
            Enabled = resume || (settings.Enabled ?? true),
            PausedUntil = resume || next.Applications == null ? null : settings.PausedUntil,
        };
        if (next.Folder != settings.Folder && next.Folder != prefs.DefaultFolder && next.Folder != chosenFolder)
            throw new ArgumentException("Use Choose to pick a save folder.");
        next.Validate();
        if (!desktop.AppAudioSupported && (next.MatchAudio || next.AudioApps != null))
            throw new ArgumentException("App audio needs Windows 11 or later. Choose system audio or no computer audio.");
        bool atLogin = message.GetProperty("login").GetBoolean();
        if (!desktop.RegisterShortcut(next.Applications is [] ? "" : next.Shortcut))
            throw new InvalidOperationException("Another app uses that shortcut. Record a different one.");
        try
        {
            if (atLogin != login) desktop.OpenAtLogin = atLogin;
            login = desktop.OpenAtLogin;
            prefs.Write(next);
        }
        catch
        {
            desktop.RegisterShortcut(shortcut && settings.Applications is not [] ? settings.Shortcut : "");
            throw;
        }

        if (!settings.SameCapture(next)) Stop();
        else if (settings.Applications != null && next.Applications != null
            && !settings.Applications.SequenceEqual(next.Applications, StringComparer.OrdinalIgnoreCase))
        {
            recording?.Cancel();
            pendingClips = null;
            capture?.Watch(next.Applications);
        }
        if (settings.Folder != next.Folder) { ResetPreviews(); index.Clear(); }
        settings = next;
        chosenFolder = null;
        shortcut = true;
        if (next.Enabled == true) Start();
        else Stop();
        Update();
        Send(new { type = "applied" });
        ListClips();
    }

    private void Send(object message)
    {
        if (visible) desktop.Send(JsonSerializer.Serialize(message, Preferences.Json));
    }

    private (CaptureSet.Source[] Sources, int Live, string State, string? Warning, bool CanSave) ReadStatus()
    {
        var sources = capture?.Status ?? [];
        int live = sources.Count(s => s.Seconds > 0);
        string state = capture == null ? (error != null ? "blocked" : "paused") : live > 0 ? "live"
            : capture.Warning != null ? "blocked" : sources.Length == 0 ? "waiting" : "starting";
        string? warning = error ?? capture?.Warning ?? voice?.Error ?? (capture != null && !shortcut ? "The save shortcut is in use. Choose another in Settings." : null);
        bool canSave = state == "live" && !saving;
        return (sources, live, state, warning, canSave);
    }

    private void Update()
    {
        if (lifetime.IsCancellationRequested) return;
        if (settings.Enabled != null && settings.AutoUpdates) updates?.CheckIfDue(lifetime.Token);
        SyncVoice();
        try { capture?.Update(); }
        catch (Exception e) { Stop(e.Message); return; }
        var (sources, live, state, warning, canSave) = ReadStatus();
        string listening = voice is { Error: null, State: "listening" } ? " · Voice trigger on" : "";
        string label = state switch
        {
            "live" when saving => "Saving replay…",
            "live" when lastSave != null && (DateTime.UtcNow - lastSaveAt).TotalSeconds < 4 => lastSave,
            "live" when settings.CurrentWindow || settings.Applications != null => (live == 1 ? $"Replay on · {sources.First(s => s.Seconds > 0).Name}" : $"Replay on · {live} apps") + listening,
            "live" => $"Replay on · {settings.Seconds / 60}:{settings.Seconds % 60:00}{listening}",
            "waiting" when settings.CurrentWindow => "Waiting for a window…",
            "waiting" when settings.Applications is [] => "No apps selected",
            "waiting" => "Auto-capture on · Waiting for apps",
            "paused" when settings.PausedUntil is { } until => $"Capture paused until {until.LocalDateTime:t}",
            "paused" when settings.Applications != null => "All capture paused",
            "starting" => "Starting replay…", "blocked" => "Recording stopped", _ => "Replay paused",
        };
        desktop.Tray(warning == null ? label : "Rewind Cat needs attention", capture != null, canSave, settings.Applications != null);
        if (visible) Send(new
        {
            type = "state", settings, login, state, canSave, saving, exporting, transcribing, warning,
            updates, canInstall = CanInstall(),
            running = capture != null, canDismiss = error != null, appAudioSupported = desktop.AppAudioSupported,
            appStates = settings.Applications?.Select(name => capture?.AppState(name) ?? state),
            sources = sources.Select(s => new { name = s.Name, seconds = s.Seconds }), waitingAudio = capture?.WaitingAudio,
            voice = voice is { Error: null } ? voice.State : null,
            seconds = sources.Length == 0 ? 0 : sources.Max(s => s.Seconds), bytes = sources.Sum(s => s.Bytes),
            defaultFolder = prefs.DefaultFolder, mac = OperatingSystem.IsMacOS(),
        });
    }

    public void Hidden()
    {
        visible = false;
        pendingClips = null;
        CloseEditor();
        ResetPreviews();
    }

    private void CloseEditor()
    {
        editor?.Dispose();
        editor = null;
    }

    public void Drop(string[] paths, double x, double y)
    {
        if (editor == null) return;
        try { Send(new { type = "editDrop", ids = editor.Grant(paths), x, y }); }
        catch (Exception e) { Send(new { type = "notice", message = e.Message }); }
    }

    private async Task Edit(JsonElement message)
    {
        string request = message.GetProperty("request").GetString()!;
        try
        {
            string method = message.GetProperty("method").GetString()!;
            if (method == "open" && visible && settings.Enabled != null)
            {
                CloseEditor();
                editor = new(desktop, media, data, settings.Folder, settings.CensorSwearing, Send, cuts);
            }
            object? result = null;
            if (method == "close") CloseEditor();
            else if (editor != null) result = await editor.Command(message, method);
            else throw new InvalidOperationException("Open the editor first.");
            Send(new { type = "editReply", request, result });
        }
        catch (Exception e) { Send(new { type = "editReply", request, error = e.Message }); }
    }

    private void ResetPreviews()
    {
        previews.Cancel();
        previews.Dispose();
        previews = new();
    }

    private object LibraryEntry(Clip clip, long bytes, bool hasText, Cue[]? cues = null) =>
        new { clip.Id, bytes, hasText, cues, trigger = triggers.GetValueOrDefault(clip.TriggerKey) };

    private void ListClips()
    {
        if (!visible || settings.Enabled == null) return;
        var clips = Clip.List(settings.Folder).Select(item => LibraryEntry(new(settings.Folder, item.Id), item.Bytes, item.HasText));
        Send(new { type = "library", clips });
    }

    private async Task Search(JsonElement message)
    {
        if (!visible || settings.Enabled == null) return;
        string? query = message.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString() : null;
        string? app = message.TryGetProperty("app", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
        int seq = message.TryGetProperty("request", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt32(out int n) ? n : 0;
        if (query?.Length > ControlRequest.MaxQueryLength) query = query[..ControlRequest.MaxQueryLength];
        string folder = settings.Folder;
        var matches = await Task.Run(() => index.Search(folder, query, app), lifetime.Token);
        if (!visible || settings.Folder != folder || lifetime.IsCancellationRequested) return;
        Send(new
        {
            type = "search", request = seq,
            clips = matches.Select(item => LibraryEntry(item.Clip, item.Bytes, item.HasText, item.Cues))
        });
    }

    public async Task Command(string json)
    {
        if (lifetime.IsCancellationRequested) return;
        string action = "";
        try
        {
            using var request = JsonDocument.Parse(json);
            var m = request.RootElement;
            action = m.GetProperty("type").GetString()!;
            switch (action)
            {
                case "ready": pendingClips = null; visible = true; Update(); ListClips(); return;
                case "check-update" or "download-update" or "install-update":
                    if (!visible || updates == null) return;
                    var task = action switch
                    {
                        "check-update" => updates.Check(lifetime.Token),
                        "download-update" => updates.Download(lifetime.Token),
                        _ => updates.Install(desktop, CanInstall, lifetime.Token),
                    };
                    Update();
                    await task;
                    Update();
                    return;
                case "editor": await Edit(m); return;
                case "refresh": ListClips(); return;
                case "search": await Search(m); return;
                case "applications":
                    Send(new { type = "applications", names = desktop.Applications().Select(a => a.Name)
                        .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase) });
                    return;
                case "toggle": Toggle(); return;
                case "pause":
                    int minutes = m.GetProperty("minutes").GetInt32();
                    if (settings.Applications != null && capture != null && minutes is 0 or 15 or 60) SetReplay(false, minutes);
                    return;
                case "open-saver":
                    if (settings.Applications == null || !visible || capture == null || saving || pendingClips != null) return;
                    // Hold the moment, not the live window list. Capture continues while the user chooses.
                    saverOpened = DateTime.Now;
                    var snapshots = capture.Snapshot();
                    if (snapshots.Length == 0) throw new IOException(capture.Warning ?? "No replay frames available yet.");
                    pendingClips = snapshots;
                    Send(new { type = "clip-saver", sources = snapshots.Select(s => new { s.Name, s.Replay.Seconds }) });
                    return;
                case "cancel-saver": pendingClips = null; return;
                case "save-selected":
                case "save-shortcut":
                case "save":
                    var result = action == "save-selected"
                        ? await Save("manual", selected: m.GetProperty("selected").Deserialize<int[]>() ?? [])
                        : await Save(action == "save-shortcut" ? "shortcut" : "manual");
                    if (result.Error != null) throw new IOException(result.Error);
                    return;
                case "apply": Apply(m); return;
                case "choose":
                    var folder = desktop.ChooseFolder(chosenFolder ?? settings.Folder);
                    if (folder != null) { chosenFolder = folder; Send(new { type = "folder", folder }); }
                    return;
                case "folder":
                    Directory.CreateDirectory(settings.Folder);
                    desktop.Reveal(settings.Folder);
                    return;
                case "dismiss": error = null; Update(); return;
            }
            var clip = Clip.Find(settings.Folder, m.GetProperty("id").GetString()!);
            switch (action)
            {
                case "select":
                    if (editor == null) desktop.ClearVideoUrls();
                    SendTranscript(clip, desktop.VideoUrl(clip.Video));
                    break;
                case "edit-cue" when !transcribing.Contains(clip.Id):
                    try { clip.Edit(m.GetProperty("cue").Deserialize<Cue>(Preferences.Json)!, m.GetProperty("text").GetString()); }
                    finally { SendTranscript(clip); } // Show the current file even if the edit failed.
                    break;
                case "poster": await Poster(clip, previews.Token); break;
                case "reveal": desktop.Reveal(clip.Video); break;
                case "copy": desktop.Copy(clip.Video, true); Notice("Video copied"); break;
                case "copy-text" when clip.HasText: desktop.Copy(clip.Transcript(), false); Notice("Transcript copied"); break;
                case "transcribe" when !clip.HasText: await Caption(clip, false, Skipped(m)); break;
                case "time-words" when clip.HasText: await Caption(clip, false, [], timingOnly: true); break;
                case "censor": case "export":
                    if (exporting || transcribing.Contains(clip.Id)) return;
                    exporting = true;
                    Update();
                    try
                    {
                        if (action == "censor") await CensoredCopy(clip, m);
                        else await Export(clip, m.GetProperty("format").GetString()!, m.GetProperty("burn").GetBoolean(), Skipped(m));
                    }
                    finally { exporting = false; Update(); }
                    break;
            }
        }
        catch (OperationCanceledException) when (action == "poster" || lifetime.IsCancellationRequested) { }
        catch (Exception e)
        {
            if (action == "apply") Send(new { type = "invalid", message = e.Message });
            else if (!lifetime.IsCancellationRequested)
            {
                error = e.Message;
                Update();
            }
        }
    }

    private static string[] Skipped(JsonElement message) => message.GetProperty("skip").Deserialize<string[]>()!;

    private void SendTranscript(Clip clip, string? url = null, bool censor = false)
    {
        string text = clip.Transcript();
        Send(new
        {
            type = url == null ? "transcript" : "clip", clip.Id, url, text, revision = clip.Revision(text), censor,
            cues = (clip.Cues(data, text) ?? []).Select(c => new
            {
                c.Start, c.End, c.Text, c.Speaker, needsTiming = c.Timing == null,
                words = Censor.Words(c).Where(w => w.End > w.Start).Select(w => new
                    { w.Offset, w.Length, w.Start, w.End, w.Estimated, swear = Censor.Swear(c.Text, w) }),
            }),
        });
    }

    private void Notice(string message)
    {
        lastSave = message;
        lastSaveAt = DateTime.UtcNow;
        Send(new { type = "notice", message });
    }

    // Both native actions use the file we actually published, even after the
    // library closes, its folder changes or a later save fails.
    public void OpenLastClip()
    {
        if (lastClip == null || suspended || lifetime.IsCancellationRequested) return;
        try { desktop.OpenVideo(Clip.Find(lastClip.Folder, lastClip.Id).Video); }
        catch (Exception e)
        {
            error = e.Message;
            desktop.Show();
            Update();
        }
    }

    private async Task Poster(Clip clip, CancellationToken token)
    {
        await posters.WaitAsync(token);
        try
        {
            var result = await Task.Run(() => media.Poster(clip.Video, token), token);
            if (!token.IsCancellationRequested) Send(new { type = "poster", clip.Id, result.Image, result.Seconds, result.Audio, result.Burned, result.Tracks });
        }
        catch (IOException) { Send(new { type = "poster", clip.Id, unavailable = true }); }
        finally { posters.Release(); }
    }

    // Skip is null when every isolated track is left out of the transcript.
    private sealed record SavedClip(Clip Clip, string? Source, double Seconds, string[]? Skip);
    private sealed record SaveResult(List<SavedClip> Clips, string? Error);

    private async Task<SaveResult> Save(string trigger, int? seconds = null, long? since = null, string? phrase = null, int[]? selected = null)
    {
        if (saving)
        {
            if (selected != null) pendingClips = null;
            return new([], "Another replay is saving.");
        }
        if (capture == null) throw new InvalidOperationException("Resume replay before saving a clip.");
        (string? Name, Replay Replay)[] snapshots;
        var time = DateTime.Now;
        if (selected != null)
        {
            if (pendingClips == null) return new([], "Open the clip saver again to choose windows.");
            time = saverOpened;
            snapshots = pendingClips.Where((_, i) => selected.Contains(i)).ToArray();
            pendingClips = null;
            if (snapshots.Length == 0) return new([], "Choose at least one window to save.");
        }
        else snapshots = capture.Snapshot(seconds, since);
        var atPress = settings;
        if (snapshots.Length == 0) return new([], capture.Warning ?? "No replay frames available yet.");
        var saved = new List<SavedClip>();
        string? failure = null;
        saving = true;
        Update();
        try
        {
            // Mux the frozen sources one at a time so conversion can't extend later clips.
            for (int i = 0; i < snapshots.Length; i++)
            {
                try
                {
                    using var job = media.Begin();
                    var clip = Clip.New(atPress.Folder, time, snapshots[i].Name);
                    string video = await Task.Run(() => media.Mux(job, snapshots[i].Replay, atPress.SeparateTracks, lifetime.Token));
                    var tracks = snapshots[i].Replay.Tracks;
                    string[]? skip = [.. tracks.Where(atPress.Skips).Select(t => t.Name)];
                    if (atPress.SeparateTracks && tracks.Length > 1 && tracks.All(atPress.Skips)) skip = null;
                    Cue[]? captions = null;
                    if (atPress.CensorSwearing && tracks.Length > 0)
                    {
                        // Only the filtered movie may leave the private job directory.
                        // Check all audio even when the user doesn't save a TXT.
                        var clean = await FilterSwearing(job, video, null);
                        video = clean.File;
                        if (atPress.Transcribe && skip != null)
                        {
                            captions = [.. clean.Cues.Where(c => !skip.Contains(c.Speaker, StringComparer.OrdinalIgnoreCase))];
                            if (atPress.Burn && captions.Length > 0)
                                video = await Task.Run(() => media.Encode(job, video, "mp4", captions, lifetime.Token));
                        }
                    }
                    File.Move(video, clip.Video);
                    triggers[clip.TriggerKey] = trigger;
                    saved.Add(new(clip, snapshots[i].Name, snapshots[i].Replay.Seconds, skip));
                    if (captions != null) clip.WriteTranscript(data, captions);
                }
                catch (Exception e) when (!lifetime.IsCancellationRequested) { failure ??= e.Message; }
                finally { snapshots[i] = default; }
            }
            if (saved.Count > 0 && !lifetime.IsCancellationRequested)
            {
                // Keep just the trigger on this device, never the phrase or shortcut in the movie.
                try
                {
                    File.WriteAllText(triggerFile + ".tmp", JsonSerializer.Serialize(triggers));
                    File.Move(triggerFile + ".tmp", triggerFile, true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // The MP4 is already saved.
                lastClip = saved[0].Clip;
                if (!suspended) desktop.ClipSaved(saved.Count);
                if (phrase != null) Notice($"Heard “{phrase}”.");
            }
        }
        finally { saving = false; Update(); }

        var spoken = saved.Where(item => item.Skip != null).ToArray();
        if (!atPress.CensorSwearing && spoken.Length > 0 && atPress.Transcribe && (atPress.SystemAudio || atPress.MatchAudio || atPress.AudioApps != null || atPress.Mic))
        {
            try { await Task.WhenAll(spoken.Select(item => Caption(item.Clip, atPress.Burn, item.Skip!))); }
            catch (IOException e) { failure ??= e.Message; }
        }
        else ListClips();
        return new(saved, failure);
    }

    private async Task Caption(Clip clip, bool burn, string[] skip, bool timingOnly = false)
    {
        if (!transcribing.Add(clip.Id)) return;
        try
        {
            Update();
            ListClips();
            await processing.WaitAsync(lifetime.Token);
            try
            {
                var original = new FileInfo(clip.Video);
                var modified = original.LastWriteTimeUtc;
                var cues = await Task.Run(() => media.Transcribe(clip.Video, skip, lifetime.Token));
                if (timingOnly)
                {
                    clip.CacheTiming(data, Censor.Align(clip.Cues(data) ?? [], cues));
                    return;
                }
                clip.WriteTranscript(data, cues);
                if (burn && cues.Count != 0)
                {
                    using var job = media.Begin();
                    string movie = await Task.Run(() => media.Encode(job, clip.Video, "mp4", [.. cues], lifetime.Token));
                    if (modified != File.GetLastWriteTimeUtc(clip.Video)) throw new IOException("The video changed during transcription.");
                    File.Move(movie, clip.Video, true);
                }
            }
            finally { processing.Release(); }
        }
        catch (Exception e) when (!lifetime.IsCancellationRequested)
        {
            if (timingOnly) throw new IOException("Could not time the words. Using estimates: " + e.Message, e);
            throw new IOException("The MP4 is saved. Could not finish captions: " + e.Message, e);
        }
        finally
        {
            transcribing.Remove(clip.Id);
            Update();
            ListClips();
            if (timingOnly) SendTranscript(clip, censor: true);
            else Send(new { type = "updated", clip.Id });
        }
    }

    private async Task<(string File, Cue[] Cues)> FilterSwearing(Media.Job job, string video, Cue[]? saved)
    {
        var token = lifetime.Token;
        await processing.WaitAsync(token);
        try { return await Task.Run(() => media.CensorClip(job, video, saved, token), token); }
        finally { processing.Release(); }
    }

    private async Task CensoredCopy(Clip clip, JsonElement message)
    {
        string text = clip.Transcript();
        if (message.GetProperty("revision").GetString() != clip.Revision(text))
            throw new IOException("This clip changed. Refresh Clips and select the words again.");
        // Never take a mute interval or replacement text from the web view.
        var picks = message.GetProperty("words").EnumerateArray()
            .Select(w => (w.GetProperty("line").GetInt32(), w.GetProperty("offset").GetInt32())).ToHashSet();
        var (cues, muted) = Censor.Apply(clip.Cues(data, text) ?? [], picks);
        using var job = media.Begin();
        string video = await Task.Run(() => media.Mute(job, clip.Video, muted, lifetime.Token));
        var copy = Clip.New(clip.Folder, DateTime.Now, clip.Source == null ? "Censored" : "Censored - " + clip.Source);
        File.Move(video, copy.Video);
        copy.WriteTranscript(data, cues);
        ListClips();
        Send(new { type = "censored", clip.Id, copy = copy.Id });
        Notice("Censored copy saved");
    }

    private async Task Export(Clip clip, string format, bool burn, string[] skip)
    {
        using var job = media.Begin();
        string video = clip.Video;
        bool captions = burn && format != "m4a";
        Cue[]? cues = settings.CensorSwearing || captions ? clip.Cues(data) : null;
        if (settings.CensorSwearing) (video, cues) = await FilterSwearing(job, video, cues);
        cues = captions ? [.. (cues ?? []).Where(c => !skip.Contains(c.Speaker, StringComparer.OrdinalIgnoreCase))] : null;
        string file = await Task.Run(() => media.Encode(job, video, format, cues, lifetime.Token));
        string name = MoveToExports(clip, format, file);
        Notice("Export saved");
        desktop.Reveal(name);
    }

    private static string MoveToExports(Clip clip, string format, string file)
    {
        var exports = Directory.CreateDirectory(Path.Combine(clip.Folder, "Exports"));
        string stem = $"{clip.Id} - {(format == "discord" ? "Discord" : format.ToUpperInvariant())}";
        string name = Path.Combine(exports.FullName, stem + Path.GetExtension(file));
        for (int n = 2; File.Exists(name); n++) name = Path.Combine(exports.FullName, $"{stem} ({n}){Path.GetExtension(file)}");
        File.Move(file, name);
        return name;
    }

    public void Dispose()
    {
        heartbeat.Dispose();
        lifetime.Cancel();
        previews.Cancel();
        CloseEditor();
        Stop();
    }
}
