using System.Text.Json;
using System.Text.RegularExpressions;

namespace Reelback;

// Keep the current batch in the tray process. Closing the editor releases its
// preview files without interrupting work or losing the Copy / Show actions.
internal sealed class CutExports(IDesktop desktop, Media media, string data, SemaphoreSlim processing,
    Action<object> send, Action refresh, CancellationToken lifetime)
{
    internal sealed class Run(string name, EditPreset preset)
    {
        internal readonly CancellationTokenSource Stop = new();
        internal readonly EditPreset Preset = preset;
        internal string? File;
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string Name { get; } = name;
        public string? FileName => Path.GetFileName(File);
        public long Bytes { get; set; }
        public int Height { get; set; }
        public double Fps { get; set; }
        public double? Progress { get; set; }
        public string? Error { get; set; }
        public string? Clip { get; set; }
        public bool Finished => File != null || Error != null;
    }

    public Run[] Runs { get; private set; } = [];
    public bool Busy => Runs.Any(r => !r.Finished);
    private void Update() => send(new { type = "editBatch", runs = Runs });

    public void Action(string action, string id)
    {
        if (action == "clear" && !Busy) { Runs = []; Update(); return; }
        var run = Runs.Single(r => r.Id == id);
        if (action == "cancel")
        {
            if (run.Finished) return;
            run.Stop.Cancel();
            if (run.Progress == null)
            {
                run.Error = "Cancelled";
                Update();
            }
            return;
        }
        if (!File.Exists(run.File) || File.GetAttributes(run.File).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("The exported file has moved or been deleted.");
        if (action == "copy") desktop.Copy(run.File, true);
        else desktop.Reveal(run.File);
    }

    internal static string Name(string? value)
    {
        string name = Regex.Replace(value ?? "", @"[^\p{L}\p{N} ._()-]", "_").Trim(' ', '.');
        if (name.Length is < 1 or > 56) throw new ArgumentException("Use 1 to 56 characters for the name.");
        return name;
    }

    public async Task Start(JsonElement message, CutSegment[] video, CutSegment[] audio, string folder, string destination, bool censor)
    {
        if (Busy) throw new InvalidOperationException("Wait for the current export to finish or cancel it first.");
        bool library = message.GetProperty("library").GetBoolean();
        bool transcribe = message.GetProperty("transcribe").GetBoolean();
        bool burn = message.GetProperty("burn").GetBoolean();
        string title = Name(message.GetProperty("name").GetString());
        var presets = message.GetProperty("presets");
        if (!library && presets.GetArrayLength() is < 1 or > 12) throw new ArgumentException("Choose up to 12 presets.");
        Runs = library ? [new(title, new("mp4", null, null, "high", null))] :
            [.. presets.EnumerateArray().Select(p => new Run(Name(p.GetProperty("name").GetString()), p.Deserialize<EditPreset>(Preferences.Json)!))];
        Update();
        foreach (var run in Runs)
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime, run.Stop.Token);
            var token = cancel.Token;
            try
            {
                await processing.WaitAsync(token);
                try
                {
                    using var job = media.Begin();
                    run.Progress = 0;
                    Update();
                    IProgress<double> progress = new Progress<double>(value =>
                    {
                        if (run.Finished || token.IsCancellationRequested) return;
                        run.Progress = value;
                        Update();
                    });
                    bool captions = burn && run.Preset.Format != "m4a";
                    var result = await Task.Run(() => media.Render(job, video, audio, run.Preset, transcribe, captions, censor, progress.Report, token), token);
                    token.ThrowIfCancellationRequested();
                    var clip = library ? Clip.New(folder, DateTime.Now, title) : null;
                    string path = clip?.Video ?? ExportPath(destination, title + " - " + run.Name, Path.GetExtension(result.File));
                    run.Bytes = new FileInfo(result.File).Length;
                    run.Height = result.Height;
                    run.Fps = result.Fps;
                    File.Move(result.File, path);
                    run.File = path;
                    run.Clip = clip?.Id;
                    if (transcribe && result.Cues != null)
                    {
                        if (clip != null) clip.WriteTranscript(data, result.Cues);
                        else
                        {
                            using var text = new StreamWriter(new FileStream(Path.ChangeExtension(path, ".txt"), FileMode.CreateNew, FileAccess.Write));
                            text.Write(Cue.Transcript(result.Cues));
                        }
                    }
                }
                finally { processing.Release(); }
            }
            catch (OperationCanceledException) { run.Error = "Cancelled"; }
            catch (Exception e) { run.Error = (run.File == null ? "" : "Media saved. ") + e.Message; }
            finally
            {
                run.Stop.Dispose();
                Update();
                if (run.Clip != null) refresh();
            }
        }
    }

    private static string ExportPath(string folder, string stem, string extension)
    {
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, stem + extension);
        for (int n = 2; File.Exists(path) || File.Exists(Path.ChangeExtension(path, ".txt")); n++)
            path = Path.Combine(folder, $"{stem} ({n}){extension}");
        return path;
    }
}
