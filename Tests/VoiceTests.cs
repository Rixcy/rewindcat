using System.Runtime.InteropServices;
using System.Text.Json;
using Reelback;

static class VoiceTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    // Loud samples are speech. The text is whatever the test says it is.
    private sealed class Speech : ISpeech
    {
        public volatile string Text = "";
        public volatile int Detected, Transcribed;
        public volatile bool Disposed;
        public float[]? Slice;
        public (int Start, int End)? Detect(float[] window)
        {
            Detected++;
            int start = Array.FindIndex(window, x => Math.Abs(x) > .1f);
            return start < 0 ? null : (start, Array.FindLastIndex(window, x => Math.Abs(x) > .1f) + 1);
        }
        public Task<string> Transcribe(float[] slice, CancellationToken token)
        {
            Transcribed++;
            Slice = slice;
            return Task.FromResult(Text);
        }
        public ValueTask DisposeAsync() { Disposed = true; return default; }
    }

    private static byte[] Tone(double seconds, int channels = 1, double hertz = 440, short level = 16000)
    {
        var samples = new short[(int)(seconds * 48000) * channels];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = (short)(level * Math.Sin(2 * Math.PI * hertz * (i / channels) / 48000));
        return MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();
    }

    private static List<float[]> Hear(VoiceFeed feed, ISpeech speech, int packet, params byte[][] sounds)
    {
        var slices = new List<float[]>();
        byte[] all = [.. sounds.SelectMany(s => s)];
        for (int i = 0; i < all.Length; i += packet)
        {
            feed.Write(all[i..Math.Min(all.Length, i + packet)]);
            while (feed.Next(speech.Detect) is { } slice) slices.Add(slice);
        }
        return slices;
    }

    public static void Run(string root)
    {
        Phrases();
        SettingsRules(Path.Combine(root, "voice settings"), root);
        Feeds();
        Trigger();
        Routes(root);
        Lifecycle(Path.Combine(root, "voice app"), root);
        Console.WriteLine("PASS: voice phrases, settings, speech gating, cooldown, input selection and pausing");
    }

    private static void Phrases()
    {
        string[] phrases = ["Jarvis, clip it", "clip that"];
        foreach (string heard in new[] { "Jarvis, clip it!", " JARVIS CLIP IT", "jarvis... clip-it?", "Oh wow. Jarvis,\nclip it, please.", "Jarvis Clipit." })
            Check(VoicePhrase.Match(heard, phrases) == "Jarvis, clip it", "missed " + heard);
        foreach (string heard in new[] { "Clip that!", "Oh my god, clip that!", "Clip that, please." })
            Check(VoicePhrase.Match(heard, phrases) == "clip that", "missed " + heard);
        foreach (string heard in new[] { "", "Jarvis", "clip it", "Tell me you clipped that.", "Please tell me you clip that", "Eclip that", "clip thatch", "it clip Jarvis",
            "Do not clip that.", "Don't clip that!", "Please don’t clip that.", "You can clip that out." })
            Check(VoicePhrase.Match(heard, phrases) == null, "false trigger on " + heard);
        Check(VoicePhrase.Normalize("Let’s SAVE  the café!") == "lets save the cafe", "apostrophe, accent or spacing");
    }

    private static void SettingsRules(string data, string downloads)
    {
        var prefs = new Preferences(data, downloads);
        var defaults = prefs.Read();
        Check(!defaults.VoiceTrigger && defaults.VoiceMic, "voice trigger must be opt-in and default to the microphone");
        defaults.Validate();
        void Rejects(Settings settings, string message)
        {
            try { settings.Validate(); }
            catch (ArgumentException) { return; }
            throw new Exception(message);
        }
        var mic = defaults with { Mic = true, VoiceTrigger = true };
        mic.Validate();
        Rejects(defaults with { VoiceTrigger = true }, "listened without a captured voice input");
        Rejects(mic with { VoiceMic = false }, "listened without a chosen input");
        Rejects(mic with { VoiceApps = ["Discord"] }, "listened to an app missing from the replay");
        foreach (var phrases in new string[][] { [], ["cli"], ["!!! ???"], [" clip that"], ["clip\nthat"], [new('a', 61)],
            ["a b c d e f g h i"], ["Clip that", "clip, that!"], ["one1", "two2", "three", "four", "five", "six6"], null!, [null!] })
            Rejects(mic with { VoicePhrases = phrases }, "accepted phrases " + JsonSerializer.Serialize(phrases));
        Rejects(mic with { VoiceSeconds = 0 }, "accepted an empty save");
        var chosen = defaults with
        {
            Enabled = true, SystemAudio = false, AudioApps = ["Discord", "Music"], VoiceTrigger = true, VoiceApps = ["discord"],
            VoicePhrases = ["Jarvis, clip it", "save the moment"], VoiceSeconds = null,
        };
        chosen.Validate();
        (defaults with { CurrentWindow = false, SystemAudio = false, MatchAudio = true, Applications = ["Discord"], VoiceTrigger = true, VoiceApps = ["Discord"] }).Validate();
        prefs.Write(chosen);
        var saved = prefs.Read();
        Check(saved.SameVoice(chosen) && saved.VoiceSeconds == null && saved.Enabled == true, "voice settings were not kept");
        Check(!saved.SameVoice(chosen with { VoicePhrases = ["save the moment"] }) && saved.SameCapture(chosen with { VoicePhrases = ["other"] }),
            "a phrase change must reach the listener without clearing the replay");
        // Settings from the previous version have no voice fields.
        File.WriteAllText(Path.Combine(data, "settings.json"),
            JsonSerializer.Serialize(new { folder = chosen.Folder, shortcut = chosen.Shortcut, seconds = 60, mic = true, enabled = true }));
        var upgraded = prefs.Read();
        Check(upgraded is { Enabled: true, Seconds: 60, Mic: true, VoiceTrigger: false }, "upgrade lost settings or turned listening on");
    }

    private static void Feeds()
    {
        float Peak(double hertz, int channels)
        {
            var feed = new VoiceFeed(channels);
            feed.Write(Tone(1, channels, hertz));
            return feed.Read(1000, 15000).Max(Math.Abs);
        }
        Check(Math.Abs(Peak(1000, 1) - .488) < .01 && Math.Abs(Peak(1000, 2) - .488) < .01, "resampling changed the level of speech");
        Check(Peak(12000, 2) < .005, "a 12 kHz tone folded back into the speech band");
        var left = new short[9600];
        for (int i = 0; i < left.Length; i += 2) left[i] = 16384;
        var stereo = new VoiceFeed(2);
        stereo.Write(MemoryMarshal.AsBytes(left.AsSpan()).ToArray());
        Check(Math.Abs(stereo.Read(1000, 1001)[0] - .25) < .001, "stereo must average to mono");

        var speech = new Speech();
        byte[] silence = new byte[48000 * 2];
        Check(Hear(new(1), speech, 960, silence, silence, silence).Count == 0 && speech.Detected == 0, "silence reached the speech model");
        var one = Hear(new(1), speech, 960, silence, Tone(1), silence);
        var odd = Hear(new(1), speech, 4098, silence, Tone(1), silence);
        // 0.3 s of lead-in, 1 s of speech and 0.2 s after it.
        Check(one.Count == 1 && Math.Abs(one[0].Length - 24000) < 200, "wrong slice around a phrase");
        Check(Math.Abs(one[0][..4700].Max(Math.Abs)) < .01 && one[0][4900..20000].Max(Math.Abs) > .4, "slice does not line up with the speech");
        Check(odd.Count == 1 && odd[0].SequenceEqual(one[0]), "packet size changed the slice");
        Check(Hear(new(1), speech, 960, silence, Tone(.1), silence).Count == 0, "a click counted as a phrase");
        Check(Hear(new(1), speech, 960, Tone(5), silence).Count == 0, "a long conversation reached Whisper");
        Check(Hear(new(1), speech, 960, Tone(1), silence, Tone(1), silence).Count == 2, "two phrases were joined");

        // Loopback devices can stop sending packets as soon as the sound ends.
        var stopped = new VoiceFeed(1);
        Check(Hear(stopped, speech, 960, Tone(1)).Count == 0, "phrase ended while it was still loud");
        float[]? ended = null;
        for (int i = 0; i < 5 && ended == null; i++) { stopped.Poll(); ended = stopped.Next(speech.Detect); }
        Check(ended != null, "a phrase never ended after its device went quiet");

        var stalled = new VoiceFeed(1);
        stalled.Write(Tone(20));
        Check(stalled.Next(speech.Detect) == null, "used audio the ring had already overwritten");
    }

    private static void Trigger()
    {
        var clock = new Clock();
        var speech = new Speech { Text = "Jarvis, clip it!" };
        var heard = new List<string>();
        bool busy = false;
        var settings = new Settings("", "") { VoiceTrigger = true };
        using var trigger = new VoiceTrigger(settings, _ => speech, () => busy, (_, phrase) => heard.Add(phrase), clock);
        Check(trigger.State == "waiting", "claimed to listen without an input");
        VoiceFeed mic = new(1), chat = new(2);
        trigger.Feeds = [mic, chat];
        void Say(params VoiceFeed[] feeds)
        {
            foreach (var feed in feeds) feed.Write(Tone(1, feed == mic ? 1 : 2));
            for (int i = 0; i < 8; i++)
            {
                trigger.Step().GetAwaiter().GetResult();
                clock.Sample += 12000;
            }
        }
        Say(mic, chat);
        Check(heard.SequenceEqual(["Jarvis, clip it"]) && speech.Transcribed == 1, "an echo on a second input saved twice");
        Check(speech.Slice!.All(x => x == 0), "kept the speech after matching it");
        Check(trigger.State == "resting", "no cooldown after a save");
        clock.Sample += 15 * 48000;
        Say(mic);
        Check(heard.Count == 1 && speech.Transcribed == 1, "cooldown let a duplicate through");
        clock.Sample += 5 * 48000;
        Check(trigger.State == "listening", "cooldown never ended");
        Say(chat);
        Check(heard.Count == 2, "missed a phrase after the cooldown");
        trigger.Rearm();
        Say(mic);
        Check(heard.Count == 3, "a failed save must not start a cooldown");
        trigger.Rearm();
        speech.Text = "Nice shot.";
        Say(mic);
        Check(heard.Count == 3 && trigger.State == "listening", "triggered on other speech");
        speech.Text = "Clip that.";
        busy = true;
        int before = speech.Detected;
        Say(mic);
        Check(trigger.State == "resting" && speech.Detected == before, "speech models ran during another job");
        busy = false;
        Say();
        Check(heard.Count == 3, "saved a phrase from before the job finished");
        Say(mic);
        Check(heard[^1] == "clip that", "did not resume after the job");
    }

    private static void Routes(string root)
    {
        var clock = new Clock();
        RunningApp game = new("Game", 11, 51), chat = new("Discord", 12, 52);
        var desktop = new Desktop(root) { Apps = [game, chat] };
        int Listened(Settings settings, params int[] inputs)
        {
            settings.Validate();
            var speech = new Speech { Text = "clip that" };
            int count = 0;
            using var trigger = new VoiceTrigger(settings, _ => speech, () => false, (_, _) => count++, clock);
            using var capture = new CaptureSet(desktop, settings, clock) { Voice = trigger };
            clock.Sample += 48000;
            capture.Update();
            foreach (int input in inputs) desktop.Audio[input](Tone(1, input == -1 ? 1 : 2));
            for (int i = 0; i < 8; i++) trigger.Step().GetAwaiter().GetResult();
            int heard = count;
            capture.Voice = null;
            foreach (int input in inputs) desktop.Audio[input](Tone(1, input == -1 ? 1 : 2));
            trigger.Rearm();
            for (int i = 0; i < 8; i++) trigger.Step().GetAwaiter().GetResult();
            Check(count == heard, "kept tapping an input after listening stopped");
            return heard;
        }
        var mic = new Preferences(Path.Combine(root, "none"), root).Read() with { CurrentWindow = false, Mic = true, VoiceTrigger = true };
        Check(Listened(mic, 0) == 0 && Listened(mic, -1) == 1, "system audio triggered a save or the microphone did not");
        var both = mic with { SystemAudio = false, AudioApps = ["Game", "Discord"], VoiceApps = ["discord"], VoiceMic = false };
        Check(Listened(both, 11) == 0 && Listened(both, -1) == 0 && Listened(both, 12) == 1, "listened to the wrong app");
        var match = mic with { Mic = false, SystemAudio = false, MatchAudio = true, Applications = ["Game", "Discord"], VoiceApps = ["Discord"] };
        Check(Listened(match, 11) == 0 && Listened(match, 12) == 1, "per-app audio did not follow the chosen app");
    }

    // The controller expects one UI thread, so never overlap its callbacks.
    private sealed class Ui : SynchronizationContext
    {
        private readonly Lock gate = new();
        public override void Post(SendOrPostCallback d, object? state) => ThreadPool.QueueUserWorkItem(_ => { lock (gate) d(state); });
        public void Run(Action action) { lock (gate) action(); }
        public void Until(Func<bool> done, string message) => Check(SpinWait.SpinUntil(() => { lock (gate) return done(); }, 10_000), message);
    }

    private static void Lifecycle(string data, string downloads)
    {
        var ui = new Ui();
        SynchronizationContext.SetSynchronizationContext(ui);
        var desktop = new Desktop(downloads);
        var opened = new List<Speech>();
        var prefs = new Preferences(data, downloads);
        var settings = prefs.Read() with { CurrentWindow = false, Mic = true, VoiceTrigger = true, Enabled = true };
        prefs.Write(settings);
        using var app = new Controller(desktop, data, new Media("", "", data), _ => { var s = new Speech(); opened.Add(s); return s; });
        void Command(object message) => app.Command(JsonSerializer.Serialize(message, Preferences.Json)).GetAwaiter().GetResult();
        string? Voice() => desktop.State.GetProperty("voice").GetString();
        ui.Run(() =>
        {
            app.Launch(true);
            Command(new { type = "ready" });
            desktop.Videos[0]([1], true);
        });
        ui.Until(() => Voice() == "listening" && desktop.Label.EndsWith("Voice trigger on"), "no listening indicator: " + desktop.Label);
        ui.Run(() => desktop.Audio[-1](Tone(1)));
        ui.Until(() => opened.Count == 1 && opened[0].Transcribed == 1, "worker did not process the microphone");
        ui.Run(() =>
        {
            var first = desktop.Videos[0];
            Command(new { type = "apply", settings = settings with { VoicePhrases = ["save the moment"] }, login = false });
            Check(desktop.Videos[0] == first && Voice() == "listening", "a phrase change restarted capture");
            desktop.Audio[-1](Tone(1));
        });
        ui.Until(() => opened[0].Disposed, "old phrases kept listening");
        ui.Until(() => opened.Count == 2 && opened[1].Transcribed == 1, "new phrases did not listen");
        ui.Run(() =>
        {
            app.Suspend(true);
            Check(Voice() == null && !desktop.Label.Contains("Voice"), "indicator stayed on while locked");
        });
        ui.Until(() => opened[1].Disposed, "a locked session kept the speech models");
        ui.Run(() =>
        {
            app.Suspend(false);
            Check(Voice() == "listening", "did not listen again after unlock");
            Command(new { type = "toggle" });
            Check(Voice() == null, "a paused replay kept listening");
            Command(new { type = "toggle" });
            Command(new { type = "apply", settings = settings with { VoiceTrigger = false }, login = false });
            Check(Voice() == null && prefs.Read() is { VoiceTrigger: false, Enabled: true }, "could not turn the voice trigger off");
            Command(new { type = "apply", settings = settings with { Mic = false }, login = false });
            Check(desktop.LastMessage == "invalid" && !prefs.Read().VoiceTrigger, "saved a trigger with nothing to listen to");
            app.Dispose();
        });
    }

    // A spoken phrase to a real MP4, with synthetic devices and recognition.
    public static void Save(string tools)
    {
        string root = Directory.CreateTempSubdirectory("Reelback voice ").FullName;
        try
        {
            var ui = new Ui();
            SynchronizationContext.SetSynchronizationContext(ui);
            var media = new Media(tools, root, Path.Combine(root, "work"));
            var desktop = new Desktop(root);
            var speech = new Speech { Text = " Jarvis, clip it!" };
            var prefs = new Preferences(root, root);
            var settings = prefs.Read() with { CurrentWindow = false, Seconds = 60, Mic = true, VoiceTrigger = true, Transcribe = false, Enabled = true };
            prefs.Write(settings);
            byte[] stream = Fixtures.Video(media);
            using var app = new Controller(desktop, root, media, _ => speech);
            ui.Run(() =>
            {
                app.Launch(true);
                app.Command("""{"type":"ready"}""").GetAwaiter().GetResult();
                for (int i = 0; i < 4; i++) new H264Reader(desktop.Videos[0]).Push(stream);
            });
            ui.Until(() => desktop.State.GetProperty("voice").GetString() == "listening" && desktop.State.GetProperty("canSave").GetBoolean(), "replay never started listening");
            ui.Run(() => desktop.Audio[-1](Tone(1)));
            ui.Until(() => desktop.Notice != null, "a spoken phrase did not save a clip: " + desktop.Warning);
            Check(desktop.Notice == "Heard “Jarvis, clip it”." && desktop.Notifications.SequenceEqual([1]), "unclear notice: " + desktop.Notice);
            ui.Until(() => !app.Busy, "save never finished");
            ui.Run(() => desktop.Audio[-1](Tone(1)));
            Thread.Sleep(3000);
            var clips = Directory.GetFiles(settings.Folder, "*.mp4");
            Check(clips.Length == 1 && speech.Transcribed == 1, "repeating the phrase saved a duplicate");
            double seconds = media.Describe(clips[0], default).Duration;
            Check(seconds is > 28.9 and < 30.1, $"saved {seconds} seconds of 44 instead of 30");
            Console.WriteLine($"PASS: one {seconds:F1}s MP4 from a phrase said twice");
            ui.Run(app.Dispose);
            var older = Clip.New(settings.Folder, DateTime.Now.AddDays(-1));
            File.Copy(clips[0], older.Video);
            var reopened = new Desktop(root);
            using var next = new Controller(reopened, root, media);
            ui.Run(() => next.Command("""{"type":"ready"}""").GetAwaiter().GetResult());
            Check(reopened.Triggers[Path.GetFileNameWithoutExtension(clips[0])] == "voice" && reopened.Triggers[older.Id] == null,
                "reopening lost the voice indicator or guessed the trigger for an older clip");
        }
        finally { Directory.Delete(root, true); }
    }

    // The bundled models on the public speech sample, which starts with "And
    // so, my fellow Americans" and a pause.
    public static void Listen(Media media, byte[] stereo)
    {
        var heard = new List<string>();
        var clock = new Clock();
        var settings = new Settings("", "") { VoicePhrases = ["clip that", "my fellow Americans!"] };
        using var trigger = new VoiceTrigger(settings, media.Listen, () => false, (_, phrase) => heard.Add(phrase), clock);
        var feed = new VoiceFeed(2);
        trigger.Feeds = [feed];
        for (int i = 0; i < stereo.Length; i += 48000)
        {
            feed.Write(stereo[i..Math.Min(stereo.Length, i + 48000)]);
            clock.Sample += 12000;
            trigger.Step().GetAwaiter().GetResult();
        }
        Check(heard.SequenceEqual(["my fellow Americans!"]), "bundled models heard: " + string.Join(", ", heard));
        Console.WriteLine("PASS: live phrase recognition with the bundled models");
    }
}
