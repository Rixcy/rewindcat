using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Reelback;

// AppKit owns the main thread. Bring async continuations back to that same
// queue, just as WindowsFormsSynchronizationContext does on Windows.
internal sealed class MacContext : SynchronizationContext
{
    private delegate void Dispatch(nint context);
    [DllImport("ReelbackNative")] private static extern void rb_post(Dispatch invoke, nint context);
    private static readonly Dispatch Run = context =>
    {
        var handle = GCHandle.FromIntPtr(context);
        var action = (Action)handle.Target!;
        handle.Free();
        action();
    };

    public override void Post(SendOrPostCallback d, object? state)
    {
        var handle = GCHandle.Alloc((Action)(() => d(state)));
        rb_post(Run, GCHandle.ToIntPtr(handle));
    }
}

internal sealed class Mac : IDesktop
{
    private delegate int Event(string type, string value);
    private delegate void Packet(int generation, int kind, nint bytes, int count);
    [DllImport("ReelbackNative")] private static extern void rb_run(Event emit);
    [DllImport("ReelbackNative")] private static extern string rb_call(string type, string value = "");
    [DllImport("ReelbackNative")] private static extern void rb_start(int generation, int kind, int pid, long window, Packet output);

    private static Controller app = null!;
    private static readonly ConcurrentDictionary<int, Session> sessions = new();
    private static int generation;
    private static readonly Packet Output = (id, kind, bytes, count) =>
    {
        if (!sessions.TryGetValue(id, out var current)) return;
        if (kind == 4) { current.Failed(Marshal.PtrToStringUTF8(bytes, count)!); return; }
        var data = GC.AllocateUninitializedArray<byte>(count);
        Marshal.Copy(bytes, data, 0, count);
        current.Write(data, kind == 1);
    };

    private sealed record Session(int Id, Action<byte[], bool> Write, Action<string> Failed) : IDisposable
    {
        public void Dispose()
        {
            if (sessions.TryRemove(Id, out _)) rb_call("stop", Id.ToString());
        }
    }

    public RunningApp[] Applications(string[]? audioNames = null) => JsonSerializer.Deserialize<RunningApp[]>(rb_call("applications"), Preferences.Json)!;
    public RunningApp? CurrentWindow(RunningApp? previous) => JsonSerializer.Deserialize<RunningApp>(
        rb_call("current", $"{previous?.Pid}:{previous?.Window}"), Preferences.Json);
    public bool AppAudioSupported => true;
    public IDisposable CaptureVideo(RunningApp? app, Action<byte[], bool> write, Action<string> failed) =>
        Capture(app, 0, write, failed);
    public IDisposable CaptureAudio(RunningApp? app, bool mic, Action<byte[]> write, Action<string> failed) =>
        Capture(app, mic ? 2 : 1, (data, _) => write(data), failed);

    private static Session Capture(RunningApp? target, int kind, Action<byte[], bool> write, Action<string> failed)
    {
        var current = new Session(++generation, write, failed);
        sessions[current.Id] = current;
        rb_start(current.Id, kind, target?.Pid ?? 0, target?.Window ?? 0, Output);
        return current;
    }

    public string Downloads => rb_call("downloads");
    public bool OpenAtLogin
    {
        get => rb_call("login") == "1";
        set
        {
            var error = rb_call("login", value ? "1" : "0");
            if (error != "") throw new InvalidOperationException(error);
        }
    }
    public bool RegisterShortcut(string shortcut) => rb_call("shortcut", shortcut) == "1";
    public void ClipSaved(int count) => rb_call("saved", count.ToString());
    public void OpenVideo(string file)
    {
        if (rb_call("play", file) != "1") throw new IOException("Could not open the clip in your video player.");
    }
    public void InstallUpdate(string installer)
    {
        if (rb_call("install", installer) != "1") throw new IOException("Could not open the disk image.");
    }
    public void Tray(string label, bool running, bool canSave, bool applications) =>
        rb_call("tray", $"{(running ? 1 : 0)}{(canSave ? 1 : 0)}{(applications ? 1 : 0)}{label}");
    public void Show() => rb_call("show");
    public void Send(string message) => rb_call("send", message);
    public string? ChooseFolder(string current) => rb_call("choose", current) is { Length: > 0 } s ? s : null;
    public string[] MediaFiles(bool paste) => JsonSerializer.Deserialize<string[]>(rb_call(paste ? "paste" : "import"))!;
    public void Reveal(string path) => rb_call("reveal", path);
    public void Copy(string value, bool file) => rb_call(file ? "copy-file" : "copy-text", value);
    public string VideoUrl(string file) => rb_call("video", file);
    public void ClearVideoUrls() => rb_call("clear");

    private static int OnEvent(string type, string value)
    {
        switch (type)
        {
            case "launch":
                var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "Reelback");
                var tools = AppContext.BaseDirectory;
                app = new Controller(new Mac(), data, new Media(tools, Path.Combine(tools, "../Resources"), Path.Combine(data, "Work")), updates: new(data));
                app.Launch(value == "login");
                app.Listen(AppContext.BaseDirectory);
                break;
            case "command": _ = app.Command(value); break;
            case "open-last": app.OpenLastClip(); break;
            case "drop":
                using (var json = JsonDocument.Parse(value))
                {
                    var drop = json.RootElement;
                    app.Drop(drop.GetProperty("paths").Deserialize<string[]>()!, drop.GetProperty("x").GetDouble(), drop.GetProperty("y").GetDouble());
                }
                break;
            case "hidden": app.Hidden(); break;
            case "sleep": app.Suspend(value == "1"); break;
            case "busy": return app.Busy ? 1 : 0;
            case "quit": app.Dispose(); break;
        }
        return 0;
    }

    public static void Main()
    {
        SynchronizationContext.SetSynchronizationContext(new MacContext());
        rb_run(OnEvent);
    }
}
