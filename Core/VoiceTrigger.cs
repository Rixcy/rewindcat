using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Reelback;

// Samples are 16 kHz mono throughout.
internal interface ISpeech : IAsyncDisposable
{
    // The span from the first to the last speech in the window, in samples.
    (int Start, int End)? Detect(float[] window);
    Task<string> Transcribe(float[] slice, CancellationToken token);
}

internal static class VoicePhrase
{
    // "Jarvis, clip it!" and "jarvis clip it" are the same command.
    public static string Normalize(string text)
    {
        var words = new StringBuilder();
        foreach (char c in text.Normalize(NormalizationForm.FormD))
        {
            if (char.IsLetterOrDigit(c)) words.Append(char.ToLowerInvariant(c));
            else if (c is not ('\'' or '’') && char.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) words.Append(' ');
        }
        return string.Join(' ', words.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    // Allow a short lead-in ("Oh my god, clip that") and a final "please",
    // but not a negation or a phrase in the middle of a conversation.
    private const int MaxExtraWords = 3;

    // Never match inside a word. Whisper splits and joins made-up names, so
    // "rewind cat" also counts as "RewindCat".
    public static string? Match(string heard, IEnumerable<string> phrases)
    {
        string[] words = Normalize(heard).Split(' ');
        return phrases.FirstOrDefault(phrase =>
        {
            string target = Normalize(phrase).Replace(" ", "");
            for (int first = 0; first < words.Length; first++)
            {
                string run = "";
                int next = first;
                while (next < words.Length && run.Length < target.Length) run += words[next++];
                if (run != target || words.Length - (next - first) > MaxExtraWords) continue;
                if (words.AsSpan(next) is not ([] or ["please"])) continue;
                return !words.AsSpan(0, first).ContainsAny("not", "dont", "never");
            }
            return false;
        });
    }
}

// The last few seconds of one input. The capture callback writes, the
// listening worker reads, and nothing here ever reaches the disk.
internal sealed class VoiceFeed(int channels)
{
    public const int Rate = 16_000, Capacity = 6 * Rate, Step = Rate / 4;
    public const int MaxSlice = 4 * Rate;
    private const int Window = Rate, Gap = Rate / 2, Lead = Rate * 3 / 10, Tail = Rate / 5, MinSpeech = Rate / 4;
    private const float Silence = .002f;
    private static readonly float[] LowPass = Filter();
    private readonly Lock gate = new();
    private readonly float[] ring = new float[Capacity], history = new float[LowPass.Length];
    private int historyAt, phase;
    private long written, seen, floor, last, start = -1;
    private bool arrived;

    // Speech above 8 kHz would fold back into the words when keeping every
    // third 48 kHz sample, so remove it first.
    private static float[] Filter()
    {
        const double cutoff = 7000.0 / ReplayBuffer.SampleRate;
        var taps = new float[63];
        for (int i = 0; i < taps.Length; i++)
        {
            double x = i - taps.Length / 2;
            double sinc = x == 0 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * x) / (Math.PI * x);
            taps[i] = (float)(sinc * (.54 - .46 * Math.Cos(2 * Math.PI * i / (taps.Length - 1))));
        }
        float sum = taps.Sum();
        return [.. taps.Select(t => t / sum)];
    }

    public void Write(byte[] pcm)
    {
        var input = MemoryMarshal.Cast<byte, short>(pcm);
        lock (gate)
        {
            arrived = true;
            for (int i = 0; i + channels <= input.Length; i += channels)
            {
                history[historyAt] = (input[i] + input[i + channels - 1]) / 65536f;
                historyAt = (historyAt + 1) % history.Length;
                if (++phase < 3) continue;
                phase = 0;
                float sample = 0;
                for (int t = 0, h = historyAt; t < LowPass.Length; t++, h = h + 1 == history.Length ? 0 : h + 1)
                    sample += LowPass[t] * history[h];
                ring[written++ % Capacity] = sample;
            }
        }
    }

    // Some devices stop sending samples in silence. Call this once per poll,
    // so that a phrase still ends when its input goes quiet.
    public void Poll()
    {
        lock (gate)
        {
            if (!arrived && written - seen < Step)
                for (int i = 0; i < Step; i++) ring[written++ % Capacity] = 0;
            arrived = false;
        }
    }

    public void Reset()
    {
        lock (gate)
        {
            Array.Clear(ring);
            Array.Clear(history);
            seen = floor = written;
            start = -1;
        }
    }

    internal float[] Read(long from, long to)
    {
        lock (gate)
        {
            var samples = new float[to - from];
            for (int i = 0; i < samples.Length; i++) samples[i] = ring[(from + i) % Capacity];
            return samples;
        }
    }

    // Work through what arrived in fixed steps. Return a short phrase once it
    // has ended, or null when there is nothing more to look at.
    public float[]? Next(Func<float[], (int Start, int End)?> detect)
    {
        while (true)
        {
            long end;
            lock (gate)
            {
                // A stalled worker has lost the start of whatever was said.
                if (written - seen > Capacity - Window) Reset();
                if (written - seen < Step) return null;
                end = seen += Step;
            }
            if (Read(end - Step, end).Any(x => Math.Abs(x) > Silence))
            {
                long from = Math.Max(floor, end - Window);
                if (detect(Read(from, end)) is { } speech)
                {
                    if (start < 0) start = from + speech.Start;
                    last = Math.Max(last, from + speech.End);
                }
            }
            if (start < 0 || end - last < Gap) continue;

            long first = Math.Max(Math.Max(floor, written - Capacity), start - Lead), stop = Math.Min(end, last + Tail);
            bool phrase = last - start >= MinSpeech && stop - first <= MaxSlice;
            floor = last;
            start = -1;
            // Longer runs are conversation. Don't transcribe those.
            if (phrase) return Read(first, stop);
        }
    }
}

// Listens for a few phrases on the chosen inputs while replay runs. Speech
// detection gates Whisper, so silence costs next to nothing.
internal sealed class VoiceTrigger(Settings settings, Func<string[], ISpeech> open, Func<bool> busy, Action<VoiceTrigger, string> heard,
    TimeProvider clock) : IDisposable
{
    public static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(20);
    private readonly CancellationTokenSource stop = new();
    private ISpeech? speech;
    private long resume = long.MinValue;
    private volatile VoiceFeed[] feeds = [];
    private volatile string? error;

    public Settings Settings => settings;
    public string? Error => error;
    public VoiceFeed[] Feeds { set => feeds = value; }
    public string State => feeds.Length == 0 ? "waiting" : Resting ? "resting" : "listening";
    private bool Resting => busy() || clock.GetTimestamp() < Interlocked.Read(ref resume);

    // The save failed, so there is no clip to duplicate.
    public void Rearm() => Interlocked.Exchange(ref resume, long.MinValue);

    public void Start() => _ = Task.Run(async () =>
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            while (await timer.WaitForNextTickAsync(stop.Token)) await Step();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception e) { error = "The voice trigger stopped. " + e.Message; }
        finally
        {
            foreach (var feed in feeds) feed.Reset();
            if (speech != null) await speech.DisposeAsync();
        }
    });

    internal async Task Step()
    {
        var inputs = feeds;
        foreach (var feed in inputs) feed.Poll();
        foreach (var feed in inputs)
        {
            // Drop what was said meanwhile. Checking it later could save an
            // unexpected second clip.
            if (Resting) { feed.Reset(); continue; }
            while (feed.Next(window => (speech ??= open(settings.VoicePhrases)).Detect(window)) is { } slice)
            {
                string text;
                try { text = await speech!.Transcribe(slice, stop.Token); }
                finally { Array.Clear(slice); }
                stop.Token.ThrowIfCancellationRequested();
                if (VoicePhrase.Match(text, settings.VoicePhrases) is not { } phrase) continue;
                Interlocked.Exchange(ref resume, clock.GetTimestamp() + (long)(Cooldown.TotalSeconds * clock.TimestampFrequency));
                feed.Reset();
                heard(this, phrase);
                break;
            }
        }
    }

    public void Dispose() => stop.Cancel();
}
