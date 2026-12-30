using System.Text.Json;
using System.Text.RegularExpressions;

namespace Reelback;

internal sealed record RunningApp(string Name, int Pid, long Window)
{
    public string? Executable { get; init; }

    public bool Matches(string name) => string.Equals(Name, name, StringComparison.OrdinalIgnoreCase)
        || string.Equals(Executable, name, StringComparison.OrdinalIgnoreCase);
}

internal interface IDesktop
{
    string Downloads { get; }
    bool OpenAtLogin { get; set; }
    bool RegisterShortcut(string shortcut);
    void ClipSaved(int count);
    void OpenVideo(string file);
    void InstallUpdate(string installer);
    RunningApp? CurrentWindow(RunningApp? previous);
    RunningApp[] Applications(string[]? audioNames = null);
    bool AppAudioSupported { get; }
    IDisposable CaptureVideo(RunningApp? app, Action<byte[], bool> write, Action<string> failed);
    IDisposable CaptureAudio(RunningApp? app, bool mic, Action<byte[]> write, Action<string> failed);
    void Tray(string label, bool running, bool canSave, bool applications);
    void Show();
    void Send(string message);
    string? ChooseFolder(string current);
    string[] MediaFiles(bool paste);
    void Reveal(string path);
    void Copy(string value, bool file);
    string VideoUrl(string file);
    void ClearVideoUrls();
}

