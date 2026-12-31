using System.Diagnostics;
using System.Text.Json;
using Reelback;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static void Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}

if (args is ["--cli", var tools, var cli])
{
    CliTests.Run(Path.GetFullPath(tools), Path.GetFullPath(cli));
    return;
}

if (args is ["--voice", var ffmpeg])
{
    VoiceTests.Save(Path.GetFullPath(ffmpeg));
    return;
}

var clock = new Clock();
using (var ring = new ReplayBuffer(120, clock))
{
    ring.AddVideo([1], false);
    Check(ring.Snapshot() == null, "cannot save until the first keyframe");
    for (int i = 0; i < 30 * 600; i++)
    {
        clock.Sample += 1600;
        ring.AddVideo(BitConverter.GetBytes(i), i % 30 == 0);
    }
    var saved = ring.Snapshot()!;
    Check(saved.Seconds == 120 && BitConverter.ToInt32(saved.Video[0].Frame) == 14400, "wrong two-minute window");
    clock.Sample += 1600;
    ring.AddVideo([1], true);
    Check(ring.Snapshot()!.Video[0].Keyframe && ring.Status.Seconds < 120, "lost keyframe boundary");
    clock.Sample += 121 * 48000;
    Check(ring.Status.Bytes == 0 && saved.Video.Length == 3600, "stale data or mutable snapshot");
}
using (var ring = new ReplayBuffer(30, clock, new AudioTrack("Discord")))
{
    var frame = new byte[1024 * 1024];
    for (int i = 0; i < 101; i++) ring.AddVideo(frame, i % 10 == 0);
    Check(ring.Status.Bytes == 21 * frame.Length && ring.Snapshot()!.Video[0].Keyframe, "byte cap must evict whole GOPs");
    ring.AddAudio(new byte[48000 * 4], 0);
    Check(ring.Snapshot()!.Audio.Length == 0, "a silent application retained PCM");
    ring.Dispose();
    ring.AddVideo([1], true);
    ring.AddAudio([1, 0, 1, 0], 0);
    Check(ring.Status.Bytes == 0, "late callback refilled a closed buffer");
}
var mix = new Replay([new(1600, [], true)], [
    new(-1, 1, [0, 0, 0, 0, 1, 0, 253, 255], 0), new(0, 1, [5, 0], 1),
    new(1599, 1600, [255, 127, 1, 0], 0), new(1599, 1601, [2, 0, 3, 0], 1),
], [new("Discord"), new("Microphone", true)]);
var samples = new short[mix.StereoSamples];
mix.Mix(samples);
Check(samples.Length == 3200 && samples[0] == 6 && samples[1] == 2 && samples[^2] == 32767 && samples[^1] == 3,
    "stereo / mono alignment, trim or saturation");
Check(!samples.AsSpan()[2..^2].ContainsAnyExcept((short)0), "missing audio must stay silent");
mix.Mix(samples, 0);
Check(samples[0] == 1 && samples[1] == -3 && samples[^1] == 1, "microphone leaked into app track");
CaptionTests.Run();

