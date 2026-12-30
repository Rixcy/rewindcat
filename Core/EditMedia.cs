using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Reelback;

internal sealed record EditVideo(int Width, int Height, double Fps, bool Hdr)
{
    internal int Index { get; init; }
    internal string Matrix { get; init; } = "bt709";
}

internal sealed record EditSource(double Duration, EditVideo? Video, string[] Tracks, bool Native, bool Burned)
{
    internal bool[] Mono { get; init; } = [];

    // Mux puts isolated sources after the playback mix. Anything else has no
    // separate speakers, so use its first stream without a label.
    internal (int Stream, string? Speaker)[] Voices(string[] skip) => Tracks is not ["Mix", _, ..] ? [(0, null)]
        : [.. Tracks.Select((name, i) => (i, (string?)name)).Skip(1).Where(t => !skip.Contains(t.Item2, StringComparer.OrdinalIgnoreCase))];
}

// Part of an upright picture. Every value is a share of its width or height.
internal record Region(double X, double Y, double Width, double Height)
{
    internal bool Valid => X >= 0 && Y >= 0 && Width >= .01 && Height >= .01 && X + Width <= 1.000001 && Y + Height <= 1.000001;
}

// Start and End are times in the source file, like the cut they belong to.
internal sealed record Blur(double X, double Y, double Width, double Height, double Start, double End) : Region(X, Y, Width, Height);

internal sealed record CutSegment(string Path, double Start, double End, double At, double Gain = 1, int Stream = 0,
    Region? Crop = null, Blur[]? Blurs = null)
{
    internal double Length => End - Start;
    // The saved transcript of the whole library clip. Null for an import or a
    // clip without one. Internal, so the page can't supply it.
    internal Cue[]? Cues { get; init; }
}

internal sealed record EditPreset(string Format, int? Height, double? Fps, string Quality, double? MaxMegabytes);
internal sealed record EditResult(string File, int Height, double Fps, Cue[]? Cues);

// Seconds in the source. Seek a little early so rounding can't drop the first
// frame, and stop the same amount early so it can't add one after the last.
internal sealed record ClipRange(double From, double To)
{
    private double Start => Math.Max(0, From - Media.SeekMargin);
    internal double Length => To - From;
    internal string[] Seek => ["-ss", Media.Number(Start), "-t", Media.Number(To - Media.SeekMargin - Start)];
    internal double Time(double output) => Start + output;

    // Start on the frame showing at From and keep at least that one.
    internal static ClipRange Within(EditSource source, double? from, double? to)
    {
        double fps = source.Video?.Fps ?? throw new IOException("There is no video in this clip.");
        if (from >= source.Duration)
            throw new ArgumentException($"This clip is {Media.Number(Math.Round(source.Duration, 3))} seconds long. Choose an earlier start.");
        double start = Math.Floor(((from ?? 0) + Media.SeekMargin) * fps) / fps;
        return new(start, Math.Max(start + 1 / fps, Math.Min(to ?? source.Duration, source.Duration)));
    }
}

internal sealed partial class Media
{
    private const int MaxSourceSeconds = 2 * 60 * 60;
    private const int MaxPixels = 4096 * 4096;
    private const int SampleRate = ReplayBuffer.SampleRate;
    internal const double SeekMargin = .002; // Don't drop a frame whose timestamp rounded down.
    private const string Sdr = "setparams=range=tv:colorspace=bt709:color_primaries=bt709:color_trc=bt709";
    internal static string Number(double value) => value.ToString("0.#########", CultureInfo.InvariantCulture);
    private static int Even(double pixels) => Math.Max(2, (int)Math.Round(pixels / 2, MidpointRounding.AwayFromZero) * 2);
    private static string Rate(double fps) => !double.IsInteger(fps) && Math.Abs(fps * 1001 - Math.Round(fps * 1001)) < .000001
        ? $"{Math.Round(fps * 1001)}/1001" : Number(fps);

    // FFmpeg's default mono-to-stereo conversion turns mono down. Match
    // playback volume and leave room for any delayed start in the source.
    private static string Stereo(EditSource source, int stream) =>
        (source.Mono[stream] ? "pan=stereo|c0=c0|c1=c0," : "") + $"aresample={SampleRate}:async=1:first_pts=0";

