using System.Runtime.InteropServices;
using System.Text;

namespace Reelback;

internal sealed partial class Media
{
    public async Task<EditResult> Render(Job job, CutSegment[] video, CutSegment[] audio, EditPreset preset,
        bool transcribe, bool burn, bool censor, Action<double> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        double seconds = ValidateTimeline(video, audio, preset, burn);
        var sources = new Dictionary<string, EditSource>();
        foreach (var segment in video.Concat(audio))
        {
            if (!sources.TryGetValue(segment.Path, out var source))
                sources.Add(segment.Path, source = Describe(segment.Path, token));
            if (segment.End > source.Duration + .000001)
                throw new ArgumentException("A cut goes past the end of its source file.");
            if (segment.Stream >= Math.Max(1, source.Tracks.Length))
                throw new ArgumentException("An audio track isn't in its source file.");
        }
        if (video.Any(s => sources[s.Path].Video == null)) throw new ArgumentException("A picture clip needs a video source.");
        if (audio.Any(s => sources[s.Path].Tracks.Length == 0)) throw new ArgumentException("A sound clip needs an audio source.");

        // A video's sound is just another overlay. Don't even open muted or
        // detached tracks, including during transcription and size retries.
        var sounds = video.Concat(audio).Where(s => s.Gain > 0 && s.At < seconds && sources[s.Path].Tracks.Length > 0)
            .Select(s => s with { End = Math.Min(s.End, s.Start + (seconds - s.At)) }).ToArray();
        bool audioOnly = preset.Format == "m4a";
        bool hasAudio = sounds.Length > 0;
        if (audioOnly && !hasAudio) throw new ArgumentException("Unmute or add audio before exporting an M4A.");
        var profile = ChooseProfile(preset, video.Select(s => Picture(sources[s.Path].Video!, s.Crop)).ToArray(),
            video.Max(s => sources[s.Path].Video?.Fps) ?? 0, seconds, hasAudio);
        string output = Path.Combine(job.Path, "export." + preset.Format);
        double last = 0;
        progress(0);
        void Report(double done)
        {
            done = Math.Min(.99, done);
            if (done > last) progress(last = done);
        }

        Cue[]? cues = hasAudio && (transcribe || burn || censor) ? Carry(sounds, sources) : null;
        bool recognize = censor || ((transcribe || burn) && cues == null);
        string? mix = null;
        double encoded = 0;
        if (hasAudio)
        {
            mix = audioOnly ? output : Path.Combine(job.Path, "mix.m4a");
            double mixEnd = audioOnly ? (recognize ? .4 : 1) : .15;
            MixTimeline(job, sounds, sources, seconds, profile.AudioKbps, mix, p => Report(p * mixEnd), token);
            encoded = mixEnd;
            if (recognize)
            {
                encoded = audioOnly ? 1 : .4;
                var speech = await Transcribe(mix, 0, seconds, p => Report(mixEnd + p * (encoded - mixEnd)), token).ConfigureAwait(false);
                if (censor)
                {
                    (mix, cues) = FilterSwearing(job, mix, speech, cues, token, profile.AudioKbps);
                    if (audioOnly) output = mix;
                }
                else cues = [.. speech];
            }
        }

        if (!audioOnly)
        {
            bool captioned = video.Any(s => sources[s.Path].Burned);
            string? subtitles = null;
            if (burn && !captioned) subtitles = CaptionFilter(job, cues ?? [], profile.Width, profile.Height);
            else if (burn)
            {
                // Preserve the full transcript, but never paint a second set
                // of captions over a clip already captioned by Rewind Cat.
                var visible = (from s in video where !sources[s.Path].Burned
                               from cue in cues ?? []
                               let start = Math.Max(cue.Start, (int)Math.Ceiling(1000 * profile.Frame(s.At) / profile.Fps))
                               let end = Math.Min(cue.End, (int)Math.Floor(1000 * profile.Frame(s.At + s.Length) / profile.Fps))
                               where end > start select cue with { Start = start, End = end }).ToArray();
                if (visible.Length > 0) subtitles = CaptionFilter(job, visible, profile.Width, profile.Height);
            }

            for (int attempt = 0; ; attempt++)
            {
                int passes = profile.TwoPass ? 2 : 1;
                for (int pass = 1; pass <= passes; pass++)
                {
                    var args = Encoder(profile, preset, pass, mix, subtitles, captioned || subtitles != null, output);
                    Run(FFmpeg, job.Path, args, token,
                        input: pipe => WriteFrames(job, video, sources, profile, pipe, token),
                        progress: t => Report(encoded + (1 - encoded) * (pass - 1 + Math.Min(1, t / seconds)) / passes));
                }
                long bytes = new FileInfo(output).Length;
                if (preset.MaxMegabytes is not double mb || bytes <= mb * 1e6) break;
                if (attempt == 2) throw new IOException($"This edit didn't fit in {mb} MB. Trim it or raise the limit.");
                int rate = (int)(profile.VideoKbps * mb * 1e6 / bytes * .95);
                profile = profile with { VideoKbps = Math.Max(1, rate), TwoPass = true };
            }
        }
        token.ThrowIfCancellationRequested();
        progress(1);
        return new(output, Math.Min(profile.Width, profile.Height), profile.Fps, transcribe || burn ? cues : null);
    }

