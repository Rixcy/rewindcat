namespace Reelback;

// The controller polls on its UI heartbeat. A window appearing or going away
// must not restart an unrelated encoder or give it another app's sound.
internal sealed class CaptureSet(IDesktop desktop, Settings settings, TimeProvider clock) : IDisposable
{
    private readonly List<Picture> pictures = [];
    private readonly Dictionary<int, Sound> sounds = [];
    private ReplayBuffer? timeline;
    private DateTimeOffset nextScan;
    public string[] WaitingAudio { get; private set; } = [];
    public string? Warning { get; private set; }
    private VoiceTrigger? voice;

    // Phrases can change without restarting the devices or losing the replay.
    public VoiceTrigger? Voice
    {
        set
        {
            if (voice == value) return;
            voice = value;
            foreach (var sound in sounds.Values) sound.Voice = null;
            nextScan = default;
        }
    }

    private class Feed : IDisposable
    {
        public IDisposable? Device;
        public volatile string? Error;
        private DateTimeOffset? retry;

        public void Start(Func<Action<string>, IDisposable> open)
        {
            try { Device = open(message => Error = message); }
            catch (Exception e) { Error = e.Message; }
        }

        public bool Retry(DateTimeOffset now)
        {
            if (Error == null) return false;
            if (retry == null)
            {
                Dispose();
                retry = now.AddSeconds(15);
            }
            return now >= retry;
        }

        public virtual void Dispose()
        {
            Device?.Dispose();
            Device = null;
        }
    }

    private sealed class Picture(RunningApp? app, ReplayBuffer buffer, bool following) : Feed
    {
        public RunningApp? App => app;
        public ReplayBuffer Buffer => buffer;
        public override void Dispose()
        {
            if (following) buffer.EndWindow();
            else buffer.Dispose();
            base.Dispose();
        }
    }

    // Share the native device and immutable PCM bytes. Each replay still uses
    // its own clock and retains just its own rolling window of packet references.
    private sealed class Sound : Feed
    {
        public volatile (ReplayBuffer Buffer, int Track)[] Outputs = [];
        public volatile VoiceFeed? Voice;
        public void Write(byte[] pcm)
        {
            Voice?.Write(pcm);
            foreach (var (buffer, track) in Outputs) buffer.AddAudio(pcm, track);
        }
        public override void Dispose() { Outputs = []; Voice = null; base.Dispose(); }
    }

    // Treat a list edit like windows opening or closing, preserving the other buffers.
    public void Watch(string[] names)
    {
        settings = settings with { Applications = names };
        nextScan = default;
    }

    public void Update()
    {
        var now = clock.GetUtcNow();
        if (!settings.CurrentWindow && now < nextScan) return;
        nextScan = now.AddSeconds(2);
        var apps = settings.Applications is not [] && (settings.Applications != null || settings.AudioApps != null)
            ? desktop.Applications(settings.AudioApps ?? []) : [];
        RunningApp?[] wanted = [null];
        if (settings.CurrentWindow)
        {
            // A null capture target means the entire display, never a missing window.
            var window = desktop.CurrentWindow(pictures.FirstOrDefault()?.App);
            wanted = window is { Window: > 0 } ? [window] : [];
            if (wanted.Length == 0) _ = timeline?.Status; // Age out history even while waiting.
        }
        else if (settings.Applications is { } names)
        {
            var matches = names.SelectMany(name => apps.Where(a => a.Window != 0 && a.Matches(name)).OrderBy(a => a.Pid))
                .DistinctBy(a => a.Pid).ToArray();
            wanted = matches.DistinctBy(a => a.Name, StringComparer.OrdinalIgnoreCase).Union(matches).Take(Settings.MaxApps).ToArray();
        }

        foreach (var picture in pictures.ToArray())
        {
            var status = picture.Buffer.Status;
            if (status.Idle > (status.Starting ? 45 : 8))
                picture.Error ??= "No video frames received. Check screen recording access.";
            if (wanted.Contains(picture.App) && !picture.Retry(now)) continue;
            picture.Dispose();
            pictures.Remove(picture);
        }
        foreach (var app in wanted)
        {
            if (pictures.Any(p => p.App == app)) continue;
            var tracks = new List<AudioTrack>();
            if (settings.SystemAudio) tracks.Add(new("System audio"));
            if (settings.MatchAudio) tracks.Add(new(app!.Name, Executable: app.Executable));
            if (settings.AudioApps != null) tracks.AddRange(settings.AudioApps.Select(name => new AudioTrack(name)));
            if (settings.Mic) tracks.Add(new("Microphone", true));
            var buffer = timeline ?? new ReplayBuffer(settings.Seconds, clock, [.. tracks]);
            if (settings.CurrentWindow) timeline = buffer;
            var picture = new Picture(app, buffer, settings.CurrentWindow);
            pictures.Add(picture);
            Action<byte[], bool> write = settings.CurrentWindow ? buffer.BeginWindow(app!.Name) : buffer.AddVideo;
            picture.Start(failed => desktop.CaptureVideo(app, write, failed));
        }
        RouteAudio(apps, now);
        Warning = pictures.Cast<Feed>().Concat(sounds.Values).FirstOrDefault(f => f.Error != null)?.Error;
    }

