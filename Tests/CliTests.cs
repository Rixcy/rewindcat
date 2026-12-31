using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Reelback;

static class CliTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static void Run(string tools, string cli)
    {
        string root = Directory.CreateTempSubdirectory("Reelback CLI ").FullName;
        try
        {
            var media = new Media(tools, root, Path.Combine(root, "work"));
            var desktop = new Desktop(root) { Foreground = new("Game", 1, 10) };
            var prefs = new Preferences(root, root);
            var clock = new Clock();
            using (var ring = new ReplayBuffer(30, clock, new AudioTrack("Mic", true)))
            {
                ring.AddVideo([1], true);
                clock.Sample = 800;
                long start = clock.Sample;
                clock.Sample = 1600;
                ring.AddVideo([2], false);
                Check(ring.Snapshot(1, start) == null, "record exposed an earlier keyframe");
                ring.AddVideo([3], true);
                ring.AddAudio(Enumerable.Repeat((byte)1, 3200).ToArray(), 0);
                var replay = ring.Snapshot(1, start)!;
                var mix = new short[replay.StereoSamples];
                replay.Mix(mix);
                Check(replay.Video.Length == 1 && mix[1599] == 0 && mix[1600] != 0, "record included earlier sound");
            }

            using (var capture = new CaptureSet(desktop, prefs.Read(), clock))
            using (var job = media.Begin())
            {
                void Window(RunningApp target, string source)
                {
                    desktop.Foreground = target;
                    capture.Update();
                    var send = desktop.Videos[target.Pid];
                    var stream = Fixtures.Generate(media, "-f", "lavfi", "-i", $"color={source}:r=30", "-frames:v", "16",
                        "-c:v", "libx264", "-bf", "0", "-x264-params", "aud=1:repeat-headers=1", "-f", "h264");
                    new H264Reader((bytes, key) => { clock.Sample += 1600; send(bytes, key); }).Push(stream);
                }
                var game = desktop.Foreground!;
                Window(game, "white:s=320x180");
                clock.Sample += 9600;
                Window(new("Chat", 2, 20), "gray:s=180x320");
                clock.Sample += 4800;
                Window(game, "white:s=320x180");
                string file = media.Mux(job, capture.Snapshot().Single().Replay, false, default);
                var pixels = Fixtures.Generate(media, "-xerror", "-i", file, "-vf", "crop=iw:4,fps=30,scale=3:1:flags=area,format=gray", "-f", "rawvideo");
                Check(pixels.Length == 54 * 3 && pixels.Chunk(3).Select((p, i) => i is >= 21 and < 39
                    ? p[0] < 10 && p[1] is > 100 and < 145 && p[2] < 10 : p.All(y => y > 240)).All(ok => ok),
                    "window switch changed frame order, timing or aspect ratio");
            }

            async Task<JsonElement> CallArgs(string[] arguments, int exit = 0)
            {
                var info = new ProcessStartInfo(cli) { UseShellExecute = false, RedirectStandardOutput = true };
                foreach (var arg in arguments) info.ArgumentList.Add(arg);
                using var process = Process.Start(info)!;
                string result = await process.StandardOutput.ReadToEndAsync();
                await process.WaitForExitAsync();
                string label = string.Join(" ", arguments);
                Check(process.ExitCode == exit, $"{label} exited {process.ExitCode}: {result}");
                var json = JsonSerializer.Deserialize<JsonElement>(result);
                Check(json.GetProperty("ok").GetBoolean() == (exit == 0), result);
                return json;
            }
            Task<JsonElement> Call(string command, int exit = 0) => CallArgs(command.Split(' ', StringSplitOptions.RemoveEmptyEntries), exit);
            JsonElement Run(string command, int exit = 0) => Call(command, exit).GetAwaiter().GetResult();
            JsonElement RunArgs(int exit, params string[] arguments) => CallArgs(arguments, exit).GetAwaiter().GetResult();
            Run("record 0", 2);
            Run("snip 3.5", 2);
            Run("apply", 2);
            RunArgs(2, "search");
            RunArgs(2, "search", "   ");
            foreach (string bad in new[] { "frames", "frames a b", "frames a --count 0", "frames a --count 301", "frames a --interval 0",
                "frames a --scene --count 2", "frames a --from 2 --to 2", "frames a --to 0", "frames a --from NaN", "frames a --from -1",
                "frames a --count", "frames a --burn", "trim a 1", "trim a 2 1", "trim a 1 2 --to 3", "export a --format gif",
                "export a --burn --burn", "export a --name b" }) Run(bad, 2);
            Run("status", 3);
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            using var app = new Controller(desktop, root, media);
            app.Launch(false);
            app.Listen(Path.GetDirectoryName(cli)!);
            Check(Run("status").GetProperty("state").GetString() == "setup", "missing setup state");
            Run("start", 1);
            Run("record 1", 1);
            RunArgs(1, "search", "corner");
            Run("frames a", 1);
            Check(desktop.Videos.Count == 0, "bypassed setup");
            var settings = prefs.Read() with { Seconds = 30, SystemAudio = false, Transcribe = false };
            void Apply(Settings next) => app.Command(JsonSerializer.Serialize(new { type = "apply", settings = next, login = false },
                Preferences.Json)).GetAwaiter().GetResult();
            Apply(settings);
            app.Suspend(true);
            Run("start", 1);
            Run("record 1", 1);
            RunArgs(1, "search", "corner");
            app.Suspend(false);
            Run("pause");
            Run("pause");
            Run("snip", 1);
            Run("record 31", 1);
            Check(!prefs.Read().Enabled!.Value && desktop.Videos.Count == 0, "pause or limit ignored");

            // Search saved transcripts and app names while paused, including spaces, non-ASCII and >255-byte queries.
            var searchFolder = settings.Folder;
            var s1 = Clip.New(searchFolder, new DateTime(2026, 12, 23, 20, 14, 6, 251), "Coast Run");
            File.WriteAllBytes(s1.Video, [0, 0, 0, 1]);
            string longPhrase = string.Concat(Enumerable.Repeat("overtake corner ", 20)).Trim();
            File.WriteAllText(s1.Text, Cue.Transcript([
                new(113_000, 116_500, "No way! Please tell me you clipped that."),
                new(117_000, 119_000, "Victory at café 日本語!"),
                new(120_000, 122_000, longPhrase),
            ]));
            var s2 = Clip.New(searchFolder, new DateTime(2026, 12, 23, 19, 48, 53, 100), "Night Drive");
            File.WriteAllBytes(s2.Video, [0, 0, 0, 1]);
            var s3 = Clip.New(searchFolder, new DateTime(2026, 12, 22, 18, 3, 54, 0));
            File.WriteAllBytes(s3.Video, [0, 0, 0, 1]);
            File.WriteAllText(s3.Text, Cue.Transcript([new(5_000, 7_500, "Main screen clipped that too.")]));

            var phraseHit = RunArgs(0, "search", "clipped that");
            Check(phraseHit.GetProperty("query").GetString() == "clipped that", "query echoed wrong");
            var phraseClips = phraseHit.GetProperty("clips");
            Check(phraseClips.GetArrayLength() == 2
                && phraseClips[0].GetProperty("source").GetString() == "Coast Run"
                && phraseClips[0].GetProperty("video").GetString() == s1.Video
                && phraseClips[0].GetProperty("transcript").GetString() == s1.Text
                && phraseClips[0].GetProperty("cues")[0].GetProperty("start").GetInt32() == 113_000
                && phraseClips[0].GetProperty("cues")[0].GetProperty("end").GetInt32() == 116_500
                && phraseClips[0].GetProperty("cues")[0].GetProperty("text").GetString() == "No way! Please tell me you clipped that."
                && phraseClips[1].GetProperty("source").ValueKind == JsonValueKind.Null
                && phraseClips[1].GetProperty("video").GetString() == s3.Video
                && phraseClips[1].GetProperty("transcript").GetString() == s3.Text,
                "CLI phrase search returned unexpected payload: " + phraseHit);

            var multiArgHit = RunArgs(0, "search", "clipped", "that");
            Check(multiArgHit.GetProperty("clips").GetArrayLength() == 2, "multi-arg CLI search failed");

            var unicodeHit = RunArgs(0, "search", "café 日本語");
            Check(unicodeHit.GetProperty("query").GetString() == "café 日本語"
                && unicodeHit.GetProperty("clips").GetArrayLength() == 1
                && unicodeHit.GetProperty("clips")[0].GetProperty("cues")[0].GetProperty("start").GetInt32() == 117_000,
                "CLI non-ASCII search failed: " + unicodeHit);

            var longHit = RunArgs(0, "search", longPhrase);
            Check(longHit.GetProperty("clips").GetArrayLength() == 1
                && longHit.GetProperty("clips")[0].GetProperty("cues")[0].GetProperty("start").GetInt32() == 120_000,
                "CLI >255-byte search failed: " + longHit);

            var appHit = RunArgs(0, "search", "Night Drive");
            Check(appHit.GetProperty("clips").GetArrayLength() == 1
                && appHit.GetProperty("clips")[0].GetProperty("source").GetString() == "Night Drive"
                && appHit.GetProperty("clips")[0].GetProperty("video").GetString() == s2.Video
                && appHit.GetProperty("clips")[0].GetProperty("transcript").ValueKind == JsonValueKind.Null
                && appHit.GetProperty("clips")[0].GetProperty("cues").GetArrayLength() == 0,
                "CLI app-name search failed: " + appHit);

            Check(desktop.Videos.Count == 0 && !prefs.Read().Enabled!.Value, "CLI search unexpectedly started capture");
            File.Delete(s1.Video); File.Delete(s1.Text);
            File.Delete(s2.Video);
            File.Delete(s3.Video); File.Delete(s3.Text);

            Run("start");
            Run("snip", 1);
            var stream = Fixtures.Video(media);
            void Feed()
            {
                foreach (var send in desktop.Videos.Values) new H264Reader(send).Push(stream);
            }
            Feed();
            Check(Run("start").GetProperty("canSave").GetBoolean(), "start reset history");
            void Verify(JsonElement reply, int seconds, int count)
            {
                var clips = reply.GetProperty("clips");
                Check(clips.GetArrayLength() == count, "wrong clip count");
                foreach (var clip in clips.EnumerateArray())
                {
                    var path = clip.GetProperty("video").GetString()!;
                    Check(clip.GetProperty("seconds").GetDouble() == seconds
                        && Math.Abs(media.Describe(path, default).Duration - seconds) < .06, "incorrect MP4 duration");
                    Fixtures.Generate(media, "-xerror", "-i", path, "-f", "null");
                }
                Console.WriteLine($"PASS: decoded {count} x {seconds}s MP4");
            }
            Verify(Run("snip 2"), 2, 1);
            Verify(Run("snip"), 11, 1);
            Run("record 1", 1);
            Check(Run("status").GetProperty("canSave").GetBoolean(), "record discarded previous replay");
            Run("pause");
            desktop.Apps = [new("Game", 1, 10), new("Chat", 2, 20)];
            Apply(settings with { CurrentWindow = false, Applications = ["Game", "Chat"] });
            Task<JsonElement> Begin(int seconds, int exit)
            {
                var pending = Call($"record {seconds}", exit);
                Check(SpinWait.SpinUntil(() => Run("status").GetProperty("recording").GetBoolean(), 3000),
                    "timed capture never started");
                return pending;
            }
            var timed = Begin(2, 0);
            Feed();
            Verify(timed.GetAwaiter().GetResult(), 2, 2);
            app.Command("""{"type":"ready"}""").GetAwaiter().GetResult();
            Check(desktop.Triggers.Count == 4 && desktop.Triggers.Values.All(t => t == "cli"), "missing CLI trigger for snip or record");
            Check(desktop.Videos.Count == 0 && prefs.Read().Enabled == false, "temporary recording left devices open");
            var cancelled = Begin(20, 1);
            Run("record 1", 1);
            Run("pause");
            cancelled.GetAwaiter().GetResult();
            Check(desktop.Videos.Count == 0 && !app.Busy, "pause failed to cancel recording");
            using var abandoned = Process.Start(new ProcessStartInfo(cli, "record 30") { UseShellExecute = false })!;
            try
            {
                Check(SpinWait.SpinUntil(() => Run("status").GetProperty("recording").GetBoolean(), 3000),
                    "second timed capture never started");
            }
            finally
            {
                abandoned.Kill();
                abandoned.WaitForExit();
            }
            Check(SpinWait.SpinUntil(() => Run("status").GetProperty("state").GetString() == "paused", 3000),
                "client disconnect left recording on");
            Console.WriteLine("PASS: CLI exit codes, setup, lock, idempotent replay, timed capture, privacy and cancellation");
            ClipCommands(RunArgs, media, app, Apply, cli, root, prefs.Read() with { Applications = null });
        }
        finally { Directory.Delete(root, true); }
    }

    private static void ClipCommands(Func<int, string[], JsonElement> send, Media media, Controller app,
        Action<Settings> apply, string cli, string root, Settings settings)
    {
        JsonElement Run(int exit, params string[] args) => send(exit, args);
        apply(settings);
        string folder = settings.Folder, exports = Path.Combine(folder, "Exports");
        // Each frame has its own luma, far from its neighbours', so a picture
        // shows which frame it is. Only the microphone track has a tone.
        static int Luma(int frame) => 20 + frame * 37 % 200;
        const string id = "Reelback 2026-12-24 10.00.00.000 - Café 日本 (2)";
        string video = Path.Combine(folder, id + ".mp4"), text = Path.Combine(folder, id + ".txt");
        Fixtures.Generate(media, "-f", "lavfi", "-i", "color=s=320x180:r=30:d=5,format=yuv420p,geq=lum='20+mod(N*37,200)':cb=128:cr=128",
            "-f", "lavfi", "-i", "anullsrc=cl=stereo:r=48000:d=5", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=5",
            "-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "1:a", "-c:v", "libx264", "-crf", "4", "-g", "30", "-color_trc", "bt709", "-colorspace", "bt709",
            "-color_primaries", "bt709", "-c:a", "aac", "-metadata:s:a:0", "handler_name=Mix", "-metadata:s:a:1", "handler_name=Microphone",
            "-metadata:s:a:2", "handler_name=Discord", "-y", video, "-f", "null");
        File.WriteAllText(text, "[00:01.000 - 00:03.000] Frame captions\n");
        byte[] original = File.ReadAllBytes(video);

        // Average each picture to one pixel.
        int[] Shown(string file, string crop = "null") => [.. Fixtures.Generate(media, "-i", file, "-vf",
            $"{crop},scale=1:1:flags=area:out_color_matrix=bt709:out_range=tv,format=yuv420p,extractplanes=y", "-fps_mode", "passthrough", "-f", "rawvideo").Select(y => (int)y)];
        void Frames(int[] expected, params string[] options)
        {
            var frames = Run(0, ["frames", id, .. options]).GetProperty("frames").EnumerateArray()
                .Select(f => (Seconds: f.GetProperty("seconds").GetDouble(), Path: f.GetProperty("path").GetString()!)).ToArray();
            var seconds = frames.Select(f => f.Seconds).ToArray();
            Check(seconds.SequenceEqual(expected.Select(n => Math.Round(n / 30d, 3))), "wrong frame times: " + string.Join(", ", seconds));
            Check(frames.All(f => Path.GetDirectoryName(Path.GetDirectoryName(f.Path)) == exports && Path.GetExtension(f.Path) == ".png"),
                "frames left the save folder");
            for (int i = 0; i < frames.Length; i++)
                Check(Math.Abs(Shown(frames[i].Path).Single() - Luma(expected[i])) <= 3, $"frame {expected[i]} has the wrong picture");
        }
        Frames([30, 45, 60, 75], "--from", "1", "--to", "3", "--interval", "0.5");
        Frames([0, 149], "--count", "2");
        Frames([91], "--from", "3.033", "--count", "1");
        Frames([149], "--from", "4.99", "--to", "60", "--interval", "1");
        Frames([0, 17, 34, 50, 67, 83, 100, 116, 133, 149]); // Ten by default, each on or just after an even step.
        Run(1, "frames", id, "--from", "5");

        const string dialog = "Reelback 2026-12-24 11.00.00.000";
        Fixtures.Generate(media, "-f", "lavfi", "-i", "color=c=0x202020:s=640x360:r=30:d=5", "-f", "lavfi", "-i", "color=c=white:s=100x60:r=30:d=5",
            "-filter_complex", "[0][1]overlay=200:150:enable='gte(n,60)*lt(n,120)'", "-c:v", "libx264", "-y", Path.Combine(folder, dialog + ".mp4"), "-f", "null");
        var changes = Run(0, "frames", dialog + ".mp4", "--scene").GetProperty("frames").EnumerateArray()
            .Select(f => f.GetProperty("seconds").GetDouble());
        Check(changes.SequenceEqual([0, 2, 4]), "missed a small dialog opening or closing");
        Run(1, "export", dialog, "--format", "m4a");
        Run(1, "export", dialog, "--burn");
        Console.WriteLine("PASS: frame times match their pictures, UTF-8 clip names and small on-screen changes");

        void Range(string file, int first, int count, string crop = "null")
        {
            int[] shown = Shown(file, crop);
            Check(shown.Length == count && shown.Select((y, i) => Math.Abs(y - Luma(first + i))).Max() <= 4,
                $"wrong frames in {Path.GetFileName(file)}: {string.Join(' ', shown)}");
        }
        var trim = Run(0, "trim", id + ".mp4", "1.5", "2.5", "--name", "Save button: naïve fix.mp4");
        string cut = trim.GetProperty("video").GetString()!;
        Range(cut, 45, 30);
        var info = media.Describe(cut, default);
        Check(Path.GetDirectoryName(cut) == folder && cut.EndsWith(" - Save button_ naïve fix.mp4.mp4") && trim.GetProperty("seconds").GetDouble() == 1
            && trim.GetProperty("transcript").ValueKind == JsonValueKind.Null && info.Native && info.Tracks.SequenceEqual(["Mix", "Microphone", "Discord"])
            && media.Waveform(cut, 0, default).Max() == 0 && media.Waveform(cut, 1, default).Max() > 10, "trim lost its name or tracks");
        // There is no speech model here, so listening to the microphone's tone would fail.
        apply(settings with { Transcribe = true, SkipTracks = ["microphone"] });
        trim = Run(0, "trim", Path.GetFileName(cut), "0", "0.5");
        Range(trim.GetProperty("video").GetString()!, 45, 15);
        Check(File.ReadAllText(trim.GetProperty("transcript").GetString()!) == "No speech detected.\n", "trim ignored the transcript setting");
        Check(Run(0, "trim", dialog, "1", "9").GetProperty("transcript").ValueKind == JsonValueKind.Null, "silent clip needs no transcript");
        Run(1, "trim", id, "1", "2", "--name", "...");
        apply(settings with { Transcribe = true, SkipTracks = ["Microphone", "Discord"] });
        Check(Run(0, "trim", Path.GetFileName(cut), "0", "0.5").GetProperty("transcript").ValueKind == JsonValueKind.Null, "transcribed a track the user left out");
        // Listening again would lose the user's corrections, and fail without a model.
        Check(File.ReadAllText(Run(0, "trim", id, "2", "4").GetProperty("transcript").GetString()!) == "[00:00.000 - 00:01.000] Frame captions\n",
            "trim lost the saved transcript");
        apply(settings);

        JsonElement Export(params string[] options)
        {
            var reply = Run(0, ["export", id, .. options]);
            string file = reply.GetProperty("file").GetString()!;
            Check(Path.GetDirectoryName(file) == exports && new FileInfo(file).Length == reply.GetProperty("bytes").GetInt64(), "wrong export");
            return reply;
        }
        string copy = Export("--format", "mp4").GetProperty("file").GetString()!;
        Check(File.ReadAllBytes(copy).SequenceEqual(original), "a plain MP4 copy was converted");
        foreach (string format in new[] { "mov", "mkv", "discord" })
        {
            var reply = Export("--format", format, "--from", "1", "--to", "3");
            string file = reply.GetProperty("file").GetString()!;
            Range(file, 30, 60);
            Check(Math.Abs(reply.GetProperty("seconds").GetDouble() - 2) < .03 && media.Describe(file, default).Tracks.Length == (format == "discord" ? 1 : 3),
                "wrong length or tracks in " + format);
        }
        Check(Math.Abs(Export("--format", "m4a", "--from", "4").GetProperty("seconds").GetDouble() - 1) < .03, "wrong audio range");
        Run(1, "export", id, "--format", "m4a", "--burn");
        // The caption ends 3 seconds into the clip, so 1 second into this copy.
        var burned = Export("--burn", "--from", "2", "--to", "4");
        string captioned = burned.GetProperty("file").GetString()!;
        Check(captioned.EndsWith(" - Discord (2).mp4") && burned.GetProperty("bytes").GetInt64() <= Media.DiscordLimit
            && media.Describe(captioned, default).Burned, "not a captioned Discord copy");
        Range(captioned, 60, 60, "crop=iw:20:0:0");
        // Text has contrast. These pictures are otherwise a single shade.
        int[] contrast = [.. Fixtures.Generate(media, "-i", captioned, "-vf", "crop=160:40:80:130,format=yuv420p,extractplanes=y",
            "-fps_mode", "passthrough", "-f", "rawvideo").Chunk(160 * 40).Select(picture => picture.Max() - picture.Min())];
        Check(contrast[..30].Min() > 100 && contrast[30..].Max() < 20, "captions missed the range: " + string.Join(' ', contrast));
        Console.WriteLine("PASS: exact trims and exports, separate tracks, shifted captions and transcripts");

        // Only the mix has a tone. The silent isolated track needs no model.
        // The saved word falls 0.8 to 1.2 seconds into the requested range.
        var reaction = Clip.New(folder, DateTime.Now, "Reaction");
        Fixtures.Generate(media, "-i", video, "-map", "0:v", "-map", "0:a:1", "-map", "0:a:2", "-c", "copy",
            "-metadata:s:a:0", "handler_name=Mix", reaction.Video, "-f", "null");
        reaction.WriteTranscript(root, [new Cue(1000, 3500, "Damn, go!")
            { Timing = [new(0, 4, 2300, 2700), new(6, 2, 2900, 3300)] }]);
        apply(settings with { CensorSwearing = true });
        var audio = Run(0, "export", reaction.Id, "--format", "m4a", "--from", "1.5", "--to", "3.5");
        apply(settings with { CensorSwearing = true, Transcribe = true });
        var clean = Run(0, "trim", reaction.Id, "1.5", "3.5");
        foreach (var file in new[] { audio.GetProperty("file"), clean.GetProperty("video") })
        {
            var peaks = media.Waveform(file.GetString()!, 0, default);
            Check(peaks[60] > 10 && peaks[200] == 0 && peaks[320] > 10, "wrong mute interval in " + file);
        }
        Check(File.ReadAllText(clean.GetProperty("transcript").GetString()!) == "[00:00.000 - 00:02.000] ****, go!\n"
            && reaction.Transcript().Contains("Damn"), "trim did not censor just the copy");
        apply(settings);

        string outside = Path.Combine(root, "Reelback 2026-12-24 12.00.00.000.mp4");
        File.Copy(video, outside);
        string[] refused = ["../" + Path.GetFileName(outside), outside, video, "Exports/" + Path.GetFileName(copy), "settings.json", "missing"];
        foreach (string name in refused)
            foreach (string[] command in new string[][] { ["frames", name], ["trim", name, "1", "2"], ["export", name] }) Run(1, command);
        if (!OperatingSystem.IsWindows()) // Creating a link there needs extra rights.
        {
            File.CreateSymbolicLink(Path.Combine(folder, Path.GetFileName(outside)), outside);
            Run(1, "frames", Path.GetFileName(outside));
            string elsewhere = Directory.CreateDirectory(Path.Combine(root, "elsewhere")).FullName;
            Directory.Move(exports, exports + " kept");
            Directory.CreateSymbolicLink(exports, elsewhere);
            Run(1, "frames", id);
            Run(1, "export", id);
            Check(!Directory.EnumerateFileSystemEntries(elsewhere).Any(), "followed a linked Exports folder");
            Directory.Delete(exports);
            Directory.Move(exports + " kept", exports);
        }
        app.Suspend(true);
        Run(1, "export", id);
        app.Suspend(false);
        foreach (byte[] request in new byte[][] { [255, 255, 255, 127], [2, 0, 0, 0, (byte)'[', 255], [6, 0, 0, 0, .. "[null]"u8] })
        {
            using var pipe = new NamedPipeClientStream(".", ControlRequest.Endpoint(Path.GetDirectoryName(cli)!), PipeDirection.InOut, ControlRequest.Options);
            pipe.Connect(3000);
            pipe.Write(request);
            string? reply = new StreamReader(pipe).ReadLine();
            Check(reply == null ? request[3] != 0 : reply.Contains("Invalid Rewind Cat command."), "accepted a malformed request");
        }

        const string large = "Reelback 2026-12-24 13.00.00.000";
        Fixtures.Generate(media, "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=30:d=60", "-c:v", "libx264", "-preset", "ultrafast",
            "-y", Path.Combine(folder, large + ".mp4"), "-f", "null");
        bool Exporting() => Run(0, "status").GetProperty("exporting").GetBoolean();
        string[] before = Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories);
        foreach (string[] command in new string[][] { ["frames", large, "--interval", "0.25"], ["trim", large, "0", "60"], ["export", large, "--format", "discord"] })
        {
            using var abandoned = Process.Start(new ProcessStartInfo(cli, command) { UseShellExecute = false })!;
            try
            {
                Check(SpinWait.SpinUntil(Exporting, 3000), command[0] + " never started");
                Run(1, "frames", id);
                Run(0, "pause");
            }
            finally
            {
                abandoned.Kill();
                abandoned.WaitForExit();
            }
            Check(SpinWait.SpinUntil(() => !Exporting(), 3000) && !app.Busy, "client disconnect left a conversion running");
            Check(Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories).SequenceEqual(before)
                && !Directory.EnumerateDirectories(Path.Combine(root, "work"), "job-*").Any(), $"cancelled {command[0]} left files behind");
        }
        Run(1, "frames", large, "--interval", "0.1");
        Check(File.ReadAllBytes(video).SequenceEqual(original) && File.ReadAllText(text).Contains("Frame captions"), "changed the original");
        Console.WriteLine("PASS: clip names stay in the save folder, malformed requests, one job at a time and clean cancellation");
    }
}