    // Move saved cues onto the edited timeline, or return null if the cut has
    // to be transcribed: a sound has no transcript, or one voice is missing.
    internal static Cue[]? Carry(CutSegment[] sounds, Dictionary<string, EditSource> sources)
    {
        const double close = .001;
        static bool Near(double a, double b) => Math.Abs(a - b) < close;
        static double Offset(CutSegment s) => s.At - s.Start;
        // A split changes nothing until its halves move apart. Join them, so a
        // line across the split stays whole.
        static List<CutSegment> Join(IEnumerable<CutSegment> parts)
        {
            var joined = new List<CutSegment>();
            foreach (var part in parts.OrderBy(s => s.Start))
            {
                int i = joined.FindIndex(s => Near(Offset(s), Offset(part)) && part.Start < s.End + close);
                if (i < 0) joined.Add(part);
                else joined[i] = joined[i] with { End = Math.Max(joined[i].End, part.End) };
            }
            return joined;
        }

        if (sounds.Any(s => s.Cues == null)) return null;
        var spans = new List<CutSegment>();
        foreach (var clip in sounds.GroupBy(s => s.Path))
        {
            // The transcript covers the whole mix. Detached voices add up to
            // the same speech only if all of them play together.
            var tracks = clip.ToLookup(s => s.Stream);
            spans.AddRange(Join(tracks[0]));
            if (tracks.All(t => t.Key == 0)) continue;
            string[] names = sources[clip.Key].Tracks;
            var voices = Enumerable.Range(1, names.Length - 1).Select(n => Join(tracks[n])).ToArray();
            if (names[0] != "Mix" || voices.Any(v => v.Count != voices[0].Count || !v.All(a => voices[0]
                .Any(b => Near(a.Start, b.Start) && Near(a.End, b.End) && Near(a.At, b.At))))) return null;
            spans.AddRange(voices[0]);
        }
        // Drop a line when the cut keeps just a sliver of it, such as the
        // breath around a neighbouring line.
        return [.. (from s in spans from cue in s.Cues!
                    let first = (int)Math.Round(s.Start * 1000)
                    let last = (int)Math.Round(s.End * 1000)
                    let start = Math.Max(cue.Start, first)
                    let end = Math.Min(cue.End, last)
                    where end > start && end - start >= Math.Min(500, (cue.End - cue.Start) / 2)
                    let shift = (int)Math.Round(Offset(s) * 1000)
                    orderby start + shift
                    select cue with
                    {
                        Start = start + shift, End = end + shift,
                        // Lines keep their full text across a trim, but a word
                        // outside this cut must not mute a neighbouring cut.
                        Timing = [.. Censor.Words(cue).Select(w => w with
                        {
                            Start = Math.Clamp(w.Start, first, last) + shift,
                            End = Math.Clamp(w.End, first, last) + shift,
                        })],
                    }).Distinct()];
    }