    public EditSource Describe(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith("//")
            || !File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Choose a local media file that hasn't been moved or deleted.");
        Directory.CreateDirectory(work);
        const string fields = "stream=index,codec_type,codec_name,profile,pix_fmt,width,height,sample_aspect_ratio,"
            + "avg_frame_rate,r_frame_rate,color_space,color_transfer,channels,duration:stream_tags=handler_name,title:"
            + "stream_disposition=attached_pic,default:stream_side_data=rotation:format=format_name,duration:format_tags=major_brand,comment";
        using var json = JsonDocument.Parse(Run(Probe, work, ["-show_entries", fields, "-of", "json", .. LocalInput(path)], token));
        var format = json.RootElement.GetProperty("format");
        var streams = json.RootElement.GetProperty("streams").EnumerateArray();
        var audio = streams.Where(s => Field(s, "codec_type") == "audio").ToArray();
        var pictures = streams.Where(s => Field(s, "codec_type") == "video" && Field(s, "disposition", "attached_pic") != "1").ToArray();
        var picture = pictures.FirstOrDefault();
        EditVideo? video = pictures.Length == 0 ? null : VideoInfo(picture);
        if (video == null && audio.Length == 0) throw new IOException("There is no picture or audio in this file.");

        double duration = Value(Field(format, "duration"));
        if (duration > MaxSourceSeconds) throw new IOException("Choose a source no longer than two hours.");
        if (video != null && Value(Field(picture, "duration")) is > 0 and var videoSeconds) duration = videoSeconds;
        // Browser recordings sometimes have no duration or index. Remux just the
        // chosen stream to a null sink without decoding the whole recording.
        bool measured = duration <= 0;
        if (measured)
            Run(FFmpeg, work, [.. LocalInput(path), "-map", video == null ? "0:a:0" : $"0:{video.Index}", "-c", "copy",
                "-t", Number(MaxSourceSeconds + 1), "-f", "null", "-"], token, progress: t => duration = Math.Max(duration, t));
        if (duration <= 0) throw new IOException("Could not read the media length.");
        if (duration > MaxSourceSeconds) throw new IOException("Choose a source no longer than two hours.");

        string[] tracks = [.. audio.Select((stream, i) =>
        {
            string label = Field(stream, "tags", "title");
            if (label.Length == 0) label = Field(stream, "tags", "handler_name");
            return label is "" or "SoundHandler" ? (audio.Length == 1 ? "Audio" : $"Audio {i + 1}") : label;
        })];
        // FFprobe gives MOV, MP4 and M4A the same format name. Be conservative:
        // use a proxy if either web view could select another stream or codec.
        bool native = !measured && Field(format, "format_name").StartsWith("mov,", StringComparison.Ordinal)
            && Path.GetExtension(path).ToLowerInvariant() is ".mp4" or ".m4a" or ".m4v"
            && Field(format, "tags", "major_brand").Trim() != "qt"
            && (video == null || (pictures.Length == 1 && !video.Hdr && Field(picture, "codec_name") == "h264"
                && Field(picture, "pix_fmt") == "yuv420p"))
            && audio.All(s => Field(s, "codec_name") == "aac" && Field(s, "profile") == "LC" && Field(s, "channels") is "1" or "2")
            && !audio.Skip(1).Any(s => Field(s, "disposition", "default") == "1");
        return new(duration, video, tracks, native, Field(format, "tags", "comment") is CaptionTag or "Captioned by Reelback")
        {
            Mono = [.. audio.Select(s => Field(s, "channels") == "1")],
        };
    }

    // Matroska tags are often upper case. FFprobe may omit optional fields.
    private static string Field(JsonElement element, string key, string? child = null)
    {
        if (!element.TryGetProperty(key, out var value)) return "";
        if (child == null) return value.ToString();
        return value.TryGetProperty(child, out var field) || value.TryGetProperty(child.ToUpperInvariant(), out field)
            ? field.ToString() : "";
    }

    private static double Value(string text) => double.TryParse(text, CultureInfo.InvariantCulture, out double n)
        && double.IsFinite(n) ? n : 0;

    private static double Ratio(string text, char separator, double fallback)
    {
        var parts = text.Split(separator);
        double ratio = parts.Length == 2 ? Value(parts[0]) / Value(parts[1]) : 0;
        return ratio > 0 && double.IsFinite(ratio) ? ratio : fallback;
    }

