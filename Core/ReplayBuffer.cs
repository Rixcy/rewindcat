using System.Runtime.InteropServices;

namespace Reelback;

// Both encoders emit 30 Hz Annex B with a self-contained IDR once a second.
// Audio callbacks and video can arrive on different threads. Use the same
// monotonic clock, in PCM sample frames, even when an output device is silent.
internal sealed class ReplayBuffer(int seconds, TimeProvider clock, params AudioTrack[] tracks) : IDisposable
{
    public const int Fps = 30, SampleRate = 48_000;
    public const int SamplesPerFrame = SampleRate / Fps;
    private readonly long origin = clock.GetTimestamp();
    private long Now => (long)(clock.GetElapsedTime(origin).TotalSeconds * SampleRate);
    private readonly Lock gate = new();
    private readonly Queue<VideoPacket> video = [];
    private readonly Queue<AudioPacket> audio = [];
    private readonly long[] nextSample = new long[tracks.Length];
    public AudioTrack[] Tracks => tracks;
    private long videoEnd, position;
    private int bytes, stream;
    private bool closed, starting = true;

    // A window can come back with the same PID and handle. Only callbacks
    // from the current encoder may write into the shared timeline.
    public Action<byte[], bool> BeginWindow(string name)
    {
        lock (gate)
        {
            videoEnd = Now;
            starting = true;
            int id = ++stream;
            return (frame, keyframe) => AddVideo(frame, keyframe, id, name);
        }
    }

    public void EndWindow()
    {
        lock (gate) stream++;
    }

    public void AddVideo(byte[] frame, bool keyframe) => AddVideo(frame, keyframe, 0, null);

    private void AddVideo(byte[] frame, bool keyframe, int id, string? name)
    {
        lock (gate)
        {
            if (closed || stream != id || starting && !keyframe) return;
            videoEnd = Now;
            position++;
            // Encoders deliver at 30 Hz, but starting a new one takes time.
            // Re-anchor at each switch rather than accumulating rounded gaps.
            if (starting && video.TryPeek(out var first))
                position = Math.Max(position, first.Position + (videoEnd - first.End + SamplesPerFrame / 2) / SamplesPerFrame);
            starting = false;
            video.Enqueue(new(videoEnd, frame, keyframe, position, id, name));
            bytes += frame.Length;
            Trim(videoEnd);
        }
    }

    public void AddAudio(byte[] pcm, int track)
    {
        lock (gate)
        {
            if (closed) return;
            long end = Now, count = pcm.Length / (tracks[track].Mic ? 2 : 4);
            long start = end - count;
            ref long expected = ref nextSample[track];
            // Keep contiguous packets together across small callback jitters.
            // WASAPI can stop delivering samples altogether during silence.
            if (expected != 0 && Math.Abs(start - expected) < SampleRate / 25) start = expected;
            expected = start + count;
            // Missing samples already mix as silence. An open but quiet app
            // needn't occupy 23 MB of the two-minute buffer with zeroes.
            if (!pcm.AsSpan().ContainsAnyExcept((byte)0)) return;
            audio.Enqueue(new(start, end, pcm, track));
            bytes += pcm.Length;
            Trim(end);
        }
    }

    private void Trim(long now)
    {
        long oldest = now - (long)seconds * SampleRate;
        while (audio.TryPeek(out var a) && a.End <= oldest) bytes -= audio.Dequeue().Pcm.Length;
        while (video.TryPeek(out var v) && (v.End <= oldest || position - v.Position >= seconds * Fps || !v.Keyframe))
            bytes -= video.Dequeue().Frame.Length;

        // Time alone can't bound a misbehaving VBR encoder. Sacrifice a GOP,
        // never the hard byte limit or the next clip's first keyframe.
        while (bytes > seconds * 1024 * 1024)
        {
            if (audio.Count != 0 && (video.Count == 0 || audio.Peek().End < video.Peek().End))
                bytes -= audio.Dequeue().Pcm.Length;
            else
            {
                do bytes -= video.Dequeue().Frame.Length;
                while (video.Count != 0 && !video.Peek().Keyframe);
            }
        }
    }

    public (double Seconds, int Bytes, double Idle, bool Starting) Status
    {
        get
        {
            lock (gate)
            {
                long now = Now;
                Trim(now);
                double duration = video.TryPeek(out var first) ? (position - first.Position + 1) / (double)Fps : 0;
                return (duration, bytes, (now - videoEnd) / (double)SampleRate, starting);
            }
        }
    }

    public Replay? Snapshot(int? seconds = null, long? since = null)
    {
        lock (gate)
        {
            Trim(Now);
            if (video.Count == 0) return null;
            // Freeze references, not a second copy of the media. The encoders
            // can continue and evict these packets while the save runs.
            var frames = video.ToArray();
            long? start = since is long at ? (long)(clock.GetElapsedTime(origin, at).TotalSeconds * SampleRate) : null;
            long? cutoff = position - seconds * Fps;
            int first = Array.FindIndex(frames, f => f.Keyframe && !(f.Position <= cutoff || f.End <= start));
            if (first < 0) return null;
            return new(first == 0 ? frames : frames[first..], audio.ToArray(), tracks, start);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            closed = true;
            video.Clear();
            audio.Clear();
            bytes = 0;
        }
    }
}

internal readonly record struct VideoPacket(long End, byte[] Frame, bool Keyframe, long Position = 0, int Stream = 0, string? Name = null);
internal readonly record struct AudioTrack(string Name, bool Mic = false, string? Executable = null);
internal readonly record struct AudioPacket(long Start, long End, byte[] Pcm, int Track);

internal sealed record Replay(VideoPacket[] Video, AudioPacket[] Audio, AudioTrack[] Tracks, long? Since = null)
{
    public bool SpansWindows => Video[0].Stream != Video[^1].Stream;
    private int FrameCount => SpansWindows ? (int)(Video[^1].Position - Video[0].Position + 1) : Video.Length;
    public double Seconds => FrameCount / (double)ReplayBuffer.Fps;
    public int StereoSamples => FrameCount * ReplayBuffer.SamplesPerFrame * 2;

    public void Mix(Span<short> mix, int? isolated = null)
    {
        mix.Clear();
        int samples = mix.Length / 2;
        long first = Video[^1].End - samples;
        // A packet may straddle the start of a timed recording.
        int skip = Since is long start ? (int)Math.Clamp(start - first, 0, samples) : 0;
        foreach (var packet in Audio)
        {
            if (isolated != null && packet.Track != isolated) continue;
            int channels = Tracks[packet.Track].Mic ? 1 : 2;
            var input = MemoryMarshal.Cast<byte, short>(packet.Pcm);
            int offset = (int)(packet.Start - first);
            int stop = Math.Min(samples, offset + input.Length / channels);
            for (int i = Math.Max(skip, offset); i < stop; i++)
            {
                int source = (i - offset) * channels;
                mix[2 * i] = Add(mix[2 * i], input[source]);
                mix[2 * i + 1] = Add(mix[2 * i + 1], input[source + channels - 1]);
            }
        }
        static short Add(short left, short right) => (short)Math.Clamp(left + right, short.MinValue, short.MaxValue);
    }
}