    private static double ValidateTimeline(CutSegment[] video, CutSegment[] audio, EditPreset preset, bool burn)
    {
        if (preset == null || preset.Format is not ("mp4" or "mov" or "mkv" or "m4a"))
            throw new ArgumentException("Choose MP4, MOV, MKV or M4A.");
        if (preset.Height is not (null or 480 or 720 or 1080 or 1440 or 2160) || preset.Fps is not (null or 24 or 30 or 60 or 120))
            throw new ArgumentException("Choose a supported video resolution and frame rate.");
        if (preset.Quality is not ("high" or "medium" or "low")) throw new ArgumentException("Choose high, medium or low quality.");
        if (preset.MaxMegabytes is not (null or >= 1 and <= 10000)) throw new ArgumentException("Choose a size limit from 1 to 10,000 MB.");
        if (preset.Format == "m4a" && (burn || preset.MaxMegabytes != null))
            throw new ArgumentException("Burned captions and size limits require a video format.");
        if (video == null || audio == null || video.Length + audio.Length > 64)
            throw new ArgumentException("Use up to 64 picture and sound clips in total.");
        if (video.Length == 0 && preset.Format != "m4a") throw new ArgumentException("Add a video to the timeline first.");
        double seconds = 0;
        foreach (var s in video.Concat(audio))
        {
            if (s == null || string.IsNullOrEmpty(s.Path) || !double.IsFinite(s.Start) || !double.IsFinite(s.End)
                || !double.IsFinite(s.At) || s.Start < 0 || s.End <= s.Start || s.At < 0)
                throw new ArgumentException("Each cut needs valid start, end and timeline times.");
            if (s.Stream < 0 || s.Gain is not (>= 0 and <= 2))
                throw new ArgumentException("Choose a valid audio track and a volume from 0 to 200%.");
            if (video.Length == 0) seconds = Math.Max(seconds, s.At + s.Length);
        }
        foreach (var s in video)
        {
            if (Math.Abs(s.At - seconds) > .000001) throw new ArgumentException("Video clips must play back to back from the start.");
            seconds += s.Length;
            if (s.Crop is { Valid: false }) throw new ArgumentException("Keep the crop inside the picture.");
            if (s.Blurs is { Length: > 16 }) throw new ArgumentException("Use up to 16 blur boxes on each clip.");
            foreach (var blur in s.Blurs ?? [])
            {
                if (blur is not { Valid: true }) throw new ArgumentException("Keep each blur box inside the picture.");
                if (!(blur.Start >= s.Start - .000001 && blur.End <= s.End + .000001 && blur.Start < blur.End))
                    throw new ArgumentException("Each blur needs a start and end inside its clip.");
            }
        }
        if (audio.Any(s => s.Crop != null || s.Blurs != null)) throw new ArgumentException("Only video clips can be cropped or blurred.");
        if (seconds < 1d / SampleRate || seconds > 20 * 60 + .000001)
            throw new ArgumentException("Choose a nonempty timeline up to 20 minutes long.");
        return seconds;
    }

    private sealed record Profile(int Width, int Height, double Fps, int AudioKbps, int VideoKbps = 0, bool TwoPass = false)
    {
        public int Frame(double time) => (int)Math.Round(time * Fps, MidpointRounding.AwayFromZero);
    }

    private static (double Width, double Height) Picture(EditVideo video, Region? crop) =>
        (video.Width * (crop?.Width ?? 1), video.Height * (crop?.Height ?? 1));

