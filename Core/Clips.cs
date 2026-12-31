using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Reelback;

internal sealed record ClipEntry(string Id, long Bytes, bool HasText);
internal sealed record ClipMatch(Clip Clip, long Bytes, bool HasText, Cue[] Cues);

internal sealed record Clip(string Folder, string Id)
{
    public const long MaxTranscriptBytes = 1_000_000;
    private const string Prefix = "Rewind Cat ";
    private const string LegacyPrefix = "Reelback ";
    private const string Stamp = "yyyy-MM-dd HH.mm.ss.fff";
    private static string TimestampAndSource(string id) =>
        id.StartsWith(Prefix, StringComparison.Ordinal) ? id[Prefix.Length..] :
        id.StartsWith(LegacyPrefix, StringComparison.Ordinal) ? id[LegacyPrefix.Length..] : "";
    public string Video => Path.Combine(Folder, Id + ".mp4");
    public string Text => Path.Combine(Folder, Id + ".txt");
    public bool HasText => Regular(Text);
    public string? Source
    {
        get
        {
            var value = TimestampAndSource(Id);
            int start = Stamp.Length + " - ".Length;
            return value.Length > start ? value[start..] : null;
        }
    }

    public static Clip New(string folder, DateTime now, string? application = null)
    {
        Directory.CreateDirectory(folder);
        string id = Prefix + now.ToString(Stamp, CultureInfo.InvariantCulture);
        if (application != null)
        {
            string name = Regex.Replace(application, @"[^\p{L}\p{N} ._()-]", "_");
            id += " - " + name[..Math.Min(name.Length, 56)];
        }
        var clip = new Clip(folder, id);
        for (int n = 2; File.Exists(clip.Video) || File.Exists(clip.Text); n++)
            clip = new(folder, id + (application == null ? " - " : " ") + $"({n})");
        return clip;
    }

