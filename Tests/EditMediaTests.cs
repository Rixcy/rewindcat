using System.Diagnostics;
using System.Text.Json;

namespace Reelback;

internal static class EditMediaTests
{
    public static void Run(Media media, string root)
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new Exception(message);
        }
        static void Reject<T>(Action action) where T : Exception
        {
            try { action(); }
            catch (T) { return; }
            throw new Exception($"Expected {typeof(T).Name} from invalid edit");
        }
        byte[] Fixture(params string[] args)
        {
            var info = new ProcessStartInfo(media.FFmpeg) { UseShellExecute = false, RedirectStandardOutput = true };
            foreach (string arg in new[] { "-v", "error", "-nostdin", "-cpucount", "4" }.Concat(args)) info.ArgumentList.Add(arg);
            using var child = Process.Start(info)!;
            using var result = new MemoryStream();
            child.StandardOutput.BaseStream.CopyTo(result);
            child.WaitForExit();
            Check(child.ExitCode == 0, "Edit fixture conversion failed.");
            return result.ToArray();
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        using var files = new Media.Job(root);
        // Frame n has luma 20+n. The default track is silent; only track 1
        // has a sine wave (peak 1/8). This makes leaks and timing measurable.
        string source = Path.Combine(files.Path, "count [1], it's mine.mp4");
        Fixture("-f", "lavfi", "-i", "color=s=160x90:r=60:d=3,format=yuv420p,geq=lum='20+N':cb=128:cr=128",
            "-f", "lavfi", "-i", "anullsrc=cl=mono:r=48000:d=3", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=3",
            "-map", "0:v", "-map", "1:a", "-map", "2:a", "-c:v", "libx264", "-crf", "4", "-threads:v", "2", "-c:a", "aac",
            "-metadata:s:a:0", "handler_name=Mix", "-metadata:s:a:1", "handler_name=Microphone", source);
        var info = media.Describe(source, token);
        Check(info is { Duration: 3, Video: { Width: 160, Height: 90, Fps: 60 }, Native: true, Burned: false }
            && info.Tracks.SequenceEqual(["Mix", "Microphone"]), "editor probe lost stream metadata");
        Check(media.Thumbnail(source, 1.25, token) is [255, 216, .., 255, 217], "not a JPEG thumbnail");
        Check(media.Waveform(source, 0, token) is { Length: 600 } silence && silence.Max() == 0
            && media.Waveform(source, 1, token).Max() > 20, "waveform used the wrong track");
        using (var preview = media.Begin())
        {
            string proxy = media.Proxy(preview, source, 1, _ => { }, token);
            Check(media.Describe(proxy, token) is { Video: null, Native: true, Tracks.Length: 1 }
                && media.Waveform(proxy, 0, token)[100] is >= 25 and <= 39, "isolated audio preview lost the selected stream or gain");
        }
        using (var preview = media.Begin())
        {
            string proxy = media.Proxy(preview, source, null, _ => { }, token);
            Check(media.Describe(proxy, token) is { Video.Fps: 60, Native: true, Tracks.Length: 1 }
                && media.Waveform(proxy, 0, token).Max() == 0, "video preview leaked another track");
        }

        var preset = new EditPreset("mp4", null, null, "high", null);
        EditResult Render(Media.Job job, CutSegment[] video, CutSegment[] audio, EditPreset settings)
        {
            var progress = new List<double>();
            var result = media.Render(job, video, audio, settings, false, false, false, progress.Add, token).GetAwaiter().GetResult();
            Check(progress is [0, .., 1] && progress.SequenceEqual(progress.Order()), "invalid export progress");
            return result;
        }
        using (var job = media.Begin())
        {
            var result = Render(job, [new(source, 100d / 60, 131d / 60, 0, 0, 1), new(source, 7d / 60, 20d / 60, 31d / 60),
                new(source, 131d / 60, 3, 44d / 60, 2, 1)], [new(source, .5, .8, .2, 1, 1), new(source, 0, 3, 1.4, .5, 1)], preset);
            var edited = media.Describe(result.File, token);
            Check(result is { Height: 90, Fps: 60, Cues: null } && edited.Tracks.Length == 1 && Math.Abs(edited.Duration - 1.55) < .001,
                "the mix outlasted the picture or leaked unused tracks");
            var luma = Fixture("-i", result.File, "-vf", "scale=1:1,format=yuv420p,extractplanes=y", "-f", "rawvideo", "pipe:1");
            int[] frames = [.. Enumerable.Range(100, 31), .. Enumerable.Range(7, 13), .. Enumerable.Range(131, 49)];
            Check(luma.Length == frames.Length && frames.Select((n, i) => Math.Abs(luma[i] - 20 - n)).Max() <= 1,
                "wrong frames or cut order");
            var peaks = media.Waveform(result.File, 0, token);
            Check(peaks[20] == 0 && peaks[60] is >= 25 and <= 39 && peaks[120] == 0 && peaks[200] is >= 55 and <= 73,
                "mute, overlay timing, gaps or gain changed");
        }
        // Columns get brighter by 1 every 8 pixels, so luma gives the position
        // in the source. Every other row pair is 30 darker, which a blur removes.
        string ramp = Path.Combine(files.Path, "ramp.mkv");
        Fixture("-f", "lavfi", "-i", "color=s=1280x720:r=60:d=1,format=yuv420p,geq=lum='50+floor(X/8)-30*mod(floor(Y/2),2)':cb=128:cr=128",
            "-c:v", "libx264", "-preset", "ultrafast", "-qp", "0", ramp);
        (byte[][] Frames, int Width, int Height) Pixels(string file)
        {
            var size = media.Describe(file, token).Video!;
            return (Fixture("-i", file, "-vf", "format=yuv420p,extractplanes=y", "-f", "rawvideo", "pipe:1").Chunk(size.Width * size.Height).ToArray(), size.Width, size.Height);
        }
        // The rows' contrast at a column, and their average.
        static (int Contrast, double Mean) Rows((byte[][] Frames, int Width, int Height) movie, int frame, int x, int y)
        {
            var column = Enumerable.Range(y, 16).Select(row => (int)movie.Frames[frame][row * movie.Width + x]).ToArray();
            return (column.Max() - column.Min(), column.Average());
        }
        var portrait = new Region(.5, 0, .31640625, 1); // 405 x 720 from x=640
        using (var job = media.Begin())
        {
            var result = Render(job, [new(ramp, 0, .2, 0, Crop: portrait)], [], preset);
            var movie = Pixels(result.File);
            Check(result.Height == 406 && movie is { Width: 406, Height: 720 }, "a vertical crop was resampled or lost its shape");
            foreach (int x in new[] { 2, 200, 402 })
                Check(Math.Abs(Rows(movie, 0, x, 300).Mean - (35 + (640 + x) / 8)) <= 2, "the crop shows the wrong part of the picture");
        }
        foreach (var (crop, height, width, tall) in new (Region, int?, int, int)[] {
            (portrait, 1080, 1080, 1920), (portrait, 720, 720, 1280), (new(.21875, 0, .5625, 1), 480, 480, 480),
            (new(.1, .2, .35, .777), 720, 720, 900),
            (new(.1, 0, .31640625, .9735), null, 406, 700) }) // Sides that don't divide evenly.
        {
            using var job = media.Begin();
            // The second clip has another shape, so it still gets bars.
            var wide = new Region(0, .4, 1, .2);
            var result = Render(job, [new(ramp, 0, .1, 0, Crop: crop), new(ramp, 0, .1, .1, Crop: wide)], [], preset with { Height = height });
            var movie = Pixels(result.File);
            Check((movie.Width, movie.Height) == (width, tall), $"wrong {width}x{tall} crop size {movie.Width}x{movie.Height}");
            int[] edges = [0, movie.Width - 1, (tall - 1) * width, tall * width - 1];
            Check(edges.All(i => movie.Frames[0][i] > 30) && movie.Frames[^1][width / 2] < 20, "a crop has black edges or the next clip lost its bars");
        }
        using (var job = media.Begin())
        {
            // Box: x 320-640, y 180-360, from source frame 18 up to frame 30.
            // The cut starts at frame 6 and is 30 fps, so output frames 6 to 11.
            var blur = new Blur(.25, .25, .25, .25, .3, .5);
            var cut = new CutSegment(ramp, .1, .7, 0, Blurs: [blur]);
            var movie = Pixels(Render(job, [cut], [], preset with { Fps = 30 }).File);
            Check(movie.Frames.Length == 18 && movie is { Width: 1280, Height: 720 }, "blur changed the picture size or length");
            for (int frame = 0; frame < 18; frame++)
            {
                bool active = frame is >= 6 and < 12;
                foreach (var (x, y) in new[] { (322, 182), (480, 260), (637, 342) })
                    Check(Rows(movie, frame, x, y).Contrast is var c && (active ? c <= 6 : c >= 24), $"blur is wrong inside its box on frame {frame}: {c}");
                foreach (var (x, y) in new[] { (317, 260), (643, 260), (480, 162), (480, 362), (20, 20), (1260, 690) })
                    Check(Rows(movie, frame, x, y).Contrast >= 24, $"blur leaked outside its box on frame {frame}");
            }
        }
        using (var job = media.Begin())
        {
            // The same box in a vertical crop that starts at x=400 and doubles the size.
            // It covers source x 400-640, so output x 0-640 and y 480-960.
            var crop = portrait with { X = .3125 };
            var movie = Pixels(Render(job, [new(ramp, 0, .1, 0, Crop: crop, Blurs: [new(.25, .25, .25, .25, 0, .1), new(.9, 0, .1, .1, 0, .1)])],
                [], preset with { Height = 1080 }).File);
            foreach (var (x, y, inside) in new[] { (2, 700, true), (630, 484, true), (630, 940, true), (650, 700, false), (300, 456, false), (300, 968, false) })
                Check(Rows(movie, 2, x, y).Contrast is var c && (inside ? c <= 6 : c >= 20), $"blur moved in the crop at {x},{y}: {c}");
        }
        using (var job = media.Begin())
        {
            // This crop starts at x=129 but has to move to 130, and is 5.6 times as big in the
            // export. The box starts at x=160, so its first column lands at 169, not 174.
            var movie = Pixels(Render(job, [new(ramp, 0, .1, 0, Crop: new(129 / 1280d, 0, .1, .2), Blurs: [new(.125, 0, .05, 1, 0, .1)])],
                [], preset with { Height = 720 }).File);
            Check(Rows(movie, 2, 171, 300).Contrast <= 6 && Rows(movie, 2, 150, 300).Contrast >= 20, "a tight crop left the edge of a blur readable");
        }
        using (var job = media.Begin())
        {
            string large = Path.Combine(files.Path, "large.mkv");
            Fixture("-f", "lavfi", "-i", "testsrc2=size=640x360:r=30:d=9", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "16", large);
            var result = Render(job, [new(large, 0, 9, 0)], [], preset with { Height = 720, MaxMegabytes = 1 });
            Check(new FileInfo(large).Length > 1_000_000 && new FileInfo(result.File).Length is > 0 and <= 1_000_000
                && result.Height == 360 && media.Describe(result.File, token).Tracks.Length == 0, "decimal MB limit or silent export");
        }
        using (var job = media.Begin())
        {
            var result = Render(job, [], [new(source, 1, 1.5, .6, 1, 1)], preset with { Format = "m4a" });
            var peaks = media.Waveform(result.File, 0, token);
            Check(media.Describe(result.File, token).Video == null && peaks.Length == 220 && peaks[25] == 0 && peaks[150] > 20,
                "audio-only timeline or leading gap");
        }

        // Both tracks carry the tone. The second occurrence is deliberately
        // earlier than an estimate based on its position in the line.
        string data = Path.Combine(files.Path, "data");
        var original = Clip.New(files.Path, DateTime.Now, "Match");
        Fixture("-i", source, "-map", "0:v", "-map", "0:a:1", "-map", "0:a:1", "-c", "copy", "-metadata:s:a:0", "handler_name=Mix", original.Video);
        var cue = new Cue(0, 3000, "Damn, damn! Go!", "Microphone")
            { Timing = [new(0, 4, 100, 480), new(6, 4, 630, 930), new(12, 2, 1950, 2500)] };
        original.WriteTranscript(data, [cue]);
        new Preferences(data, root).Write(new(files.Path, "Ctrl+Shift+9", Enabled: false) { CensorSwearing = true });
        var desktop = new Desktop(root);
        using (var app = new Controller(desktop, data, media))
        {
            void Send(object message) => app.Command(JsonSerializer.Serialize(message)).GetAwaiter().GetResult();
            Send(new { type = "ready" });
            Send(new { type = "censor", id = original.Id, revision = original.Revision(original.Transcript()), words = new[] { new { line = 0, offset = 6 } } });
            Check(!desktop.Alert && !app.Busy, "censored copy failed: " + desktop.Warning);
            var copy = new Clip(files.Path, Clip.List(files.Path).Single(c => c.Id != original.Id).Id);
            Check(copy.Cues() is [{ Text: "Damn, ****! Go!", Speaker: "Microphone" }] && original.Cues()!.Single() == cue
                && media.Describe(copy.Video, token).Tracks.SequenceEqual(["Mix", "Microphone"]), "edited the wrong occurrence or lost a track");
            foreach (int stream in new[] { 0, 1 })
            {
                var peaks = media.Waveform(copy.Video, stream, token);
                Check(peaks[55] > 20 && peaks[150] == 0 && peaks[300] > 20 && media.Waveform(original.Video, stream, token)[150] > 20,
                    "one-off censor changed the original, muted other words or leaked a stream");
            }
            Send(new { type = "export", id = original.Id, format = "discord", burn = false, skip = new[] { "Microphone" } });
            Check(!desktop.Alert, "automatic export failed: " + desktop.Warning);
            var shared = media.Waveform(Directory.GetFiles(Path.Combine(files.Path, "Exports"), "*.mp4").Single(), 0, token);
            Check(shared[55] == 0 && shared[150] == 0 && shared[300] > 20, "small Discord export bypassed automatic muting");
        }
        using (var job = media.Begin())
        {
            var part = new CutSegment(original.Video, .5, 2.5, .3) { Cues = [cue] };
            var result = media.Render(job, [], [part], preset with { Format = "m4a" }, true, false, true, _ => { }, token).GetAwaiter().GetResult();
            var peaks = media.Waveform(result.File, 0, token);
            Check(result.Cues is [{ Text: "****, ****! Go!" }] && peaks[70] > 20 && peaks[110] == 0 && peaks[165] > 20,
                "audio-only cut lost masking or muted in source time instead of timeline time");
        }

        using var invalid = media.Begin();
        var clip = new CutSegment(source, 0, 1, 0);
        foreach (var bad in new[] { clip with { Start = double.NaN }, clip with { End = 4 }, clip with { At = 1 },
            clip with { Gain = 2.1 }, clip with { Stream = 2 }, clip with { End = 1201 } })
            Reject<ArgumentException>(() => Render(invalid, [bad], [], preset));
        foreach (var bad in new[] { preset with { Format = "../out" }, preset with { Quality = "other" }, preset with { Height = 1 },
            preset with { Fps = 90 }, preset with { MaxMegabytes = double.NaN }, preset with { MaxMegabytes = 10001 } })
            Reject<ArgumentException>(() => Render(invalid, [clip], [], bad));
        Reject<ArgumentException>(() => Render(invalid, [clip], [.. Enumerable.Repeat(clip, 64)], preset));
        var box = new Blur(.1, .1, .2, .2, 0, 1);
        foreach (var bad in new Region[] { new(-.01, 0, .5, .5), new(0, double.NaN, .5, .5), new(.6, 0, .5, 1), new(0, .6, 1, .5),
            new(0, 0, 0, 1), new(0, 0, 1, -.5), new(0, 0, double.PositiveInfinity, 1) })
        {
            Reject<ArgumentException>(() => Render(invalid, [clip with { Crop = bad }], [], preset));
            Reject<ArgumentException>(() => Render(invalid, [clip with { Blurs = [box with { X = bad.X, Y = bad.Y, Width = bad.Width, Height = bad.Height }] }], [], preset));
        }
        foreach (var bad in new[] { null!, box with { Start = -.1 }, box with { End = 1.1 }, box with { End = 0 }, box with { Start = .6, End = .5 }, box with { End = double.NaN } })
            Reject<ArgumentException>(() => Render(invalid, [clip with { Blurs = [bad] }], [], preset));
        Reject<ArgumentException>(() => Render(invalid, [clip with { Blurs = [.. Enumerable.Repeat(box, 17)] }], [], preset));
        Reject<ArgumentException>(() => Render(invalid, [clip], [clip with { Crop = new(0, 0, 1, 1) }], preset));
        Reject<OperationCanceledException>(() => media.Proxy(invalid, source, null, _ => { }, new CancellationToken(true)));
        string longFile = Path.Combine(files.Path, "over-two-hours.mp4");
        Fixture("-f", "lavfi", "-i", "color=s=32x32:r=1/7201", "-frames:v", "1", "-c:v", "libx264", longFile);
        Reject<IOException>(() => media.Describe(longFile, token));
        string playlist = Path.Combine(files.Path, "disguised.mp4");
        File.WriteAllText(playlist, "ffconcat version 1.0\nfile large.mkv\n");
        Reject<IOException>(() => media.Describe(playlist, token));
        Reject<IOException>(() => Render(invalid, [clip, new(playlist, 0, 1, 1)], [], preset));
        Check(!Directory.EnumerateFileSystemEntries(invalid.Path).Any(), "invalid edits left output behind");
        Console.WriteLine("PASS: vertical crops, timed blur boxes, frame-accurate cuts, isolated audio, gains, overlays, gaps, size and input limits");
    }
}