    private static Profile ChooseProfile(EditPreset preset, (double Width, double Height)[] pictures, double sourceFps, double seconds, bool audio)
    {
        if (preset.Format == "m4a") return new(0, 0, 0, preset.Quality switch { "low" => 96, "medium" => 160, _ => 192 });
        // Height is the shorter side, including on phones. Keep the shape of
        // the first picture and pad clips with a different aspect ratio.
        double shape = pictures[0].Width / pictures[0].Height;
        double source = pictures.Max(p => Math.Min(p.Width, p.Height));
        double side = preset.Height ?? source;
        double fps = preset.Fps ?? sourceFps;
        (int Width, int Height) Size(double h) => shape >= 1 ? (Even(h * shape), Even(h)) : (Even(h), Even(h / shape));
        int audioRate = 192, videoRate = 0;
        bool twoPass = false;
        if (preset.MaxMegabytes is double limit)
        {
            // Reserve container overhead and about 16 bytes per index entry.
            double index = (fps + (audio ? SampleRate / 1024d : 0)) * .128;
            double kbps = limit * 8000 * .98 / seconds - index;
            audioRate = audio ? (int)Math.Clamp(kbps * .1, 48, 160) : 0;
            if (kbps - audioRate < 150) throw new ArgumentException($"Too long for {limit} MB. Trim it or raise the limit.");
            videoRate = (int)Math.Min(200_000, kbps - audioRate);
            double Needed(double h, double rate)
            {
                var size = Size(h);
                return 2200 * Math.Pow((double)size.Width * size.Height / (1920 * 1080), .8) * Math.Pow(rate / 30, .7);
            }
            side = Math.Min(side, source);
            foreach (double h in new[] { side, 1440, 1080, 720, 480, 360 })
            {
                if (h > side) continue;
                side = h;
                if (Needed(h, fps) <= videoRate) break;
                if (h <= 720 && fps > 30 && (h <= 360 || Needed(h, 30) <= videoRate)) { fps = 30; break; }
            }
            twoPass = videoRate <= Needed(side, fps) * 2.5;
        }
        var (width, height) = Size(side);
        if (width > 8192 || height > 8192 || (long)width * height > MaxPixels)
            throw new ArgumentException("That picture would be too large. Choose a lower resolution.");
        if (seconds * fps < .5) throw new ArgumentException("Keep at least one frame of video.");
        return new(width, height, fps, audioRate, videoRate, twoPass);
    }

    // A single stereo scratch track bounds the cost of gaps: 64 late overlays
    // must not each buffer 20 minutes of delay in RAM. Decode one stream at a
    // time, accumulate floats without clipping, then limit and encode once.
    private void MixTimeline(Job job, CutSegment[] sounds, Dictionary<string, EditSource> sources, double seconds,
        int kbps, string output, Action<double> progress, CancellationToken token)
    {
        const int stride = 2 * sizeof(float);
        static int Samples(double time) => (int)Math.Round(time * SampleRate, MidpointRounding.AwayFromZero);
        string pcm = Path.Combine(job.Path, "mix.pcm");
        using (var mix = File.Create(pcm))
        {
            mix.SetLength(Samples(seconds) * stride);
            var input = new byte[65536];
            var summed = new byte[input.Length];
            for (int i = 0; i < sounds.Length; i++)
            {
                var s = sounds[i];
                int first = Samples(s.At), count = Samples(Math.Min(seconds, s.At + s.Length)) - first;
                if (count <= 0) continue;
                mix.Position = first * stride;
                Run(FFmpeg, job.Path, ["-vn", "-ss", Number(s.Start), "-t", Number(s.Length), .. LocalInput(s.Path),
                    "-map", $"0:a:{s.Stream}", "-af", $"{Stereo(sources[s.Path], s.Stream)},atrim=end_sample={count}",
                    "-ac", "2", "-f", "f32le", "pipe:1"], token, output: pipe =>
                {
                    int read;
                    while ((read = pipe.ReadAtLeast(input, input.Length, false)) > 0)
                    {
                        mix.ReadExactly(summed, 0, read);
                        var samples = MemoryMarshal.Cast<byte, float>(input.AsSpan(0, read));
                        var total = MemoryMarshal.Cast<byte, float>(summed.AsSpan(0, read));
                        for (int j = 0; j < samples.Length; j++) total[j] += samples[j] * (float)s.Gain;
                        mix.Position -= read;
                        mix.Write(summed, 0, read);
                    }
                });
                progress(.7 * (i + 1) / sounds.Length);
            }
        }
        Run(FFmpeg, job.Path, ["-ar", "48000", "-ac", "2", .. LocalInput(pcm, "f32le"), "-map", "0:a:0",
            "-af", "alimiter=limit=0.98:level=0:latency=1", "-c:a", "aac", "-b:a", $"{kbps}k", "-metadata:s:a:0", "handler_name=Mix",
            "-movflags", "+faststart", output], token, progress: t => progress(.7 + .3 * Math.Min(1, t / seconds)));
        File.Delete(pcm);
    }