    // A chosen folder can contain unrelated files. Never take a path, even
    // a relative one, from the web view or follow a link in the library.
    private static bool Regular(string path) => File.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
    private static bool Valid(string name)
    {
        var id = TimestampAndSource(name);
        return id.Length >= Stamp.Length
            && DateTime.TryParseExact(id.AsSpan(0, Stamp.Length), Stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            && (id.Length == Stamp.Length || Regex.IsMatch(id[Stamp.Length..], @"^ - [\p{L}\p{N} ._()-]{1,72}\z"));
    }

    public static Clip Find(string folder, string id)
    {
        var clip = new Clip(folder, id);
        if (!Valid(id) || !Regular(clip.Video)) throw new IOException("This clip is no longer in your save folder.");
        return clip;
    }

    // Agents get file names in replies. A label can itself end in .mp4, so try the ID first.
    public static Clip FindFile(string folder, string name)
    {
        try { return Find(folder, name); }
        catch (IOException) when (name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) { return Find(folder, name[..^4]); }
    }

    public static ClipEntry[] List(string folder)
    {
        if (!Directory.Exists(folder)) return [];
        var entries = new List<ClipEntry>();
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("Re*.mp4"))
        {
            string id = Path.GetFileNameWithoutExtension(file.Name);
            if (!Valid(id) || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            entries.Add(new(id, file.Length, new Clip(folder, id).HasText));
        }
        return [.. entries.OrderByDescending(e => TimestampAndSource(e.Id), StringComparer.Ordinal)];
    }

    public string Transcript()
    {
        if (!HasText) return "";
        if (new FileInfo(Text).Length > MaxTranscriptBytes) throw new IOException("This transcript is too large. Open the text file in your save folder.");
        return File.ReadAllText(Text);
    }

    // Null means there is no timed transcript. An empty one is still an
    // answer: nobody spoke, or the user deleted every line.
    public Cue[]? Cues(string? data = null, string? text = null)
    {
        text ??= Transcript();
        Cue[] cues = [.. Cue.Parse(text)];
        if (cues.Length == 0) return text.StartsWith(Cue.Silence, StringComparison.Ordinal) ? [] : null;
        if (data == null) return cues;
        try
        {
            string path = TimingFile(data);
            if (Regular(path) && new FileInfo(path).Length <= 8_000_000
                && JsonSerializer.Deserialize<Dictionary<string, Word[]>>(File.ReadAllText(path)) is { } times)
            {
                for (int i = 0; i < cues.Length; i++)
                {
                    var cue = cues[i];
                    if (times.TryGetValue(Key(Cue.Transcript([cue])), out var words) && words != null
                        && words.All(w => w.Offset >= 0 && w.Length > 0 && w.Offset <= cue.Text.Length - w.Length
                            && w.Start >= Math.Max(0, cue.Start - Censor.LeadMs) && w.Start <= w.End && w.End <= cue.End + Censor.TailMs))
                        cues[i] = cue with { Timing = words };
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return cues;
    }

    // TXT stays human-readable and portable. Keep only numeric word positions
    // in app data, keyed per line so a correction invalidates just that line.
    private static string Key(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private string TimingFile(string data) => Path.Combine(data, "Words", Key(Video) + ".json");
    public string Revision(string text) => Key($"{Video}:{File.GetLastWriteTimeUtc(Video).Ticks}:{text}");
    public string TriggerKey => Key(Video);

    public void WriteTranscript(string data, IReadOnlyList<Cue> cues)
    {
        using (var file = new StreamWriter(new FileStream(Text, FileMode.CreateNew, FileAccess.Write)))
            file.Write(Cue.Transcript(cues));
        CacheTiming(data, cues);
    }

    public void CacheTiming(string data, IReadOnlyList<Cue> cues)
    {
        try
        {
            var times = new Dictionary<string, Word[]>();
            foreach (var cue in cues)
                if (cue.Timing != null) times[Key(Cue.Transcript([cue]))] = cue.Timing;
            if (times.Count == 0) return;
            string path = TimingFile(data);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(times));
            File.Move(path + ".tmp", path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // Optional cache.
    }

    // Reword a line, or delete it if text is null. Match the line the user
    // saw, in case the file has changed outside Rewind Cat since then.
    public void Edit(Cue cue, string? text)
    {
        if (!HasText) throw new IOException("This transcript is no longer in your save folder.");
        string edited = Cue.Edit(Transcript(), cue, text);
        // Rename a finished file over the old one. A failed write can't lose
        // the transcript, and a link swapped in meanwhile isn't followed.
        string draft = Path.Combine(Folder, $".{Id}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new StreamWriter(new FileStream(draft, FileMode.CreateNew, FileAccess.Write))) file.Write(edited);
            File.Move(draft, Text, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            File.Delete(draft);
            throw new IOException("Could not save this transcript. Check that you can change files in your save folder.", e);
        }
    }
}

internal sealed class ClipIndex
{
    private readonly record struct CachedCues(long WriteTicks, long Length, Cue[] Cues);

    private readonly Lock gate = new();
    private string? activeFolder;
    private readonly Dictionary<string, CachedCues> cache = new(StringComparer.Ordinal);
    internal int Loads { get; private set; }

    public void Clear()
    {
        lock (gate)
        {
            activeFolder = null;
            cache.Clear();
        }
    }

    public ClipMatch[] Search(string folder, string? query, string? app = null)
    {
        string needle = (query ?? "").Trim();
        string? appFilter = string.IsNullOrWhiteSpace(app) ? null : app.Trim();
        var entries = Clip.List(folder);
        var results = new List<ClipMatch>();
        var present = new HashSet<string>(entries.Length, StringComparer.Ordinal);

        lock (gate)
        {
            if (!string.Equals(activeFolder, folder, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                cache.Clear();
                activeFolder = folder;
            }

            foreach (var entry in entries)
            {
                present.Add(entry.Id);
                var clip = new Clip(folder, entry.Id);
                if (appFilter != null && !string.Equals(clip.Source, appFilter, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (needle.Length == 0)
                {
                    results.Add(new(clip, entry.Bytes, entry.HasText, []));
                    continue;
                }

                bool sourceMatch = clip.Source != null && clip.Source.Contains(needle, StringComparison.OrdinalIgnoreCase);
                Cue[] matchedCues = entry.HasText ? MatchCues(clip, needle) : RemoveAndEmpty(entry.Id);
                if (sourceMatch || matchedCues.Length > 0)
                    results.Add(new(clip, entry.Bytes, entry.HasText, matchedCues));
            }

            foreach (var stale in cache.Keys.Where(id => !present.Contains(id)).ToArray())
                cache.Remove(stale);
        }

        return [.. results];
    }

    private Cue[] RemoveAndEmpty(string id)
    {
        cache.Remove(id);
        return [];
    }

    private Cue[] MatchCues(Clip clip, string needle)
    {
        var cues = ReadCues(clip);
        if (cues.Length == 0) return [];
        List<Cue>? hits = null;
        foreach (var cue in cues)
        {
            if (cue.Text.Contains(needle, StringComparison.OrdinalIgnoreCase))
                (hits ??= []).Add(cue);
        }
        return hits == null ? [] : [.. hits];
    }

    private Cue[] ReadCues(Clip clip)
    {
        try
        {
            var info = new FileInfo(clip.Text);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Length > Clip.MaxTranscriptBytes)
                return RemoveAndEmpty(clip.Id);

            long ticks = info.LastWriteTimeUtc.Ticks;
            long length = info.Length;
            if (cache.TryGetValue(clip.Id, out var cached) && cached.WriteTicks == ticks && cached.Length == length)
                return cached.Cues;

            var cues = Cue.Parse(File.ReadAllText(clip.Text)).ToArray();
            Loads++;
            cache[clip.Id] = new(ticks, length, cues);
            return cues;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return RemoveAndEmpty(clip.Id);
        }
    }
}

internal sealed record Cue(int Start, int End, string Text, string? Speaker = null)
{
    // A cached alignment doesn't change line identity for edits or cuts.
    internal Word[]? Timing { get; init; }
    public bool Equals(Cue? other) => other != null && Start == other.Start && End == other.End
        && Text == other.Text && Speaker == other.Speaker;
    public override int GetHashCode() => HashCode.Combine(Start, End, Text, Speaker);

    public const string Silence = "No speech detected.";
    private static string Time(int ms) => TimeSpan.FromMilliseconds(ms).ToString(@"mm\:ss\.fff", CultureInfo.InvariantCulture);

    public static string Transcript(IReadOnlyList<Cue> cues) => cues.Count == 0 ? Silence + "\n" :
        string.Concat(cues.Select(c => $"[{Time(c.Start)} - {Time(c.End)}{Label(c.Speaker)}] {c.Text}\n"));

    // Keep the track name inside the time brackets. Speech, including in older
    // transcripts, can itself start with "Note:" or "[Music]".
    private static string Label(string? speaker) => speaker == null ? ""
        : " | " + Regex.Replace(speaker.Replace('[', '(').Replace(']', ')'), @"\p{Cc}+", " ").Trim();

    // Tracks share the clip's clock. Lines that start together keep track order.
    public static List<Cue> Merge(IEnumerable<(string? Speaker, IReadOnlyList<Cue> Cues)> tracks) =>
        [.. tracks.SelectMany(t => t.Cues.Select(c => c with { Speaker = t.Speaker })).OrderBy(c => c.Start)];

    public static IEnumerable<Cue> Parse(string text) => Lines(text).Select(line => line.Cue);

    // Replace just the one line. Someone may have added notes to the file.
    public static string Edit(string text, Cue cue, string? replacement)
    {
        if (replacement != null)
        {
            replacement = Regex.Replace(replacement, @"[\s\p{Cc}]+", " ").Trim();
            if (replacement.Length is < 1 or > 500) throw new ArgumentException("Use 1 to 500 characters for a transcript line.");
        }
        var line = Lines(text).FirstOrDefault(line => line.Cue == cue).Line
            ?? throw new IOException("This transcript has changed. Check the line and edit it again.");
        string before = text[..line.Index], after = text[(line.Index + line.Length)..];
        if (after.StartsWith('\n')) after = after[1..];
        text = before + (replacement == null ? "" : Transcript([cue with { Text = replacement }])) + after;
        return Parse(text).Any() ? text : Transcript([]) + text;
    }

    private static IEnumerable<(Match Line, Cue Cue)> Lines(string text)
    {
        static int Millis(string value) => (int)TimeSpan.ParseExact(value, @"mm\:ss\.fff", CultureInfo.InvariantCulture).TotalMilliseconds;
        foreach (Match match in Regex.Matches(text, @"(?m)^\[([0-5][0-9]:[0-5][0-9]\.[0-9]{3}) - ([0-5][0-9]:[0-5][0-9]\.[0-9]{3})(?: \| ([^\]\r\n]+))?\] (.+)$"))
        {
            int start = Millis(match.Groups[1].Value), end = Millis(match.Groups[2].Value);
            string speaker = match.Groups[3].Value.Trim();
            if (end > start) yield return (match, new(start, end, match.Groups[4].Value.Trim(), speaker.Length == 0 ? null : speaker));
        }
    }

    public static string Subtitles(IEnumerable<Cue> cues)
    {
        static string Stamp(int ms) => "00:" + Time(ms).Replace('.', ',');
        // SRT understands markup. A transcript is plain speech, including if
        // someone edited the sidecar in a text editor after transcription.
        static string Plain(string s) => s.Replace('<', '‹').Replace('>', '›').Replace('{', '(').Replace('}', ')').Replace('\\', '/');
        // Match the player, where your own voice stands out from the apps.
        static string Badge(string? speaker) => speaker == null ? ""
            : $"<b><font color=\"{(speaker == "Microphone" ? "#51e8c1" : "#ff88a1")}\">{Plain(speaker)}:</font></b> ";
        return string.Concat(cues.Select((c, index) =>
            $"{index + 1}\n{Stamp(c.Start)} --> {Stamp(c.End)}\n{Badge(c.Speaker)}{Plain(c.Text)}\n\n"));
    }
}
