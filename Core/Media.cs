using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Whisper.net;

namespace Reelback;

internal sealed partial class Media(string tools, string models, string work)
{
    public const long DiscordLimit = 10_000_000;
    private const string CaptionTag = "Captioned by Rewind Cat";
    public string FFmpeg => Path.Combine(tools, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
    private string Probe => Path.Combine(tools, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");

    private string SpeechModel => Path.Combine(models, "ggml-base.en-q5_1.bin");
    private string DetectorModel => Path.Combine(models, "ggml-silero-v6.2.0.bin");

    public void CleanInterruptedJobs()
    {
        Directory.CreateDirectory(work);
        foreach (var path in Directory.EnumerateDirectories(work, "job-*"))
            if (Guid.TryParseExact(Path.GetFileName(path)[4..], "N", out _)) Directory.Delete(path, true);
    }

    // Only an explicit save or conversion gets a work directory. FFmpeg's
    // two-pass stats, audio and subtitles live here, never beside a clip.
    public sealed class Job : IDisposable
    {
        public string Path { get; }
        public Job(string root)
        {
            Path = System.IO.Path.Combine(root, $"job-{Guid.NewGuid():N}");
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(Path);
            else Directory.CreateDirectory(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        public void Dispose() => Directory.Delete(Path, true);
    }

    public Job Begin() => new(work);

    // Both lists are input options, not process-wide options. In particular,
    // allowing the file protocol alone would still let playlists open files.
    // Keep MOV's external data references off (the demuxer's default).
    private static string[] LocalInput(string path, string? format = null) =>
        ["-protocol_whitelist", "file", "-max_streams", "32", "-max_pixels", Number(MaxPixels), "-threads", "1",
            format == null ? "-format_whitelist" : "-f",
            format ?? "mov,matroska,avi,asf,flv,mpeg,mpegts,mp3,wav,aac,flac,ogg,aiff,ac3", "-i", path];

    private byte[] Run(string tool, string directory, string[] args, CancellationToken token,
        Action<Stream>? input = null, Action<Stream>? output = null, Action<double>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(tool)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory,
            RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = input != null,
        };
        info.Environment.Remove("FFREPORT");
        foreach (string arg in new[] { "-v", "error", "-max_alloc", "134217728", "-cpucount", "4" }) info.ArgumentList.Add(arg);
        if (tool == FFmpeg)
            foreach (string arg in new[] { "-nostdin", "-filter_threads", "1" }) info.ArgumentList.Add(arg);
        if (progress != null)
            foreach (string arg in new[] { "-nostats", "-progress", "pipe:1", "-stats_period", "0.2" }) info.ArgumentList.Add(arg);
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("Could not start the video converter.");
        void Stop()
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { } // Exited between the check and Kill.
        }
        using var stop = token.Register(Stop);
        var error = ReadError(process.StandardError);
        // Encoders can report progress while we are feeding their input.
        async Task Report()
        {
            try
            {
                while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
                    if (line.StartsWith("out_time_us=", StringComparison.Ordinal)
                        && long.TryParse(line.AsSpan(12), CultureInfo.InvariantCulture, out long us))
                        progress!(Math.Max(0, us / 1e6));
            }
            catch { Stop(); throw; }
        }
        var reporting = progress == null ? null : Report();
        using var data = new MemoryStream();
        try
        {
            if (input != null)
            {
                using var pipe = process.StandardInput.BaseStream;
                input(pipe);
            }
            if (reporting != null) reporting.GetAwaiter().GetResult();
            else if (output != null) output(process.StandardOutput.BaseStream);
            else
            {
                byte[] buffer = new byte[32768];
                int count;
                while ((count = process.StandardOutput.BaseStream.Read(buffer)) != 0)
                {
                    if (data.Length + count > 8 * 1024 * 1024) throw new IOException("The media response was too large.");
                    data.Write(buffer, 0, count);
                }
            }
        }
        catch { Stop(); token.ThrowIfCancellationRequested(); throw; }
        finally { process.WaitForExit(); }
        string message = error.GetAwaiter().GetResult();
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0) throw new IOException("Conversion failed. " + message);
        return data.ToArray();
    }

    // A damaged file can produce a message per packet. Drain the pipe but
    // retain just the first diagnostic, even if a line is very long.
    private static async Task<string> ReadError(StreamReader reader)
    {
        var buffer = new char[1024];
        int count = await reader.ReadBlockAsync(buffer).ConfigureAwait(false);
        string message = new string(buffer, 0, count).Split('\n')[0].Trim();
        while (await reader.ReadAsync(buffer).ConfigureAwait(false) > 0) { }
        return message;
    }

    public string Mux(Job job, Replay replay, bool separateTracks, CancellationToken token)
    {
        string video = Path.Combine(job.Path, "replay.mp4");
        List<string> args = ["-fflags", "+genpts", "-r", "30", "-protocol_whitelist", "pipe", "-f", "h264", "-i", "pipe:0"];
        List<string> map = ["-map", "0:v:0"];
        int count = replay.Tracks.Length;
        int streams = separateTracks && count > 1 ? count + 1 : Math.Min(1, count);
        var samples = streams == 0 ? [] : new short[replay.StereoSamples];
        for (int i = 0; i < streams; i++)
        {
            token.ThrowIfCancellationRequested();
            string name = i > 0 ? replay.Tracks[i - 1].Name : count == 1 ? replay.Tracks[0].Name : "Mix";
            string file = $"track-{i}.pcm";
            replay.Mix(samples, i == 0 ? null : i - 1);
            File.WriteAllBytes(Path.Combine(job.Path, file), MemoryMarshal.AsBytes(samples.AsSpan()));
            args.AddRange(["-ar", "48000", "-ac", "2", .. LocalInput(file, "s16le")]);
            map.AddRange(["-map", $"{i + 1}:a:0", $"-metadata:s:a:{i}", "handler_name=" + name,
                $"-disposition:a:{i}", i == 0 ? "default" : "0"]);
        }
        var frames = replay.Video;
        if (!replay.SpansWindows) map.AddRange(["-c:v", "copy"]);
        else
        {
            // Each encoder starts with its own H.264 headers and dimensions.
            // Fit them on one canvas and hold the preceding picture through
            // startup gaps. PTS survives filter resets on resolution changes.
            using (var filter = File.CreateText(Path.Combine(job.Path, "windows.txt")))
            {
                filter.Write("scale=1920:1080:force_original_aspect_ratio=decrease:force_divisible_by=2," +
                    "pad=1920:1080:(ow-iw)/2:(oh-ih)/2,setsar=1,settb=1/30,setpts='PTS");
                for (int i = 1; i < frames.Length; i++)
                {
                    long gap = frames[i].Position - frames[i - 1].Position - 1;
                    if (gap > 0) filter.Write($"+{gap}*gte(PTS,{i})");
                }
                filter.Write("'");
            }
            map.AddRange(["-/filter:v", "windows.txt", "-fps_mode:v", "passthrough", "-enc_time_base:v", "1:30",
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p", "-bf", "0",
                "-bsf:v", "setts=duration=1/(30*TB)"]);
        }
        Run(FFmpeg, job.Path, [.. args, .. map, "-c:a", "aac", "-b:a", "160k", "-movflags", "+faststart", video], token, pipe =>
        {
            foreach (var packet in replay.Video) pipe.Write(packet.Frame);
        });
        return video;
    }

    public (string Image, double Seconds, bool Audio, bool Burned, string[] Tracks) Poster(string video, CancellationToken token)
    {
        var info = Describe(video, token);
        if (info.Video == null) throw new IOException("There is no video in this clip.");
        var jpeg = Run(FFmpeg, work, [.. LocalInput(video, "mov"), "-map", $"0:{info.Video.Index}", "-frames:v", "1", "-vf", "scale=256:-2",
            "-an", "-c:v", "mjpeg", "-q:v", "4", "-f", "image2pipe", "pipe:1"], token);
        return (Convert.ToBase64String(jpeg), info.Duration, info.Tracks.Length != 0, info.Burned, info.Tracks);
    }

    public async Task<List<Cue>> Transcribe(string video, string[] skip, CancellationToken token, ClipRange? range = null)
    {
        var info = Describe(video, token);
        if (info.Tracks.Length == 0) return [];
        var voices = info.Voices(skip);
        if (voices.Length == 0) throw new ArgumentException("Choose at least one audio track to transcribe.");
        var tracks = new List<(string?, IReadOnlyList<Cue>)>();
        foreach (var (stream, speaker) in voices)
            tracks.Add((speaker, await Transcribe(video, stream, range?.Length ?? info.Duration, _ => { }, token, range?.From ?? 0).ConfigureAwait(false)));
        return Cue.Merge(tracks);
    }

    private async Task<List<Cue>> Transcribe(string video, int stream, double seconds, Action<double> progress, CancellationToken token,
        double start = 0)
    {
        // Decode at most 7.68 MB of mono audio at a time. Use the edited
        // clock for every window, including silent ones, not the last cue.
        const int window = 120;
        var cues = new List<Cue>();
        for (int from = 0; from < seconds; from += window)
        {
            byte[] audio = Run(FFmpeg, work, ["-ss", Number(start + from), "-vn", .. LocalInput(video, "mov"), "-map", $"0:a:{stream}",
                "-ar", "16000", "-ac", "1", "-t", Number(Math.Min(seconds - from, window)), "-f", "f32le", "pipe:1"], token);
            float[] samples = MemoryMarshal.Cast<byte, float>(audio).ToArray();
            if (samples.Any(x => Math.Abs(x) > .002f))
                await Recognize(samples, from * 1000, cues, token).ConfigureAwait(false);
            progress(Math.Min(1, (from + window) / seconds));
        }
        return cues;
    }

    private async Task Recognize(float[] samples, int fromMs, List<Cue> cues, CancellationToken token)
    {
        // Whisper can attach a line to the start of a long silence. Detect
        // speech locally first, then map each run back onto the clip's clock.
        IReadOnlyList<VadSegmentData> speech;
        using (var vad = WhisperVadFactory.FromPath(DetectorModel))
        using (var detector = vad.CreateBuilder().WithThreads(1).WithUseGpu(false)
            .WithMinSilenceDuration(TimeSpan.FromSeconds(1.5)).WithSpeechPadding(TimeSpan.FromMilliseconds(200)).Build())
            speech = detector.DetectSpeech(samples);
        if (speech.Count == 0) return;

        using var factory = WhisperFactory.FromPath(SpeechModel);
        using var recognizer = factory.CreateBuilder().WithLanguage("en").WithNoContext()
            .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 1, 4))
            .WithTokenTimestamps().WithMaxSegmentLength(64).SplitOnWord().Build();
        const int samplesPerMs = 16;
        foreach (var run in speech)
        {
            int offset = (int)run.Start.TotalMilliseconds;
            int limit = Math.Min(samples.Length / samplesPerMs, (int)run.End.TotalMilliseconds);
            if (limit <= offset) continue;
            var slice = samples.AsMemory(offset * samplesPerMs, (limit - offset) * samplesPerMs);
            await foreach (var segment in recognizer.ProcessAsync(slice, token).ConfigureAwait(false))
            {
                int start = offset + (int)segment.Start.TotalMilliseconds;
                int end = Math.Min(limit, offset + (int)segment.End.TotalMilliseconds);
                string text = segment.Text.ReplaceLineEndings(" ").Trim();
                if (text is "" or "[BLANK_AUDIO]" || end <= start) continue;
                var cue = new Cue(fromMs + start, fromMs + end, text);
                cues.Add(cue with { Timing = Censor.Words(cue, segment.Tokens, fromMs + offset) });
            }
        }
    }

    public ISpeech Listen(string[] phrases) => new LiveSpeech(DetectorModel, SpeechModel, phrases);

    // Keep the models open between phrases. Reading Whisper from disk each
    // time would delay the save. It loads after the first spoken phrase.
    private sealed class LiveSpeech : ISpeech
    {
        private const int SamplesPerMs = VoiceFeed.Rate / 1000;
        private readonly WhisperVadFactory vad;
        private readonly WhisperVadProcessor detector;
        private readonly string model, prompt;
        private WhisperFactory? whisper;
        private WhisperProcessor? recognizer;

        public LiveSpeech(string detectorModel, string speechModel, string[] phrases)
        {
            model = speechModel;
            // Hint at spellings, not entire commands. Prompting with “clip that”
            // can make Whisper repeat it when someone says “skip that”.
            prompt = string.Join(", ", phrases.SelectMany(p => VoicePhrase.Normalize(p).Split(' ')).Distinct()) + ".";
            vad = WhisperVadFactory.FromPath(detectorModel);
            detector = vad.CreateBuilder().WithThreads(1).WithUseGpu(false).Build();
        }

        public (int Start, int End)? Detect(float[] window)
        {
            var speech = detector.DetectSpeech(window);
            if (speech.Count == 0) return null;
            return ((int)(speech[0].Start.TotalMilliseconds * SamplesPerMs),
                Math.Min(window.Length, (int)(speech[^1].End.TotalMilliseconds * SamplesPerMs)));
        }

        public async Task<string> Transcribe(float[] slice, CancellationToken token)
        {
            whisper ??= WhisperFactory.FromPath(model);
            // A slice needs a third of the usual 30-second context (512 of
            // 1500), one segment and no slow retries.
            recognizer ??= whisper.CreateBuilder().WithLanguage("en").WithNoContext().WithPrompt(prompt)
                .WithAudioContextSize(512).WithSingleSegment().WithMaxTokensPerSegment(32).WithTemperatureInc(0)
                .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 1, 4)).Build();
            // Whisper rejects input shorter than a second.
            var samples = new float[Math.Max(slice.Length, 2 * VoiceFeed.Rate)];
            slice.CopyTo(samples, 0);
            string text = "";
            try
            {
                await foreach (var segment in recognizer.ProcessAsync(samples, token).ConfigureAwait(false)) text += segment.Text;
            }
            finally { Array.Clear(samples); }
            return text;
        }

        // Pausing can cancel a phrase halfway. Wait for the native call to
        // return, or Whisper refuses to free the model.
        public async ValueTask DisposeAsync()
        {
            if (recognizer != null) await recognizer.DisposeAsync().ConfigureAwait(false);
            whisper?.Dispose();
            detector.Dispose();
            vad.Dispose();
        }
    }

    public async Task<(string File, Cue[] Cues)> CensorClip(Job job, string input, Cue[]? saved,
        CancellationToken token, ClipRange? range = null)
    {
        var speech = await Transcribe(input, [], token, range).ConfigureAwait(false);
        return FilterSwearing(job, input, speech, saved, token, 160, range?.From ?? 0);
    }

    // Keep corrections in the text. Also check the sound itself: a saved
    // transcript may omit a track or a line that is still audible.
    private (string File, Cue[] Cues) FilterSwearing(Job job, string input, IReadOnlyList<Cue> speech,
        Cue[]? saved, CancellationToken token, int kbps, double from = 0)
    {
        var (cues, muted) = Censor.Apply(saved == null ? speech : Censor.Align(saved, speech));
        if (saved != null) muted.AddRange(Censor.Apply(speech).Muted);
        // Captions start at the cut. Mute works on the source before Encode seeks.
        if (from > 0)
        {
            int shift = (int)Math.Round(from * 1000);
            muted = [.. muted.Select(w => w with { Start = w.Start + shift, End = w.End + shift })];
        }
        return (Mute(job, input, muted, token, kbps), cues);
    }

    // Silence every audio stream before any of the export fast paths can
    // copy it. A command file avoids command-line limits on longer edits.
    public string Mute(Job job, string input, IReadOnlyList<Word> words, CancellationToken token, int kbps = 160)
    {
        if (words.Count == 0) return input;
        using (var commands = File.CreateText(Path.Combine(job.Path, "mutes.txt")))
        {
            int end = -1;
            foreach (var word in words.OrderBy(w => w.Start))
            {
                if (word.Start > end)
                {
                    if (end >= 0) commands.WriteLine($"{Number(end / 1000d)} volume volume 1;");
                    commands.WriteLine($"{Number(word.Start / 1000d)} volume volume 0;");
                }
                end = Math.Max(end, word.End);
            }
            commands.WriteLine($"{Number(end / 1000d)} volume volume 1;");
        }
        string output = Path.Combine(job.Path, "muted" + Path.GetExtension(input));
        Run(FFmpeg, job.Path, [.. LocalInput(input, "mov"), "-map", "0:v:0?", "-map", "0:a?", "-c:v", "copy",
            "-af", "asendcmd=f=mutes.txt,volume=1", "-c:a", "aac", "-b:a", $"{kbps}k", "-movflags", "+faststart", output], token);
        return output;
    }

    private static string CaptionFilter(Job job, Cue[] captions, int width = 1, int height = 1)
    {
        if (captions.Length == 0) throw new IOException("No speech to caption. Turn off captions and export again.");
        File.WriteAllText(Path.Combine(job.Path, "captions.srt"), Cue.Subtitles(captions));
        // Font sizes follow the height. Keep lines as wide on a portrait picture.
        double size = Math.Min(1, (double)width / height);
        return $"subtitles=captions.srt:force_style='FontName=Arial,Fontsize={Number(16 * size)},Outline={Number(1.4 * size)},Shadow=0,MarginV=14'";
    }

    // A range is re-encoded to start and end on exact frames. Captions use the output's clock.
    public string Encode(Job job, string video, string format, Cue[]? captions, CancellationToken token, ClipRange? range = null)
    {
        string extension = format switch
        {
            "discord" or "mp4" => "mp4", "mov" or "mkv" or "m4a" => format,
            _ => throw new ArgumentException("Choose a video or audio format."),
        };
        string output = Path.Combine(job.Path, "export." + extension);
        if (captions == null && range == null && format == "mp4")
        {
            File.Copy(video, output);
            return output;
        }

        var info = Describe(video, token);
        string[] input = [.. range?.Seek ?? [], .. LocalInput(video, "mov"), "-map_metadata", "-1", "-sn"];
        var filters = new List<string>();
        if (info.Burned) captions = null;
        if (format != "m4a" && (info.Burned || captions != null))
            input = [.. input, "-metadata", "comment=" + CaptionTag];
        if (captions != null) filters.Add(CaptionFilter(job, captions));
        if (format == "discord")
        {
            // Even a small share copy should contain only the playback mix.
            if (captions == null && range == null && new FileInfo(video).Length <= DiscordLimit)
            {
                if (info.Tracks.Length <= 1) File.Copy(video, output);
                else Run(FFmpeg, job.Path, [.. input, "-map", "0:v:0", "-map", "0:a:0", "-c", "copy", "-movflags", "+faststart", output], token);
                if (new FileInfo(output).Length <= DiscordLimit) return output;
            }
            int rate = Math.Clamp((int)(DiscordLimit * .96 * 8 / (range?.Length ?? info.Duration) / 1000) - 96, 96, 8000);
            int width = rate switch { < 300 => 640, < 700 => 960, < 1600 => 1280, _ => 1920 };
            filters.Insert(0, $"scale='min(iw,{width})':-2:flags=lanczos");
            for (int attempt = 0; attempt < 2; attempt++)
            {
                string[] pass = [.. input, "-vf", string.Join(',', filters), "-c:v", "libx264", "-b:v", rate + "k",
                    "-preset", "fast", "-threads", "4", "-pix_fmt", "yuv420p", "-passlogfile", "discord", "-pass"];
                Run(FFmpeg, job.Path, [.. pass, "1", "-map", "0:v:0", "-an", "-f", "null", "-"], token);
                Run(FFmpeg, job.Path, [.. pass, "2", "-map", "0:v:0", "-map", "0:a:0?", "-c:a", "aac", "-b:a", "96k", "-movflags", "+faststart", "-y", output], token);
                if (new FileInfo(output).Length <= DiscordLimit) return output;
                rate = rate * 85 / 100;
            }
            throw new IOException("This clip did not fit in 10 MB. Try a shorter replay.");
        }

        string[] sound = range == null ? ["-c:a", "copy"] : ["-c:a", "aac", "-b:a", "192k"];
        string[] codecs = format switch
        {
            "m4a" => ["-map", "0:a:0", "-vn", .. sound],
            _ when captions == null && range == null => ["-c", "copy"],
            _ => ["-c:v", "libx264", "-crf", "18", "-preset", "veryfast", "-threads", "4", "-pix_fmt", "yuv420p", .. sound],
        };
        if (format != "m4a")
        {
            input = [.. input, "-map", "0:v:0", "-map", "0:a?"];
            for (int i = 0; i < info.Tracks.Length; i++)
                input = [.. input, $"-metadata:s:a:{i}", (format == "mkv" ? "title=" : "handler_name=") + info.Tracks[i]];
        }
        if (format != "mkv") codecs = [.. codecs, "-movflags", "+faststart"];
        string[] render = filters.Count == 0 ? [] : ["-vf", string.Join(',', filters)];
        Run(FFmpeg, job.Path, [.. input, .. render, .. codecs, output], token);
        return output;
    }
}