    // Stream normalized frames straight into a single encoder. This avoids
    // opening 64 decoders together, Windows command-line limits and another
    // lossy video generation. Counting on the timeline avoids rounding drift.
    private void WriteFrames(Job job, CutSegment[] video, Dictionary<string, EditSource> sources, Profile profile,
        Stream pipe, CancellationToken token)
    {
        var buffer = new byte[256 * 1024];
        foreach (var s in video)
        {
            int frames = profile.Frame(s.At + s.Length) - profile.Frame(s.At);
            if (frames == 0) continue;
            var source = sources[s.Path].Video!;
            var picture = Picture(source, s.Crop);
            double fit = Math.Min(profile.Width / picture.Width, profile.Height / picture.Height);
            int width = Even(fit * picture.Width), height = Even(fit * picture.Height);
            // Rounding to even sizes must not leave a black line beside a crop.
            if (profile.Width - width <= 2) width = profile.Width;
            if (profile.Height - height <= 2) height = profile.Height;
            string filter = $"fps={Rate(profile.Fps)}:start_time=0,{CropFilter(s.Crop)}{Scale(source, width, height)},"
                + $"tpad=stop=-1:stop_mode=clone,{BlurFilter(s, source, width, height, profile.Fps)}pad={profile.Width}:{profile.Height}:-1:-1";
            long remaining = (long)frames * profile.Width * profile.Height * 3 / 2;
            Run(FFmpeg, job.Path, ["-an", "-ss", Number(Math.Max(0, s.Start - SeekMargin)), "-t", Number(s.Length + .5),
                .. LocalInput(s.Path), "-map", $"0:{source.Index}", "-vf", filter, "-frames:v", Number(frames),
                "-threads:v", "1", "-f", "rawvideo", "pipe:1"], token, output: decoded =>
            {
                int n;
                while ((n = decoded.Read(buffer)) > 0)
                {
                    pipe.Write(buffer, 0, n);
                    remaining -= n;
                }
            });
            if (remaining != 0) throw new IOException("Couldn't read the selected video frames. Check the cut points.");
        }
    }

    // Crop the decoded frame, whose size can differ from the display size for
    // non-square pixels. Even edges keep brightness and color aligned.
    private static string CropFilter(Region? crop)
    {
        if (crop == null) return "";
        static string Size(string side, double share) => $"'min({side},max(2,2*round({side}*{Number(share)}/2)))'";
        return $"crop={Size("iw", crop.Width)}:{Size("ih", crop.Height)}:'2*round(iw*{Number(crop.X)}/2)':'2*round(ih*{Number(crop.Y)}/2)',";
    }

