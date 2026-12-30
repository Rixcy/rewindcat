using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Reelback;

// A timeline refers to a library ID or a token from a native file selection.
// Never interpret a file name, draft field or segment from the page as a path.
internal sealed class EditorSession(IDesktop desktop, Media media, string data, string folder, bool censor,
    Action<object> send, CutExports exports) : IDisposable
{
    private sealed record Draft(JsonElement Project, Dictionary<string, string> Imports);
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".mkv", ".webm", ".avi", ".wmv", ".flv", ".m4v", ".ts", ".mts", ".m2ts", ".mpg", ".mpeg", ".3gp",
        ".mp3", ".wav", ".m4a", ".aac", ".flac", ".ogg", ".opus", ".wma", ".aiff", ".aif", ".ac3",
    };
    private readonly string drafts = Path.Combine(data, "Edits", Key(folder));
    private readonly string presets = Path.Combine(data, "Edits", "presets.json");
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim previews = new(2), conversions = new(1);
    private readonly List<Media.Job> copies = [];
    private Dictionary<string, string> imports = [];
    private string draft = "";
    private string destination = Path.Combine(folder, "Exports");

    private static string Key(string name) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)));

    private static void Store(string file, object value)
    {
        string json = JsonSerializer.Serialize(value, Preferences.Json);
        if (json.Length > 2_000_000) throw new IOException("This draft is too large. Remove unused media from the editor.");
        File.WriteAllText(file + ".tmp", json);
        File.Move(file + ".tmp", file, true);
    }

    private object Open(string? anchor)
    {
        Directory.CreateDirectory(drafts);
        if (anchor != null) Clip.Find(folder, anchor);
        // Editor always returns to the standalone timeline. Edit on a replay
        // has its own draft so it can't displace a cut made from imports.
        draft = Path.Combine(drafts, Key(anchor ?? "") + ".json");
        var saved = File.Exists(draft) ? JsonSerializer.Deserialize<Draft>(File.ReadAllText(draft), Preferences.Json) : null;
        imports = saved?.Imports ?? [];
        List<string> missing = [];
        if (saved != null)
        {
            foreach (var item in saved.Project.GetProperty("media").EnumerateArray())
            {
                string id = item.GetProperty("path").GetString()!;
                try { Resolve(id); }
                catch (IOException) { missing.Add(id); }
            }
        }
        var destinationFile = Path.Combine(drafts, "destination.json");
        if (File.Exists(destinationFile) && JsonSerializer.Deserialize<string>(File.ReadAllText(destinationFile)) is { } path
            && Settings.Local(path)) destination = path;
        return new
        {
            anchor, project = saved?.Project, missing, destination,
            presets = File.Exists(presets) ? JsonSerializer.Deserialize<JsonElement?>(File.ReadAllText(presets)) : null,
            runs = exports.Runs,
        };
    }

    private void Save(JsonElement project)
    {
        var keep = new Dictionary<string, string>();
        foreach (var item in project.GetProperty("media").EnumerateArray())
        {
            string id = item.GetProperty("path").GetString()!;
            if (imports.TryGetValue(id, out string? path)) keep[id] = path;
        }
        // Undo can still refer to a removed import until the editor closes.
        Store(draft, new Draft(project, keep));
    }

    public string[] Grant(string[] files)
    {
        if (files.Length > 64) throw new ArgumentException("Import up to 64 files at once.");
        List<string> ids = [];
        foreach (string path in files.Distinct())
        {
            if (!Extensions.Contains(Path.GetExtension(path)) || !Settings.Local(path)) continue;
            string id = Key(path);
            imports[id] = path;
            ids.Add(id);
        }
        if (files.Length > 0 && ids.Count == 0) throw new IOException("Choose local video or audio files.");
        return [.. ids];
    }

    private string Resolve(string id)
    {
        if (!imports.TryGetValue(id, out var path)) return Clip.Find(folder, id).Video;
        if (Key(path) != id || !Settings.Local(path) || !File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"{Path.GetFileName(path)} is missing. Restore the original file or remove it from your cut.");
        return path;
    }

    private CutSegment[] Segments(JsonElement segments, Dictionary<string, Cue[]?>? transcripts) => [.. segments.EnumerateArray().Select(item =>
    {
        var part = item.Deserialize<CutSegment>(Preferences.Json)!;
        Cue[]? cues = null;
        if (transcripts != null && !imports.ContainsKey(part.Path) && !transcripts.TryGetValue(part.Path, out cues))
            transcripts[part.Path] = cues = Clip.Find(folder, part.Path).Cues(data);
        return part with { Path = Resolve(part.Path), Cues = cues };
    })];

    public async Task<object?> Command(JsonElement message, string method)
    {
        var token = lifetime.Token;
        switch (method)
        {
            case "open": return Open(message.GetProperty("anchor").GetString());
            case "store": Save(message.GetProperty("project")); return null;
            case "presets": Store(presets, message.GetProperty("presets")); return null;
            case "pick": case "paste": return Grant(desktop.MediaFiles(method == "paste"));
            case "destination":
                if (desktop.ChooseFolder(destination) is { } choice)
                {
                    if (!Settings.Local(choice)) throw new ArgumentException("Choose a folder on this computer.");
                    Store(Path.Combine(drafts, "destination.json"), choice);
                    destination = choice;
                }
                return destination;
            case "render":
                // Read each transcript once, as it is when the user exports.
                var transcripts = censor || message.GetProperty("transcribe").GetBoolean() || message.GetProperty("burn").GetBoolean()
                    ? new Dictionary<string, Cue[]?>() : null;
                await exports.Start(message, Segments(message.GetProperty("video"), transcripts),
                    Segments(message.GetProperty("audio"), transcripts), folder, destination, censor);
                return null;
            case "cancel": case "copy": case "reveal": case "clear":
                exports.Action(method, message.GetProperty("id").GetString()!);
                return null;
        }

        string id = message.GetProperty("path").GetString()!;
        string file = Resolve(id);
        if (method == "url")
        {
            if (Path.GetExtension(file).ToLowerInvariant() is not (".mp4" or ".m4v" or ".m4a"))
                throw new IOException("Prepare this file for playback first.");
            return desktop.VideoUrl(file);
        }
        var slots = method == "proxy" ? conversions : previews;
        await slots.WaitAsync(token);
        try
        {
            switch (method)
            {
                case "describe":
                    var source = await Task.Run(() => media.Describe(file, token), token);
                    return new { path = id, name = Path.GetFileName(file), source.Duration, source.Video, source.Native,
                        source.Tracks, source.Burned, audio = source.Tracks.Length > 0 };
                case "thumb":
                    double time = message.GetProperty("time").GetDouble();
                    return await Task.Run(() => media.Thumbnail(file, time, token), token);
                case "wave":
                    int stream = message.GetProperty("stream").GetInt32();
                    return await Task.Run(() => media.Waveform(file, stream, token), token);
                case "proxy":
                    int? track = message.GetProperty("stream").Deserialize<int?>();
                    var progress = new Progress<double>(value =>
                    {
                        if (!token.IsCancellationRequested) send(new { type = "editProgress", path = id, stream = track, value });
                    });
                    var job = media.Begin();
                    try
                    {
                        string copy = await Task.Run(() => media.Proxy(job, file, track, ((IProgress<double>)progress).Report, token), token);
                        token.ThrowIfCancellationRequested();
                        var url = desktop.VideoUrl(copy);
                        copies.Add(job);
                        return url;
                    }
                    catch { job.Dispose(); throw; }
                default: throw new ArgumentException("Unknown edit command.");
            }
        }
        finally { slots.Release(); }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        desktop.ClearVideoUrls();
        foreach (var job in copies)
        {
            try { job.Dispose(); }
            catch (IOException) { } // WebView2 may still hold a decoder. Startup removes the job.
        }
        lifetime.Dispose();
    }
}