    private static EditVideo VideoInfo(JsonElement stream)
    {
        double width = Math.Round(Value(Field(stream, "width")) * Ratio(Field(stream, "sample_aspect_ratio"), ':', 1));
        double height = Value(Field(stream, "height"));
        if (width is < 1 or > 8192 || height is < 1 or > 8192 || width * height > MaxPixels)
            throw new IOException("This video's dimensions are missing or too large to edit.");
        // The scale filter uses different names from ffprobe.
        string matrix = Field(stream, "color_space") switch
        {
            "bt2020nc" => "bt2020",
            "bt470bg" or "smpte170m" => "bt601",
            "bt709" => "bt709",
            _ => height < 720 ? "bt601" : "bt709",
        };
        if (stream.TryGetProperty("side_data_list", out var sideData) && sideData.EnumerateArray()
            .Any(data => Math.Abs(Value(Field(data, "rotation"))) % 180 == 90)) (width, height) = (height, width);

        // Recorders can report the clock tick or a low average after dropping
        // still frames. Prefer a plausible base rate, preserving NTSC fractions.
        double average = Ratio(Field(stream, "avg_frame_rate"), '/', 60);
        if (average > 240) average = 60;
        string rate = Field(stream, "r_frame_rate");
        double fps = Ratio(rate, '/', average);
        if (!rate.EndsWith("/1001", StringComparison.Ordinal) || fps > 240)
        {
            if (fps < average * .97 || fps > Math.Min(240, Math.Max(60, average * 1.5))) fps = average;
            foreach (int common in new[] { 24, 25, 30, 50, 60, 120, 144, 240 })
                if (Math.Abs(fps / common - 1) < .03) { fps = common; break; }
        }
        return new((int)width, (int)height, fps, Field(stream, "color_transfer") is "smpte2084" or "arib-std-b67")
        {
            Index = stream.GetProperty("index").GetInt32(), Matrix = matrix,
        };
    }

    // Match the SDR canvas for thumbnails, previews and exports. In HDR, put
    // white at 203 nits and bring highlights down without washing out midtones.
    private static string Scale(EditVideo video, int width, int height)
    {
        string color = video.Hdr
            ? ",setparams=color_primaries=bt2020:colorspace=bt2020nc,zscale=t=linear:npl=203,format=gbrpf32le,"
                + "zscale=p=bt709,tonemap=mobius:param=0.7:desat=0,zscale=t=bt709:m=bt709:r=tv"
            : $":in_color_matrix={video.Matrix}:out_color_matrix=bt709";
        return $"scale={width}:{height}:flags=bicubic+accurate_rnd+full_chroma_int{color},setsar=1,format=yuv420p:color_ranges=tv";
    }

    public byte[] Thumbnail(string path, double time, CancellationToken token)
    {
        var source = Describe(path, token);
        var video = source.Video ?? throw new ArgumentException("Choose a video for the thumbnail.");
        if (!double.IsFinite(time) || time < 0 || time > source.Duration) throw new ArgumentException("Choose a time in the video.");
        double seek = Math.Max(0, Math.Min(time, source.Duration - 1 / video.Fps) - SeekMargin);
        double scale = Math.Min(120d / video.Height, 1024d / video.Width);
        var jpeg = Run(FFmpeg, work, ["-ss", Number(seek), "-an", .. LocalInput(path), "-map", $"0:{video.Index}",
            "-frames:v", "1", "-vf", Scale(video, Even(video.Width * scale), Even(video.Height * scale)),
            "-pix_fmt", "yuvj420p", "-threads", "1", "-q:v", "4", "-f", "mjpeg", "pipe:1"], token);
        return jpeg.Length == 0 ? throw new IOException("There is no frame at that time.") : jpeg;
    }