var root = Path.Combine(AppContext.BaseDirectory, "test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var data = Path.Combine(root, "data");
    var work = Path.Combine(data, "Work");
    var prefs = new Preferences(data, root);
    var current = prefs.Read();
    Check(current is { Enabled: null, CurrentWindow: true, Applications: null, Mic: false, SystemAudio: true, Seconds: 120 }, "unsafe first run");
    Throws<ArgumentException>(() => (current with { Applications = ["Game"] }).Validate());
    var defaults = current with { CurrentWindow = false };
    Check(!defaults.SameCapture(current), "switching from main screen retained display footage");
    Throws<ArgumentException>(() => (defaults with { Shortcut = "A" }).Validate());
    Throws<ArgumentException>(() => (defaults with { Folder = "../downloads" }).Validate());
    Throws<ArgumentException>(() => (defaults with { AudioApps = [], SystemAudio = false }).Validate());
    Throws<ArgumentException>(() => (defaults with { Applications = ["Discord", "discord"] }).Validate());
    Throws<ArgumentException>(() => (defaults with { AudioApps = ["Discord"] }).Validate());
    Throws<ArgumentException>(() => (defaults with { ExportFormat = "exe" }).Validate());
    Throws<ArgumentException>(() => (defaults with { SkipTracks = [""] }).Validate());
    prefs.Write(defaults with { SkipTracks = ["System audio"] });
    Check(prefs.Read().SkipTracks is ["System audio"] && defaults.SameCapture(prefs.Read()), "track choice was lost or clears the buffer");
    File.WriteAllText(Path.Combine(data, "settings.json"), JsonSerializer.Serialize(new { defaults.Folder, defaults.Shortcut, Seconds = 60 }, Preferences.Json));
    Check(prefs.Read() is { CurrentWindow: false, Seconds: 60, SkipTracks: null } && !prefs.Read().Skips(new("System audio")), "legacy screen settings changed");
    File.Delete(Path.Combine(data, "settings.json"));
    Throws<IOException>(() => Clip.Find(root, "../video"));
    Throws<IOException>(() => Clip.Find(root, "Reelback 2026-12-23 12.00.00.000 - ../video"));
    var mixed = Path.Combine(root, "mixed");
    var fresh = Clip.New(mixed, new DateTime(2026, 12, 22, 10, 15, 0), "Game");
    const string legacy = "Reelback 2026-12-23 12.00.00.000 - Older app";
    File.WriteAllBytes(fresh.Video, []);
    File.WriteAllBytes(Path.Combine(mixed, legacy + ".mp4"), []);
    Check(fresh.Id == "Rewind Cat 2026-12-22 10.15.00.000 - Game" && Clip.Find(mixed, fresh.Id).Source == "Game", "new clip name");
    Check(Clip.Find(mixed, legacy).Source == "Older app" && Clip.List(mixed).Select(c => c.Id).SequenceEqual([legacy, fresh.Id]), "mixed library order");
    var game = new RunningApp("Game", 11, 51) { Executable = "rs2client" };
    var chat = new RunningApp("Discord", 12, 52);
    var music = new RunningApp("DiscordMusic", 13, 53);
    var watch = defaults with { Applications = ["RS2client", "discord"], SystemAudio = false, MatchAudio = true, Mic = true };
    var device = new Desktop(root) { Apps = [music] };
    using (var capture = new CaptureSet(device, current, clock))
    {
        capture.Update();
        Check(device.Videos.Count == 0 && device.Audio.Count == 0, "no window fell back to desktop capture");
        device.Foreground = game;
        capture.Update();
        var firstWindow = device.Videos[game.Pid];
        firstWindow([1], true);
        device.InLibrary = true;
        Check(capture.Snapshot().Single().Name == game.Name, "opening the library lost the previous window");
        device.InLibrary = false;
        device.Foreground = game with { Window = 81 };
        Check(capture.Snapshot().Single().Name == game.Name, "lost replay during handoff");
        firstWindow([2], true);
        device.Videos[game.Pid]([2], false);
        clock.Sample += 1600;
        device.Videos[game.Pid]([3], true);
        device.Audio[0]([7, 0, 7, 0]);
        device.Foreground = chat;
        Check(capture.Snapshot().Single().Name == game.Name, "named old footage after the new window");
        clock.Sample += 48000;
        device.Videos[chat.Pid]([4], true);
        device.Foreground = game;
        capture.Update();
        clock.Sample += 1600;
        firstWindow([2], true);
        device.Videos[game.Pid]([5], true);
        var joined = capture.Snapshot().Single();
        Check(joined.Name == "Multiple apps" && joined.Replay.Video.Select(v => v.Frame[0]).SequenceEqual(new byte[] { 1, 3, 4, 5 }),
            "lost a window or accepted stale or undecodable frames");
        var sound = new short[joined.Replay.StereoSamples];
        joined.Replay.Mix(sound);
        Check(joined.Replay.Seconds == 33 / 30d && sound[6399] == 7 && capture.Status.Single().Seconds == joined.Replay.Seconds,
            "encoder startup shifted the audio or replay length");
        Check(capture.Snapshot(1).Single().Replay.Video.Length == 2, "short save ignored switch time");
        device.Foreground = null;
        Check(capture.Snapshot().Length == 0 && device.Videos.Count == 0 && device.Audio.Count == 0, "recorded an unavailable window");
        device.Foreground = game;
        Check(capture.Snapshot().Single().Replay.Video.Length == 4, "a transient focus gap cleared replay");
        clock.Sample += 121 * 48000;
        Check(capture.Snapshot().Length == 0, "expired footage survived the rolling limit");
    }
    using (var capture = new CaptureSet(device, watch, clock))
    {
        void Scan(params RunningApp[] apps)
        {
            clock.Sample += 2 * 48000;
            device.Apps = apps;
            capture.Update();
        }
        capture.Update();
        Check(device.Videos.Count == 0 && device.Audio.Count == 0, "idle app watch opened a device");
        Scan(music, chat, game);
        Check(device.Videos.Keys.Order().SequenceEqual([11, 12]) && device.Audio.Keys.Order().SequenceEqual([-1, 11, 12]), "app match or shared mic");
        device.Videos[11]([1], true);
        device.Videos[12]([2], true);
        device.Audio[11]([3, 0, 3, 0]);
        device.Audio[12]([4, 0, 4, 0]);
        device.Audio[-1]([5, 0]);
        var snapshots = capture.Snapshot();
        Check(snapshots.Length == 2 && snapshots[0].Replay.Audio.Select(a => a.Pcm[0]).SequenceEqual(new byte[] { 3, 5 })
            && snapshots[1].Replay.Audio.Select(a => a.Pcm[0]).SequenceEqual(new byte[] { 4, 5 }), "cross-app audio leak");
        var leave = watch with { SkipTracks = ["RS2CLIENT"] };
        Check(snapshots[0].Replay.Tracks.Select(leave.Skips).SequenceEqual([true, false])
            && !snapshots[1].Replay.Tracks.Any(leave.Skips), "an app chosen by its executable stayed in captions");
        var old = device.Videos[11];
        Scan(music, chat);
        old([9], true);
        Check(capture.Snapshot().Single().Name == "Discord" && !device.Audio.ContainsKey(11), "closed app kept recording or reset a sibling");
        Scan(game with { Pid = 22, Window = 72 }, chat, game, game with { Pid = 23, Window = 73 });
        Check(device.Videos.Count == 3 && device.Videos.ContainsKey(12) && capture.Snapshot().Length == 1, "instance limit or stale replay");
        Scan();
        Check(device.Audio.Count == 0 && device.Videos.Count == 0, "no active app should hold a device");
    }
    var chosen = watch with { MatchAudio = false, AudioApps = ["Discord", "Voice"], Mic = false, ExportFormat = "mov" };
    device.Apps = [game, music];
    using (var capture = new CaptureSet(device, chosen, clock))
    {
        capture.Update();
        Check(device.Audio.Count == 0 && capture.WaitingAudio.Length == 2, "missing app leaked system audio");
        device.Apps = [game, chat, music, new("Voice", 14, 0)];
        clock.Sample += 2 * 48000;
        capture.Update();
        Check(device.Audio.Keys.Order().SequenceEqual([12, 14]), "wrong explicit audio inputs");
        foreach (var write in device.Videos.Values) write([1], true);
        device.Audio[12]([6, 0, 6, 0]);
        var snapshots = capture.Snapshot();
        Check(snapshots[0].Replay.Audio.Single().Pcm == snapshots[1].Replay.Audio.Single().Pcm, "duplicated shared PCM");
        device.AudioFailure[12]("Lost audio");
        clock.Sample += 2 * 48000;
        capture.Update();
        Check(!device.Audio.ContainsKey(12) && capture.Warning == "Lost audio", "broken device not released");
        clock.Sample += 16 * 48000;
        foreach (var write in device.Videos.Values) write([1], true);
        capture.Update();
        Check(device.Audio.ContainsKey(12) && capture.Warning == null, "did not retry selected app audio");
    }
    Console.WriteLine("PASS: idle watch, exact matches, multiple instances, shared and isolated audio, automatic recovery");
    var media = new Media(args.Length == 3 ? Path.GetFullPath(args[0]) : "", args.Length == 3 ? Path.GetFullPath(args[1]) : "", work);
    var interrupted = Directory.CreateDirectory(Path.Combine(work, "job-" + Guid.NewGuid().ToString("N")));
    var unrelated = Directory.CreateDirectory(Path.Combine(work, "job-not-ours"));
    var desktop = new Desktop(root);
    SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
    UpdateTests.Run(Path.Combine(root, "updates-test")).GetAwaiter().GetResult();
    using var app = new Controller(desktop, data, media);
    app.Launch(false);
    app.Command("""{"type":"ready"}""").GetAwaiter().GetResult();
    Check(!Directory.Exists(interrupted.FullName) && Directory.Exists(unrelated.FullName), "startup cleanup scope");
    Check(desktop.Videos.Count == 0, "captured without consent");
    app.Command("""{"type":"toggle"}""").GetAwaiter().GetResult();
    Check(desktop.Videos.Count == 0, "bypassed first run through tray");
    void Apply(Settings settings) => app.Command(JsonSerializer.Serialize(new { type = "apply", settings, login = true }, Preferences.Json)).GetAwaiter().GetResult();
    Apply(defaults with { Burn = true, Mic = true });
    Check(prefs.Read().Enabled == true && desktop.Videos.Count == 1 && desktop.OpenAtLogin, "did not start after consent");
    var first = desktop.Videos[0];
    first([1], true);
    Apply(prefs.Read() with { ExportFormat = "mov" });
    Check(prefs.Read().ExportFormat == "mov" && desktop.Videos[0] == first, "export preference cleared the buffer");
    app.Suspend(true);
    Check(desktop.Videos.Count == 0 && desktop.Audio.Count == 0 && desktop.Shortcut == "", "locked replay was not cleared");
    app.Suspend(false);
    Check(desktop.Videos[0] != first && desktop.Shortcut == defaults.Shortcut, "did not restart on unlock");
    app.Command("""{"type":"toggle"}""").GetAwaiter().GetResult();
    app.Suspend(true);
    app.Suspend(false);
    Check(prefs.Read().Enabled == false && desktop.Shortcut == "" && !Directory.Exists(defaults.Folder), "pause was lost or files created early");
    var login = new Desktop(root) { Apps = [game, chat] };
    using (var paused = new Controller(login, data, media)) paused.Launch(true);
    Check(!login.Shown && login.Videos.Count == 0, "login ignored pause");
    prefs.Write(chosen with { Enabled = true });
    using (var startup = new Controller(login, data, media))
    {
        startup.Launch(true);
        Check(!login.Shown && login.Videos.Count == 2 && login.Audio.Keys.Single() == 12, "login did not start watch in background");
    }
    var autoData = Path.Combine(root, "auto");
    var autoPrefs = new Preferences(autoData, root);
    using (var auto = new Controller(login, autoData, media))
    {
        void Send(object message) => auto.Command(JsonSerializer.Serialize(message, Preferences.Json)).GetAwaiter().GetResult();
        auto.Launch(false);
        Send(new { type = "ready" });
        Send(new { type = "apply", settings = watch with { Applications = ["RS2client"] }, login = true });
        var gameFeed = login.Videos[game.Pid];
        gameFeed([1], true);
        Send(new { type = "apply", settings = watch with { Applications = ["discord", "RS2client", "Closed"] }, login = true });
        Check(login.Videos.Count == 2 && login.Videos[game.Pid] == gameFeed && login.State.GetProperty("appStates")
            .EnumerateArray().Select(s => s.GetString()).SequenceEqual(["starting", "live", "waiting"]), "editing apps reset capture or mislabelled a source");
        Send(new { type = "apply", settings = watch with { Applications = Array.Empty<string>() }, login = true });
        Check(autoPrefs.Read().Applications is [] && login.Videos.Count == 0 && login.Audio.Count == 0 && login.Shortcut == "",
            "removing the last app left capture active");
        Send(new { type = "apply", settings = watch, login = true });
        Check(login.Videos.Count == 2, "adding apps required a separate start");
        Send(new { type = "pause", minutes = 15 });
        Send(new { type = "apply", settings = watch, login = true });
        Check(login.Videos.Count == 0 && login.Audio.Count == 0 && autoPrefs.Read().PausedUntil > DateTimeOffset.UtcNow.AddMinutes(14),
            "saving a stale draft lifted a privacy pause");
    }
    using (var paused = new Controller(login, autoData, media))
    {
        paused.Launch(true);
        Check(login.Videos.Count == 0, "login bypassed a timed pause");
    }
    autoPrefs.Write(autoPrefs.Read() with { PausedUntil = DateTimeOffset.UtcNow.AddSeconds(-1) });
    using (var expired = new Controller(login, autoData, media))
    {
        expired.Launch(true);
        Check(login.Videos.Count == 2 && autoPrefs.Read() is { Enabled: true, PausedUntil: null }, "expired pause did not resume");
        expired.Command("""{"type":"pause","minutes":60}""").GetAwaiter().GetResult();
        expired.Command(JsonSerializer.Serialize(new { type = "apply", settings = defaults, login = true }, Preferences.Json)).GetAwaiter().GetResult();
        Check(login.Videos.Count == 0 && autoPrefs.Read() is { Enabled: false, PausedUntil: null, Applications: null },
            "app pause timer carried over to screen capture");
        expired.Command(JsonSerializer.Serialize(new { type = "apply", settings = watch, login = true, resume = true }, Preferences.Json)).GetAwaiter().GetResult();
        Check(login.Videos.Count == 2 && !login.Videos.ContainsKey(0), "save and resume captured the old source");
    }
    TranscriptTests.Run(media, Path.Combine(root, "transcripts"));
    Console.WriteLine("PASS: retention, snapshots, mixing, first run, lock, pause and cleanup");
    SearchTests.Run(root);
    VoiceTests.Run(root);
    if (args.Length == 0) return;
    if (args.Length != 3) throw new ArgumentException("Pass the FFmpeg directory, models directory and whisper.cpp samples/jfk.wav.");

    byte[] Fixture(params string[] arguments) => Fixtures.Generate(media, arguments);
    byte[] stream = Fixtures.Video(media);
    byte[] audio = Fixture("-i", Path.GetFullPath(args[2]), "-ar", "48000", "-ac", "2", "-f", "s16le");
    VoiceTests.Listen(media, audio);
    app.Command("""{"type":"toggle"}""").GetAwaiter().GetResult();
    using var live = new ReplayBuffer(120, clock, new AudioTrack("Speech"));
    var parser = new H264Reader((frame, sync) => { desktop.Videos[0](frame, sync); live.AddVideo(frame, sync); });
    for (int i = 0; i < stream.Length; i += 1031) parser.Push(stream.AsSpan(i, Math.Min(1031, stream.Length - i)));
    desktop.Audio[0](audio);
    live.AddAudio(audio, 0);
    var replay = live.Snapshot()!;
    Check(replay.Seconds == 11 && replay.Video.Count(f => f.Keyframe) == 11, "pipe framing");
    var saving = app.Command("""{"type":"save"}""");
    // The fixture has no more frames. Pausing must clear the live buffer
    // without disturbing the in-flight save, even on a slow encoder.
    app.Command("""{"type":"toggle"}""").GetAwaiter().GetResult();
    Check(desktop.Videos.Count == 0 && desktop.Audio.Count == 0, "pause retained devices while saving");
    saving.GetAwaiter().GetResult();
    Check(!desktop.Alert && !app.Busy, "save failed: " + desktop.Warning);
    string path = Directory.GetFiles(defaults.Folder, "*.mp4").Single();
    var clip = Clip.Find(defaults.Folder, Path.GetFileNameWithoutExtension(path));
    Check(clip.HasText && clip.Transcript().Contains("country", StringComparison.OrdinalIgnoreCase), "matching transcript: " + clip.Transcript());
    Check(desktop.Triggers[clip.Id] == "manual", "automatic captions lost the manual save indicator");
    var transcript = Cue.Parse(clip.Transcript()).ToArray();
    Check(transcript.Length >= 2 && transcript[^1].End <= 11000, "cue alignment");
    Check(transcript.All(c => c.Speaker == "System audio"), "the silent microphone or the mix got a line: " + clip.Transcript());
    var poster = media.Poster(path, default);
    Check(poster.Burned && poster.Audio && Math.Abs(poster.Seconds - 11) < .05 && poster.Image.Length > 100, "auto captions / media info");
    Check(poster.Tracks.SequenceEqual(["Mix", "System audio", "Microphone"]), "captions lost isolated streams: " + string.Join(", ", poster.Tracks));
    Console.WriteLine($"PASS: {poster.Seconds:F3}s MP4 + matching TXT, {transcript.Length} timed cues, automatic captions and poster");
    using (var job = media.Begin())
    {
        // Keep the same audio at the end, preceded by 11 seconds of silent video.
        var delayed = replay with { Video = [.. replay.Video, .. replay.Video] };
        string movie = media.Mux(job, delayed, true, default);
        var late = media.Transcribe(movie, [], default).GetAwaiter().GetResult();
        Check(late.Count > 0 && late[0].Start is >= 10500 and <= 12000 && late[^1].End <= 22000,
            "captions must follow the speech, even after silence: " + Cue.Transcript(late));
        Check(late.All(c => c.Speaker == null), "a single-track clip got labels");
        Console.WriteLine($"PASS: first cue at {late[0].Start} ms after 11 seconds of silence");
    }
    using (var job = media.Begin())
    {
        string movie = CaptionTests.Conversation(media, job, replay, audio);
        CaptionTests.Transcribe(media, movie);
        var talk = Clip.New(defaults.Folder, DateTime.Now, "Talk");
        File.Copy(movie, talk.Video);
        void Send(string type, params string[] skip) => app.Command(JsonSerializer.Serialize(
            new { type, id = talk.Id, skip, format = "mov", burn = true })).GetAwaiter().GetResult();
        Send("transcribe", "Game", "Discord");
        Check(Cue.Parse(talk.Transcript()).ToArray() is [{ Speaker: "Microphone" }, ..] lines && lines.All(c => c.Speaker == "Microphone"),
            "transcribed a track the user left out: " + talk.Transcript());
        string exports = Path.Combine(defaults.Folder, "Exports");
        Send("export", "Microphone");
        Check(desktop.Warning!.Contains("No speech to caption") && Directory.GetFiles(defaults.Folder, "*.mov", SearchOption.AllDirectories).Length == 0,
            "captioned a speaker the user left out");
        app.Command("""{"type":"dismiss"}""").GetAwaiter().GetResult();
        Send("export", "Discord");
        Check(media.Poster(Directory.GetFiles(exports, "*.mov").Single(), default).Burned && !desktop.Alert, "lost the chosen speaker's captions");
        Directory.Delete(exports, true);
        File.Delete(talk.Video);
        File.Delete(talk.Text);
        Console.WriteLine("PASS: transcribe and caption only the chosen tracks");
    }
    foreach (string format in new[] { "mp4", "m4a", "mkv", "mov", "discord" })
    {
        using var job = media.Begin();
        string result = media.Encode(job, path, format, null, default);
        Check(new FileInfo(result).Length > 1000, "empty " + format);
        Fixture("-xerror", "-i", result, "-f", "null");
        var probe = Path.Combine(Path.GetDirectoryName(media.FFmpeg)!, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        using var process = Process.Start(new ProcessStartInfo(probe) { RedirectStandardOutput = true,
            ArgumentList = { "-v", "error", "-select_streams", "a", "-show_entries", "stream_tags=handler_name,title", "-of", "json", result } })!;
        using var metadata = JsonDocument.Parse(process.StandardOutput.ReadToEnd());
        process.WaitForExit();
        var tracks = metadata.RootElement.GetProperty("streams");
        bool mixOnly = format is "m4a" or "discord";
        Check(tracks.GetArrayLength() == (mixOnly ? 1 : 3) && (mixOnly || tracks[2].ToString().Contains("Microphone")), "wrong tracks in " + format);
    }
    using (var job = media.Begin())
    {
        string silent = media.Mux(job, replay with { Audio = [], Tracks = [] }, false, default);
        Check(!media.Poster(silent, default).Audio, "unexpected audio");
        string result = media.Encode(job, silent, "discord", transcript, default);
        Check(new FileInfo(result).Length <= Media.DiscordLimit && media.Poster(result, default).Burned, "Discord size or captions");
        Console.WriteLine($"PASS: MP4, M4A, MKV, MOV and {new FileInfo(result).Length:N0} byte captioned Discord export");
    }
    Check(Directory.GetDirectories(work).Length == 1 && Clip.List(defaults.Folder).Length == 1, "leaked temporary media");
    desktop.Apps = [game, chat, music];
    Apply(chosen with { SkipTracks = ["discord", "Voice"] });
    app.Command("""{"type":"toggle"}""").GetAwaiter().GetResult();
    foreach (var write in desktop.Videos.Values)
        foreach (var packet in replay.Video) write(packet.Frame, packet.Keyframe);
    desktop.Audio[12](audio);
    app.Command("""{"type":"save-shortcut"}""").GetAwaiter().GetResult();
    var files = Directory.GetFiles(defaults.Folder, "* - *.mp4");
    Check(files.Length == 2 && files.Select(f => Path.GetFileName(f)[..32]).Distinct().Count() == 1 && Clip.List(defaults.Folder).Length == 3, "one shortcut must save each app");
    foreach (var file in files)
    {
        var named = Clip.Find(defaults.Folder, Path.GetFileNameWithoutExtension(file));
        Check(desktop.Triggers[named.Id] == "shortcut", "missing shortcut indicator for " + named.Id);
        Check(media.Poster(named.Video, default).Tracks.SequenceEqual(["Mix", "Discord", "Voice"]), "missing selected audio");
        Check(!named.HasText, "transcribed a clip with every track left out");
        var absent = Fixture("-i", file, "-map", "0:a:2", "-f", "s16le");
        Check(absent.Length > 0 && !absent.AsSpan().ContainsAnyExcept((byte)0), "absent track should be silent");
    }
    Console.WriteLine("PASS: two named MP4s on one press, separate tracks and mix-only sharing");

    app.Command("""{"type":"open-saver"}""").GetAwaiter().GetResult();
    Check(desktop.Saver.EnumerateArray().Select(s => s.GetProperty("name").GetString()).SequenceEqual(["Game", "Discord"])
        && Clip.List(defaults.Folder).Length == 3, "opening the saver wrote files or offered the wrong windows");
    foreach (var packet in replay.Video) desktop.Videos[12](packet.Frame, packet.Keyframe);
    app.Command("""{"type":"save-selected","selected":[1]}""").GetAwaiter().GetResult();
    var picked = Directory.GetFiles(defaults.Folder, "* - *.mp4").Except(files).Single();
    Check(picked.EndsWith(" - Discord.mp4") && Math.Abs(media.Describe(picked, default).Duration - 11) < .06,
        "the saver included an unchecked window or frames recorded while choosing");
    app.Command("""{"type":"search","app":"Discord"}""").GetAwaiter().GetResult();
    Check(desktop.SearchReply.GetProperty("clips").EnumerateArray().Select(c => c.GetProperty("trigger").GetString())
        .SequenceEqual(["manual", "shortcut"]), "search confused the picker and the shortcut");
    app.OpenLastClip();
    Check(desktop.Opened == picked, "open action ignored the chosen window");
    desktop.Foreground = game;
    Apply(current with { Transcribe = false });
    foreach (var packet in replay.Video) desktop.Videos[game.Pid](packet.Frame, packet.Keyframe);
    desktop.Saver = default;
    app.Command("""{"type":"open-saver"}""").GetAwaiter().GetResult();
    Check(desktop.Saver.ValueKind == JsonValueKind.Undefined, "offered the picker in current-window mode");
    app.Hidden();
    desktop.Shown = false;
    desktop.Notifications.Clear();
    app.Command("""{"type":"save"}""").GetAwaiter().GetResult();
    var latest = Directory.GetFiles(defaults.Folder, "* - Game.mp4").Except(files).Single();
    desktop.Foreground = null;
    app.Command("""{"type":"save"}""").GetAwaiter().GetResult();
    app.OpenLastClip();
    Check(desktop.Notifications.SequenceEqual([1]) && !desktop.Shown && desktop.Opened == latest,
        "background save or subsequent failed save lost the exact MP4");
    app.Command("""{"type":"ready"}""").GetAwaiter().GetResult();
    Apply(chosen with { SkipTracks = ["discord", "Voice"] });

    JsonElement Edit(string method, object fields, bool expectError = false)
    {
        var msg = JsonSerializer.SerializeToElement(fields).Deserialize<Dictionary<string, object>>()!;
        msg["type"] = "editor";
        msg["request"] = Guid.NewGuid().ToString();
        msg["method"] = method;
        app.Command(JsonSerializer.Serialize(msg)).GetAwaiter().GetResult();
        var reply = desktop.Reply;
        Check(reply.GetProperty("request").GetString() == (string)msg["request"] && reply.TryGetProperty("error", out _) == expectError,
            $"Unexpected {method} response: {reply}");
        return expectError ? reply : reply.GetProperty("result");
    }

    var anchor = Path.GetFileNameWithoutExtension(files[0]);
    var other = Path.GetFileNameWithoutExtension(files[1]);
    var original = File.ReadAllBytes(files[0]);
    Edit("open", new { anchor = files[0] }, true);
    var blank = new { anchor = (string?)null };
    Check(Edit("open", blank).GetProperty("anchor").ValueKind == JsonValueKind.Null, "first editor was not blank");
    Edit("store", new { project = new { media = Array.Empty<object>() } });
    Edit("close", new { });
    Edit("open", new { anchor = other });
    Edit("close", new { }); // Closed before the first draft was saved.
    Check(Edit("open", blank).GetProperty("project").ValueKind == JsonValueKind.Object, "lost the unanchored draft");
    var opened = Edit("open", new { anchor });
    Check(opened.GetProperty("project").ValueKind == JsonValueKind.Null, "unexpected draft");
    Edit("url", new { path }, true);
    desktop.Picks = [Path.GetFullPath(args[2])];
    string imported = Edit("pick", new { })[0].GetString()!;
    Check(!imported.Contains("jfk") && Edit("describe", new { path = imported }).GetProperty("audio").GetBoolean(), "file grant");
    var vertical = new { x = .25, y = 0, width = .31640625, height = 1 };
    var blurs = new[] { new { id = "chat", x = .3, y = .1, width = .2, height = .25, start = 1.5, end = 2.5 } };
    var project = new { media = new[] { new { path = anchor }, new { path = imported } }, aspect = "9:16",
        video = new { muted = false, clips = new[] { new { path = anchor, start = 1, end = 3, crop = vertical, blurs } } } };
    Edit("store", new { project });
    Edit("close", new { });
    Check(Edit("open", new { anchor = other }).GetProperty("project").ValueKind == JsonValueKind.Null, "draft leaked to other clip");
    Edit("describe", new { path = imported }, true);
    Edit("close", new { });
    var standalone = Edit("open", blank);
    Check(standalone.GetProperty("project").GetProperty("media").GetArrayLength() == 0, "replay displaced standalone draft");
    Edit("close", new { });
    var resumed = Edit("open", new { anchor });
    Check(resumed.GetProperty("project").GetProperty("media")[1].GetProperty("path").GetString() == imported, "lost draft");
    Check(JsonElement.DeepEquals(resumed.GetProperty("project"), JsonSerializer.SerializeToElement(project)), "draft lost its crop or blur boxes");
    var proxy = Edit("proxy", new { path = anchor, stream = 1 }).GetString();
    Check(File.Exists(proxy) && Path.GetExtension(proxy) == ".m4a", "missing audio preview");
    var video = new[] { new { path = anchor, start = 1, end = 3, at = 0, gain = 0 } };
    var overlay = new[] { new { path = imported, start = 3, end = 5, at = 0, gain = 1 } };
    var presets = new[] { new { name = "PC", format = "mkv", quality = "medium" }, new { name = "Audio", format = "m4a", quality = "high" } };
    Edit("render", new { video, audio = overlay, library = true, transcribe = false, burn = false, name = "Cut", presets });
    var savedCut = Clip.Find(defaults.Folder, desktop.Runs[0].GetProperty("clip").GetString()!);
    var cut = media.Poster(savedCut.Video, default);
    Check(cut.Audio && Math.Abs(cut.Seconds - 2) < 0.06 && File.ReadAllBytes(files[0]).SequenceEqual(original), "destructive or wrong cut");
    var framed = new[] { new { path = anchor, start = 1, end = 3, at = 0, gain = 0, crop = vertical, blurs } };
    var one = presets[..1];
    Edit("render", new { video = framed, audio = overlay, library = false, transcribe = false, burn = false, name = "Vertical", presets = one });
    Check(media.Describe(Path.Combine(defaults.Folder, "Exports", "Vertical - PC.mkv"), default).Video is { Width: 202, Height: 360 },
        "the editor's crop did not reach the export: " + desktop.Runs);
    var outside = new[] { framed[0] with { crop = vertical with { x = .7 } } };
    Edit("render", new { video = outside, audio = overlay, library = false, transcribe = false, burn = false, name = "Outside", presets = one });
    Check(desktop.Runs[0].GetProperty("error").GetString()!.Contains("crop") && !Directory.GetFiles(Path.Combine(defaults.Folder, "Exports"), "Outside*").Any(),
        "exported a crop outside the picture");
    Edit("render", new { video, audio = overlay, library = false, transcribe = false, burn = false, name = "Highlight", presets });
    Check(desktop.Runs.GetArrayLength() == 2 && Directory.GetFiles(Path.Combine(defaults.Folder, "Exports"), "Highlight - *").Length == 2,
        "missing batch output: " + desktop.Runs);
    Edit("copy", new { id = desktop.Runs[1].GetProperty("id").GetString() });
    Check(desktop.Copied == Path.Combine(defaults.Folder, "Exports", "Highlight - Audio.m4a"), "wrong file copied");
    Edit("close", new { });
    Check(!File.Exists(proxy) && !app.Busy && desktop.Videos.Count == 2, "editor leaked files or stopped capture");

    Edit("open", new { anchor });
    imported = Edit("pick", new { })[0].GetString()!;
    // Made-up lines show whether an export used the saved text or listened again.
    string Cut(object[] pictures, object[] sound, bool burn)
    {
        Edit("render", new { video = pictures, audio = sound, library = true, transcribe = true, burn, name = "Words", presets });
        Check(desktop.Runs[0].GetProperty("error").ValueKind == JsonValueKind.Null, "cut failed: " + desktop.Runs);
        return Clip.Find(defaults.Folder, desktop.Runs[0].GetProperty("clip").GetString()!).Video;
    }
    string Words(string movie) => File.ReadAllText(Path.ChangeExtension(movie, ".txt"));
    File.WriteAllText(Path.ChangeExtension(files[0], ".txt"), "[00:01.000 - 00:02.500] Zebra one\n[00:04.000 - 00:05.000] Zebra two\n");
    object Part(string path, double start, double end, double at) => new { path, start, end, at };
    object[] swapped = [Part(anchor, 4, 6, 0), Part(anchor, 0, 2, 2)];
    var clean = Cut(swapped, [], true);
    Check(Words(clean) == "[00:00.000 - 00:01.000] Zebra two\n[00:03.000 - 00:04.000] Zebra one\n" && media.Poster(clean, default).Burned,
        "saved lines did not follow the cut: " + Words(clean));
    foreach (var heard in new[] { Cut(swapped, [Part(imported, 3, 7, 0)], false), Cut([Part(other, 0, 11, 0)], [], false) })
        Check(!Words(heard).Contains("Zebra") && Words(heard).Contains("ask", StringComparison.OrdinalIgnoreCase),
            "new or untranscribed speech was not transcribed: " + Words(heard));
    // This source has captions in the picture. Asking for them again must not change a frame.
    object[] burnedPart = [Part(clip.Id, 0, 3, 0)];
    Check(File.ReadAllBytes(Cut(burnedPart, [], true)).SequenceEqual(File.ReadAllBytes(Cut(burnedPart, [], false))), "captioned a clip twice");
    Edit("close", new { });

    // Block the first job, so the second can't reach the renderer before its cancellation.
    using var gate = new SemaphoreSlim(0, 1);
    var queue = new CutExports(desktop, media, data, gate, _ => { }, () => { }, default);
    var batch = JsonSerializer.SerializeToElement(new { library = false, transcribe = false, burn = false, name = "Queued", presets });
    var waiting = queue.Start(batch, [], [], defaults.Folder, defaults.Folder, false);
    queue.Action("cancel", queue.Runs[1].Id);
    Check(queue.Runs[1].Error == "Cancelled" && queue.Busy, "queued export still looks pending after cancellation");
    queue.Action("cancel", queue.Runs[0].Id);
    waiting.GetAwaiter().GetResult();
    Check(!queue.Busy && queue.Runs.All(r => r.Error == "Cancelled"), "cancelled batch unexpectedly rendered");
    Console.WriteLine("PASS: isolated drafts, native imports, non-destructive cuts, background capture, batch exports and cleanup");
    using (var job = media.Begin())
    {
        // Captions go on last: sharp over a blur, and in two lines at the foot of a vertical picture.
        string dark = Path.Combine(root, "dark.mkv");
        File.WriteAllBytes(dark, Fixture("-f", "lavfi", "-i", "color=black:s=640x360:r=30:d=11", "-i", Path.GetFullPath(args[2]),
            "-c:v", "libx264", "-c:a", "aac", "-f", "matroska"));
        var dim = new CutSegment(dark, 0, 10.9, 0, Crop: new(.25, 0, .31640625, 1), Blurs: [new(0, .5, 1, .5, 0, 10.9)]);
        var result = media.Render(job, [dim], [], new("mp4", 720, null, "high", null), false, true, false, _ => { }, default).GetAwaiter().GetResult();
        var cue = result.Cues!.MaxBy(c => c.Text.Length)!;
        var luma = Fixture("-ss", ((cue.Start + cue.End) / 2000d).ToString(System.Globalization.CultureInfo.InvariantCulture), "-i", result.File,
            "-frames:v", "1", "-vf", "format=yuv420p,extractplanes=y", "-f", "rawvideo");
        var lit = Enumerable.Range(0, luma.Length).Where(i => luma[i] > 200).ToArray();
        Check(luma.Length == 720 * 1280 && lit.Length > 1000 && cue.Text.Length > 30, "captions are missing or blurred");
        Check(lit[0] / 720 > 1280 * .85 && lit[^1] / 720 < 1280 * .97 && lit.Min(i => i % 720) > 14 && lit.Max(i => i % 720) < 706,
            $"captions don't fit a vertical picture: rows {lit[0] / 720}-{lit[^1] / 720}");
        Console.WriteLine("PASS: vertical crop from the editor, crop and blur in drafts, captions over both");
    }
    EditMediaTests.Run(media, root);
}
finally { Directory.Delete(root, true); }

sealed class Clock : TimeProvider
{
    public long Sample;
    public override long TimestampFrequency => 48000;
    public override long GetTimestamp() => Sample;
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(Sample / 48000d);
}

sealed class Desktop(string downloads) : IDesktop
{
    public string Downloads => downloads;
    public bool OpenAtLogin { get; set; }
    public RunningApp? Foreground;
    public bool InLibrary;
    public RunningApp? CurrentWindow(RunningApp? previous) => InLibrary ? previous : Foreground;
    public List<int> Notifications = [];
    public void ClipSaved(int count) => Notifications.Add(count);
    public string? Opened;
    public void OpenVideo(string file) => Opened = file;
    public string? Installer;
    public void InstallUpdate(string installer) => Installer = installer;
    public RunningApp[] Apps = [];
    public RunningApp[] Applications(string[]? audioNames = null) => Apps
        .Where(a => a.Window != 0 || audioNames == null || audioNames.Any(a.Matches)).ToArray();
    public bool AppAudioSupported => true;
    public Dictionary<int, Action<byte[], bool>> Videos = [];
    public Dictionary<int, Action<byte[]>> Audio = [];
    public Dictionary<int, Action<string>> AudioFailure = [];
    public bool Alert, Shown;
    public string Shortcut = "";
    public bool RegisterShortcut(string shortcut) { Shortcut = shortcut; return true; }
    private sealed class Feed(Action close) : IDisposable { public void Dispose() => close(); }
    public IDisposable CaptureVideo(RunningApp? app, Action<byte[], bool> write, Action<string> failed)
    {
        int id = app?.Pid ?? 0;
        Videos.Add(id, write);
        return new Feed(() => Videos.Remove(id));
    }
    public IDisposable CaptureAudio(RunningApp? app, bool mic, Action<byte[]> write, Action<string> failed)
    {
        int id = mic ? -1 : app?.Pid ?? 0;
        Audio.Add(id, write);
        AudioFailure[id] = failed;
        return new Feed(() => Audio.Remove(id));
    }
    public string Label = "";
    public void Tray(string label, bool running, bool canSave, bool applications)
    {
        Label = label;
        Alert = label.Contains("attention");
    }
    public void Show() => Shown = true;
    public string? Warning, LastMessage, SearchRaw, Notice;
    public JsonElement Reply, Runs, SearchReply, State, Transcript, Saver;
    public Dictionary<string, string?> Triggers = [];
    public string[] Picks = [];
    public string? Copied;
    public void Send(string message)
    {
        using var json = JsonDocument.Parse(message);
        switch (LastMessage = json.RootElement.GetProperty("type").GetString())
        {
            case "editReply": Reply = json.RootElement.Clone(); break;
            case "transcript": Transcript = json.RootElement.Clone(); break;
            case "editBatch": Runs = json.RootElement.GetProperty("runs").Clone(); break;
            case "state": State = json.RootElement.Clone(); break;
            case "library":
                Triggers = json.RootElement.GetProperty("clips").EnumerateArray()
                    .ToDictionary(c => c.GetProperty("id").GetString()!, c => c.GetProperty("trigger").GetString());
                break;
            case "clip-saver": Saver = json.RootElement.GetProperty("sources").Clone(); break;
            case "notice": Notice = json.RootElement.GetProperty("message").GetString(); break;
            case "search": SearchReply = json.RootElement.Clone(); SearchRaw = message; break;
        }
        if (json.RootElement.TryGetProperty("warning", out var warning)) Warning = warning.GetString();
    }
    public string? ChooseFolder(string current) => null;
    public string[] MediaFiles(bool paste) => Picks;
    public void Reveal(string path) { }
    public void Copy(string value, bool file) => Copied = value;
    public string VideoUrl(string file) => file;
    public void ClearVideoUrls() { }
}

static class Fixtures
{
    public static byte[] Generate(Media media, params string[] arguments)
    {
        var info = new ProcessStartInfo(media.FFmpeg) { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var arg in arguments.Prepend("error").Prepend("-v").Append("pipe:1")) info.ArgumentList.Add(arg);
        using var child = Process.Start(info)!;
        using var memory = new MemoryStream();
        child.StandardOutput.BaseStream.CopyTo(memory);
        child.WaitForExit();
        if (child.ExitCode != 0) throw new Exception("could not make fixture");
        return memory.ToArray();
    }

    public static byte[] Video(Media media) => Generate(media, "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=30", "-frames:v", "331", "-c:v", "libx264",
        "-threads", "3", "-preset", "ultrafast", "-g", "30", "-bf", "0", "-x264-params", "aud=1:repeat-headers=1", "-f", "h264");
}