// A missing Enabled is the first run. Neither a fresh install nor a damaged
// preferences file should silently authorize capture.
internal sealed record Settings(string Folder, string Shortcut, int Seconds = 120, bool SystemAudio = true,
    bool Mic = false, bool Transcribe = true, bool Burn = false, bool? Enabled = null)
{
    public const int MaxApps = 3;
    public bool AutoUpdates { get; init; } = true;
    // Old preferences without a watch list recorded the main display. Only
    // fresh setups opt into following the foreground window by default.
    public bool CurrentWindow { get; init; }
    // An empty watch list records nothing. Null can mean the entire display.
    public string[]? Applications { get; init; }
    public DateTimeOffset? PausedUntil { get; init; }
    public string[]? AudioApps { get; init; }
    public bool MatchAudio { get; init; }
    public bool SeparateTracks { get; init; } = true;
    // Isolated tracks to leave out of automatic transcripts and captions.
    public string[]? SkipTracks { get; init; }
    public string ExportFormat { get; init; } = "discord";
    public bool CensorSwearing { get; init; }
    public const int MaxPhrases = 5, MaxPhraseLength = 60, MaxPhraseWords = 8;
    public bool VoiceTrigger { get; init; }
    public string[] VoicePhrases { get; init; } = ["Jarvis, clip it", "clip that"];
    // Listen only to inputs this replay already captures on their own. The
    // system mix isn't one of them: a game or a song could say the phrase.
    public bool VoiceMic { get; init; } = true;
    public string[]? VoiceApps { get; init; }
    // Null saves the full replay.
    public int? VoiceSeconds { get; init; } = 30;
    private string[] IsolatedApps => AudioApps ?? (MatchAudio ? Applications : null) ?? [];

    // An app can be watched by its executable but recorded under its display name.
    public bool Skips(AudioTrack track) => SkipTracks is { } names
        && (names.Contains(track.Name, StringComparer.OrdinalIgnoreCase) || names.Contains(track.Executable, StringComparer.OrdinalIgnoreCase));

    public bool SameCapture(Settings next) => Seconds == next.Seconds && SystemAudio == next.SystemAudio
        && Mic == next.Mic && MatchAudio == next.MatchAudio && CurrentWindow == next.CurrentWindow
        && (Applications == null) == (next.Applications == null)
        && (AudioApps ?? []).SequenceEqual(next.AudioApps ?? [], StringComparer.OrdinalIgnoreCase);

    public bool SameVoice(Settings next) => VoiceTrigger == next.VoiceTrigger && VoiceMic == next.VoiceMic
        && VoicePhrases.SequenceEqual(next.VoicePhrases)
        && (VoiceApps ?? []).SequenceEqual(next.VoiceApps ?? [], StringComparer.OrdinalIgnoreCase);

    public void Validate()
    {
        if (CurrentWindow && Applications != null) throw new ArgumentException("Choose one video source mode.");
        static bool Unnamed(string n) => string.IsNullOrWhiteSpace(n) || n.Length > 80 || n != n.Trim() || n.Any(char.IsControl)
            || n.Contains('/') || n.Contains('\\');
        if (PausedUntil != null && (Enabled != false || Applications == null))
            throw new ArgumentException("Only paused application capture can have a resume time.");
        foreach (var names in new[] { Applications is [] ? null : Applications, AudioApps, VoiceApps })
        {
            if (names == null) continue;
            if (names.Length is < 1 or > MaxApps || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length
                || names.Any(Unnamed))
                throw new ArgumentException($"Choose between 1 and {MaxApps} distinct application names.");
        }
        if (SkipTracks is { } skip && (skip.Length > MaxApps + 1 || skip.Any(Unnamed)))
            throw new ArgumentException("Choose tracks from the audio you record.");
        if (MatchAudio && (Applications == null || AudioApps != null) || SystemAudio && (MatchAudio || AudioApps != null))
            throw new ArgumentException("Choose one computer audio mode.");
        ValidateVoice();
        if (ExportFormat is not ("discord" or "mp4" or "mov" or "mkv" or "m4a"))
            throw new ArgumentException("Choose a default export format.");
        if (Seconds is not (30 or 60 or 120 or 300)) throw new ArgumentException("Choose a replay length.");
        if (string.IsNullOrEmpty(Shortcut) || !Regex.IsMatch(Shortcut,
            @"^(?=.*(?:Ctrl|Cmd|Alt)\+)(?:Ctrl\+)?(?:Cmd\+)?(?:Alt\+)?(?:Shift\+)?(?:[A-Z0-9]|F(?:[1-9]|1[0-2]))\z")
            || (!OperatingSystem.IsMacOS() && Shortcut.Contains("Cmd+")))
            throw new ArgumentException("Use a letter, number or function key with a modifier.");
        if (!Local(Folder))
            throw new ArgumentException("Choose a folder on this computer.");
    }

    private void ValidateVoice()
    {
        if (VoicePhrases is not { Length: >= 1 and <= MaxPhrases })
            throw new ArgumentException($"Add between 1 and {MaxPhrases} voice phrases.");
        var phrases = new HashSet<string>();
        foreach (string phrase in VoicePhrases)
        {
            if (phrase == null || phrase.Length > MaxPhraseLength || phrase != phrase.Trim() || phrase.Any(char.IsControl))
                throw new ArgumentException($"Use up to {MaxPhraseLength} characters for a voice phrase.");
            // A very short sound matches by accident, and a long sentence
            // doesn't fit in the few seconds Rewind Cat listens to.
            string words = VoicePhrase.Normalize(phrase);
            if (words.Length < 4 || words.Split(' ').Length > MaxPhraseWords)
                throw new ArgumentException($"Use 1 to {MaxPhraseWords} words with at least 4 letters for a voice phrase.");
            if (!phrases.Add(words)) throw new ArgumentException("Each voice phrase must be different.");
        }
        if (VoiceSeconds is not (null or 30 or 60 or 120)) throw new ArgumentException("Choose how much a voice phrase saves.");
        if (VoiceApps?.Except(IsolatedApps, StringComparer.OrdinalIgnoreCase).Any() == true)
            throw new ArgumentException("Listen only to apps whose audio you record.");
        if (VoiceTrigger && !(VoiceMic && Mic) && VoiceApps == null)
            throw new ArgumentException("Choose the microphone or an app for the voice trigger.");
    }

    internal static bool Local(string path) => Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\")
        && !path.StartsWith("//") && new DriveInfo(path).DriveType != DriveType.Network;
}

internal sealed class Preferences(string data, string downloads)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string file = Path.Combine(data, "settings.json");
    public string DefaultFolder => Path.Combine(downloads, "Rewind Cat");

    public Settings Read()
    {
        if (File.Exists(file))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<Settings>(File.ReadAllText(file), Json);
                saved?.Validate();
                if (saved != null) return saved;
            }
            catch (Exception e) when (e is JsonException or IOException or ArgumentException or UnauthorizedAccessException)
            {
                // Fall through to setup, with recording off.
            }
        }
        return new(DefaultFolder, OperatingSystem.IsMacOS() ? "Cmd+Shift+9" : "Ctrl+Shift+9") { CurrentWindow = true };
    }

    public void Write(Settings settings)
    {
        Directory.CreateDirectory(data);
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(settings, Json));
        File.Move(file + ".tmp", file, true);
    }
}