    // Pick frames in one pass and keep each one's own timestamp, not the time
    // asked for. Without an interval or count, pick the frames that change.
    public (string File, double Seconds)[] Frames(Job job, string path, EditSource source, ClipRange range,
        double? interval, int? count, int limit, CancellationToken token)
    {
        var video = source.Video!;
        // Spread a count from the first to the last frame in the range.
        double? step = interval ?? (count == 1 ? range.Length + 1
            : count is int n ? Math.Max((range.Length - 1 / video.Fps) / (n - 1), 1 / video.Fps) : null);
        string Slot(string time) => $"floor(({time}+{Number(range.Time(0) - range.From + SeekMargin)})/{Number(step!.Value)})";
        string changed = step == null ? "gt(scene,0.01)" : $"gt({Slot("t")},{Slot("prev_selected_t")})";
        byte[] log = Run(FFmpeg, job.Path, [.. range.Seek, "-an", .. LocalInput(path), "-map", $"0:{video.Index}", "-vf",
            $"select='isnan(prev_selected_t)+{changed}',metadata=add:key=reelback:value=1,metadata=print:file=-,"
                + $"{Scale(video, video.Width, video.Height)},scale=in_color_matrix=bt709:flags=accurate_rnd+full_chroma_int,format=rgb24",
            "-fps_mode", "passthrough", "-frames:v", Number(count ?? limit + 1), "-f", "image2", "frame-%04d.png"], token);
        var frames = Regex.Matches(Encoding.UTF8.GetString(log), @"(?m)^frame:.* pts_time:(\S+)")
            .Select((match, i) => (File: Path.Combine(job.Path, $"frame-{i + 1:0000}.png"),
                Seconds: Math.Round(range.Time(Value(match.Groups[1].Value)), 3)))
            .Where(frame => File.Exists(frame.File)).ToArray();
        if (frames.Length == 0) throw new IOException("There are no frames in that part of the clip.");
        if (frames.Length > limit)
            throw new ArgumentException($"That would save more than {limit} frames. Choose a shorter range, a longer interval or a count.");
        return frames;
    }

    public byte[] Waveform(string path, int stream, CancellationToken token)
    {
        var source = Describe(path, token);
        if (stream < 0 || stream >= source.Tracks.Length) throw new ArgumentException("Choose an audio track in the file.");
        const int peaksPerSecond = 200, samplesPerPeak = 8000 / peaksPerSecond;
        int sampleCount = (int)Math.Round(source.Duration * 8000);
        byte[] peaks = new byte[(sampleCount + samplesPerPeak - 1) / samplesPerPeak];
        Run(FFmpeg, work, ["-vn", .. LocalInput(path), "-map", $"0:a:{stream}", "-t", Number(source.Duration),
            "-af", "aresample=8000:async=1:first_pts=0", "-ac", "1", "-f", "s16le", "pipe:1"], token, output: pipe =>
        {
            var bytes = new byte[256 * samplesPerPeak * sizeof(short)];
            int count, index = 0;
            while ((count = pipe.ReadAtLeast(bytes, bytes.Length, false)) > 0)
            {
                var samples = MemoryMarshal.Cast<byte, short>(bytes.AsSpan(0, count));
                for (int i = 0; i < samples.Length && index < peaks.Length; i += samplesPerPeak)
                {
                    int peak = 0;
                    foreach (short sample in samples.Slice(i, Math.Min(samples.Length - i, samplesPerPeak)))
                        peak = Math.Max(peak, Math.Abs((int)sample));
                    peaks[index++] = (byte)Math.Min(255, peak >> 7);
                }
            }
        });
        return peaks;
    }

    public string Proxy(Job job, string path, int? audioStream, Action<double> progress, CancellationToken token)
    {
        var source = Describe(path, token);
        if (audioStream < 0 || audioStream >= source.Tracks.Length) throw new ArgumentException("Choose an audio track in the file.");
        var video = audioStream == null ? source.Video : null;
        string output = Path.Combine(job.Path, video == null ? "preview.m4a" : "preview.mp4");
        List<string> args = [.. LocalInput(path), "-map_metadata", "-1", "-map_chapters", "-1", "-t", Number(source.Duration)];
        if (video != null)
        {
            double factor = Math.Min(1, Math.Min(1920d / video.Width, 1080d / video.Height));
            string scale = Scale(video, Even(video.Width * factor), Even(video.Height * factor));
            args.AddRange(["-map", $"0:{video.Index}", "-vf", $"fps={Rate(Math.Min(60, video.Fps))}:start_time=0,{scale},{Sdr}",
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "26", "-maxrate", "12M", "-bufsize", "12M", "-g", "15", "-threads:v", "3"]);
            if (source.Burned) args.AddRange(["-metadata", "comment=" + CaptionTag]);
        }
        if (source.Tracks.Length > 0)
            args.AddRange(["-map", $"0:a:{audioStream ?? 0}", "-af", Stereo(source, audioStream ?? 0) + ",apad",
                "-c:a", "aac", "-b:a", "192k", "-ac", "2"]);
        progress(0);
        Run(FFmpeg, job.Path, [.. args, "-movflags", "+faststart", output], token,
            progress: t => progress(Math.Min(.99, t / source.Duration)));
        progress(1);
        return output;
    }
}
