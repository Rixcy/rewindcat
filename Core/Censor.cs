using System.Text.RegularExpressions;
using Whisper.net;

namespace Reelback;

// Offsets use UTF-16, like the text in the player. Times are on the clip's
// clock, including a small margin for consonants at the edges of a token.
internal readonly record struct Word(int Offset, int Length, int Start, int End, bool Estimated = false);

internal static class Censor
{
    // Whisper can place the start after the first consonant and FFmpeg
    // applies the mute on the next audio frame. Keep the tail shorter so
    // the next word keeps its first consonant.
    internal const int LeadMs = 140, TailMs = 40;

    private static readonly HashSet<string> Swears = new(StringComparer.OrdinalIgnoreCase)
    {
        "arse", "arsehole", "arseholes", "ass", "asses", "asshole", "assholes", "badass",
        "bastard", "bastards", "bitch", "bitches", "bitching", "bloody", "bollocks", "bullshit",
        "cock", "cocks", "cocksucker", "cocksuckers", "crap", "crappy", "cunt", "cunts",
        "damn", "damned", "dammit", "dick", "dicks", "dickhead", "dickheads", "dumbass",
        "fuck", "fucks", "fucked", "fucker", "fuckers", "fuckin", "fucking", "fuckhead", "fuckface",
        "goddamn", "goddamned", "goddammit", "hell", "horseshit", "jackass", "jackasses",
        "motherfucker", "motherfuckers", "motherfuckin", "motherfucking", "piss", "pissed", "pissing",
        "prick", "pricks", "pussy", "shit", "shits", "shitting", "shitty", "shithead", "shitheads",
        "shitshow", "smartass", "sonofabitch", "twat", "twats", "wanker", "wankers", "whore", "whores",
    };

    public static bool Swear(string text, Word word) => Swears.Contains(text.Substring(word.Offset, word.Length)
        .Split('\'', '’')[0]);

    public static Word[] Words(Cue cue, WhisperToken[]? tokens = null, int origin = 0)
    {
        if (cue.Timing != null) return cue.Timing;
        // One word can span several Whisper tokens. Ignore control tokens,
        // which aren't in the transcript, and match repeated words in order.
        var parts = new List<Word>();
        int cursor = 0;
        foreach (var token in tokens ?? [])
        {
            string? part = token.Text?.Trim();
            if (string.IsNullOrEmpty(part)) continue;
            int offset = cue.Text.IndexOf(part, cursor, StringComparison.Ordinal);
            if (offset < 0) continue;
            cursor = offset + part.Length;
            parts.Add(new(offset, part.Length, origin + (int)token.Start * 10, origin + (int)token.End * 10));
        }

        int Estimate(int index) => cue.Start + (int)((long)(cue.End - cue.Start) * index / cue.Text.Length);
        var words = new List<Word>();
        foreach (Match match in Regex.Matches(cue.Text, @"[\p{L}\p{M}\p{N}_]+(?:['’][\p{L}\p{M}\p{N}_]+)*"))
        {
            int left = match.Index, right = left + match.Length;
            int start = cue.End, end = cue.Start;
            foreach (var part in parts)
            {
                if (part.Offset >= right || part.Offset + part.Length <= left) continue;
                start = Math.Min(start, part.Start);
                end = Math.Max(end, part.End);
            }
            // Older TXT files, edited lines and occasional zero-length tokens
            // only have line times. Keep the estimate within that line.
            bool estimated = end <= start || end <= cue.Start || start >= cue.End;
            if (estimated) (start, end) = (Estimate(left), Estimate(right));
            words.Add(new(left, match.Length, Math.Max(0, Math.Max(cue.Start, start) - LeadMs), Math.Min(cue.End, end) + TailMs, estimated));
        }
        // A final punctuation token can carry part of the last syllable.
        // Cover that sound without replacing the punctuation in the text.
        if (words.Count > 0 && parts.Count > 0)
        {
            var last = words[^1];
            var tail = parts[^1];
            if (tail.Offset >= last.Offset + last.Length && tail.End > tail.Start)
                words[^1] = last with { End = Math.Max(last.End, Math.Min(cue.End, tail.End)) };
        }
        return [.. words];
    }

    // Recover timing for older transcripts without replacing corrections or
    // bringing back deleted lines. Only borrow times from the same speaker.
    public static Cue[] Align(Cue[] saved, IReadOnlyList<Cue> speech)
    {
        var lines = speech.ToLookup(c => (c.Start, c.End, c.Speaker));
        return [.. saved.Select(cue =>
        {
            if (cue.Timing != null && !cue.Timing.Any(w => w.Estimated)) return cue;
            var heard = lines[(cue.Start, cue.End, cue.Speaker)].FirstOrDefault();
            if (heard == cue) return heard;
            var words = Words(cue);
            if (heard?.Timing is { } times && times.Length == words.Length)
                words = [.. words.Select((w, i) => w with { Start = times[i].Start, End = times[i].End, Estimated = true })];
            return cue with { Timing = words };
        })];
    }

    // A null selection means automatic filtering. A manual pick addresses a
    // particular occurrence, never all instances of the same spelling.
    public static (Cue[] Cues, List<Word> Muted) Apply(IReadOnlyList<Cue> cues, HashSet<(int Line, int Offset)>? picks = null)
    {
        var result = cues.ToArray();
        var muted = new List<Word>();
        for (int i = 0; i < cues.Count; i++)
        {
            var cue = cues[i];
            var words = Words(cue);
            char[]? text = null;
            var kept = new List<Word>();
            foreach (var word in words)
            {
                if (picks?.Contains((i, word.Offset)) ?? Swear(cue.Text, word))
                {
                    text ??= cue.Text.ToCharArray();
                    text.AsSpan(word.Offset, word.Length).Fill('*');
                    if (word.End > word.Start) muted.Add(word);
                }
                else kept.Add(word);
            }
            if (text != null) result[i] = cue with { Text = new string(text), Timing = [.. kept] };
        }
        if (picks != null && (muted.Count == 0 || muted.Count != picks.Count))
            throw new ArgumentException("Select words from the current transcript.");
        return (result, muted);
    }
}