    private void RouteAudio(RunningApp[] apps, DateTimeOffset now)
    {
        // 0 is the system mix, -1 the microphone. A missing named input is
        // silence, never permission to substitute either of those devices.
        var routes = new Dictionary<int, List<(ReplayBuffer, int)>>();
        var waiting = new HashSet<string>();
        foreach (var picture in pictures.Where(p => p.Error == null))
        {
            var buffer = picture.Buffer;
            for (int i = 0; i < buffer.Tracks.Length; i++)
            {
                var track = buffer.Tracks[i];
                int id;
                if (track.Mic) id = -1;
                else if (settings.SystemAudio) id = 0;
                else
                {
                    var source = settings.MatchAudio ? picture.App : apps.Where(a => a.Matches(track.Name))
                        .OrderByDescending(a => a.Window != 0).ThenBy(a => a.Pid).FirstOrDefault();
                    if (source == null) { waiting.Add(track.Name); continue; }
                    id = source.Pid;
                }
                if (!routes.TryGetValue(id, out var outputs)) routes[id] = outputs = [];
                if (!outputs.Any(o => o.Item1 == buffer)) outputs.Add((buffer, i));
            }
        }
        WaitingAudio = [.. waiting];
        foreach (var (id, sound) in sounds.ToArray())
        {
            if (routes.ContainsKey(id) && !sound.Retry(now)) continue;
            sound.Dispose();
            sounds.Remove(id);
        }
        foreach (var (id, outputs) in routes)
        {
            if (sounds.TryGetValue(id, out var current))
            {
                if (current.Error == null) current.Outputs = [.. outputs];
                continue;
            }
            var app = id > 0 ? apps.First(a => a.Pid == id) : null;
            var sound = new Sound { Outputs = [.. outputs] };
            sounds.Add(id, sound);
            sound.Start(failed => desktop.CaptureAudio(app, id == -1, sound.Write, failed));
        }
        RouteVoice(apps);
    }

    private void RouteVoice(RunningApp[] apps)
    {
        if (voice == null) return;
        foreach (var (id, sound) in sounds)
        {
            bool chosen = id == -1 ? voice.Settings.VoiceMic
                : voice.Settings.VoiceApps?.Any(name => apps.Any(a => a.Pid == id && a.Matches(name))) == true;
            sound.Voice = chosen && sound.Error == null ? sound.Voice ?? new VoiceFeed(id == -1 ? 1 : 2) : null;
        }
        voice.Feeds = [.. sounds.Values.Select(s => s.Voice).OfType<VoiceFeed>()];
    }

    public readonly record struct Source(string? Name, double Seconds, int Bytes);

    public string AppState(string name)
    {
        var matches = pictures.Where(p => p.App?.Matches(name) == true);
        if (matches.Any(p => p.Error == null && p.Buffer.Status.Seconds > 0)) return "live";
        if (matches.Any(p => p.Error == null)) return "starting";
        return matches.Any() ? "blocked" : "waiting";
    }

    public Source[] Status => pictures.Select(p =>
    {
        var status = p.Buffer.Status;
        return new Source(p.App?.Name, status.Seconds, status.Bytes);
    }).ToArray();

    public (string? Name, Replay Replay)[] Snapshot(int? seconds = null, long? since = null)
    {
        // The new encoder may still be starting. Label what was actually
        // captured, not the window that happens to have focus at save time.
        if (settings.CurrentWindow) Update();
        var snapshots = new List<(string?, Replay)>();
        foreach (var picture in pictures)
        {
            if (picture.Buffer.Snapshot(seconds, since) is not { } replay) continue;
            string? name = settings.CurrentWindow ? replay.Video[0].Name : picture.App?.Name;
            if (settings.CurrentWindow && replay.Video.Any(f => f.Name != name)) name = "Multiple apps";
            snapshots.Add((name, replay));
        }
        return snapshots.ToArray();
    }

    public void Dispose()
    {
        foreach (var sound in sounds.Values) sound.Dispose();
        foreach (var picture in pictures) picture.Dispose();
        timeline?.Dispose();
        sounds.Clear();
        pictures.Clear();
    }
}