    // Blur after cropping and scaling, on known even dimensions. Round every
    // box and time outward so that no edge or frame of it is left readable.
    private static string BlurFilter(CutSegment segment, EditVideo source, int width, int height, double fps)
    {
        var filter = new StringBuilder();
        var crop = segment.Crop ?? new(0, 0, 1, 1);
        double margin = segment.Crop == null ? 0 : 1; // CropFilter can move by a source pixel.
        foreach (var (i, blur) in (segment.Blurs ?? []).Index())
        {
            static (int From, int To, double Size) Span(double start, double size, double cropStart, double cropSize, double margin, int pixels)
            {
                double scale = pixels / cropSize, from = start - cropStart;
                return (2 * (int)Math.Floor(Math.Clamp((from - margin) * scale, 0, pixels) / 2 + .0001),
                    2 * (int)Math.Ceiling(Math.Clamp((from + size + margin) * scale, 0, pixels) / 2 - .0001), size * scale);
            }
            var x = Span(blur.X, blur.Width, crop.X, crop.Width, margin / source.Width, width);
            var y = Span(blur.Y, blur.Height, crop.Y, crop.Height, margin / source.Height, height);
            if (x.To <= x.From || y.To <= y.From) continue; // Cropped out.
            int first = (int)Math.Floor((blur.Start - segment.Start) * fps + .0001);
            int last = (int)Math.Ceiling((blur.End - segment.Start) * fps - .0001) - 1;
            // Preview.svelte uses the same strength.
            double side = Math.Min(width, height), sigma = Math.Clamp(Math.Min(x.Size, y.Size) / 5, side / 50, side / 5);
            // Time the blur, not the overlay, which can read one frame ahead.
            filter.Append($"split[p{i}][b{i}];[b{i}]crop={x.To - x.From}:{y.To - y.From}:{x.From}:{y.From},"
                + $"gblur=sigma={Number(sigma)}:steps=3:enable='between(n,{first},{last})'[c{i}];[p{i}][c{i}]overlay={x.From}:{y.From},");
        }
        return filter.ToString();
    }

    private static string[] Encoder(Profile profile, EditPreset preset, int pass, string? mix, string? subtitles,
        bool captioned, string output)
    {
        bool first = profile.TwoPass && pass == 1;
        List<string> args = ["-y", "-protocol_whitelist", "pipe", "-f", "rawvideo", "-pixel_format", "yuv420p",
            "-video_size", $"{profile.Width}x{profile.Height}", "-framerate", Rate(profile.Fps), "-threads", "1", "-i", "pipe:0"];
        if (!first && mix != null) args.AddRange(LocalInput(mix, "mov"));
        args.AddRange(["-map", "0:v:0", "-map_metadata", "-1", "-c:v", "libx264", "-profile:v", "high", "-threads:v", "3",
            "-vf", subtitles == null ? Sdr : Sdr + "," + subtitles]);
        if (profile.TwoPass)
            args.AddRange(["-preset", "medium", "-b:v", $"{profile.VideoKbps}k", "-passlogfile", "edit", "-pass", Number(pass)]);
        else
        {
            string crf = preset.MaxMegabytes != null || preset.Quality == "high" ? "18" : preset.Quality == "medium" ? "23" : "28";
            args.AddRange(["-preset", "veryfast", "-crf", crf]);
            if (profile.VideoKbps > 0)
            {
                string rate = $"{profile.VideoKbps * 9 / 10}k";
                args.AddRange(["-maxrate", rate, "-bufsize", rate]);
            }
        }
        if (first) return [.. args, "-f", "null", "-"];
        if (mix != null) args.AddRange(["-map", "1:a:0", "-c:a", "copy", "-metadata:s:a:0", preset.Format == "mkv" ? "title=Mix" : "handler_name=Mix"]);
        if (captioned) args.AddRange(["-metadata", "comment=" + CaptionTag]);
        if (preset.Format != "mkv") args.AddRange(["-movflags", "+faststart"]);
        else args.AddRange(["-avoid_negative_ts", "disabled"]); // Don't shift the video by the AAC encoder delay.
        return [.. args, output];
    }
}
