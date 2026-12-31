using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Reelback;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        using var open = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Reelback.Open", out bool first);
        if (!first) { open.Set(); return; }
        ApplicationConfiguration.Initialize();
        using var desktop = new WindowsDesktop();
        var secondLaunch = ThreadPool.RegisterWaitForSingleObject(open, (_, _) =>
            desktop.BeginInvoke(desktop.OpenWindow), null, Timeout.Infinite, false);
        desktop.Launch(args.Contains("--login"));
        Application.Run();
        secondLaunch.Unregister(null);
    }
}

// A hidden top-level window receives hotkeys, power and session notifications.
// The library, including the WebView2 control, only lives while it is open.
internal sealed class WindowsDesktop : Form, IDesktop
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Reelback");
    private readonly string index = new Uri(Path.Combine(AppContext.BaseDirectory, "Web", "index.html")).AbsoluteUri;
    private readonly Controller app;
    private readonly Media media;
    private readonly Icon icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath)!;
    private readonly Icon paused = new(Path.Combine(AppContext.BaseDirectory, "Paused.ico"));
    private readonly NotifyIcon tray = new();
    private readonly ContextMenuStrip menu = new();
    private readonly ToolStripMenuItem label = new() { Enabled = false }, save = new("Save replay"), toggle = new();
    private readonly ToolStripMenuItem pause = new("Pause all capture");
    private string shortcut = "";
    private int shortcutId;
    private const int OpenId = 3;
    private string saveShortcut = "", openHint = "";
    private readonly ClipBanner banner = new();
    private bool asleep, locked;
    private Form? window;
    private WebView2? web;

    public WindowsDesktop()
    {
        ShowInTaskbar = false;
        WTSRegisterSessionNotification(Handle, 0);
        media = new(AppContext.BaseDirectory, AppContext.BaseDirectory, Path.Combine(data, "Work"));
        app = new Controller(this, data, media, updates: new(data));
        banner.Click += (_, _) => OpenLastClip();
        menu.Items.Add(label);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open Rewind Cat", null, (_, _) => OpenWindow());
        save.Click += async (_, _) => await app.Command("""{"type":"save"}""");
        toggle.Click += async (_, _) => await app.Command("""{"type":"toggle"}""");
        foreach (var (title, minutes) in new[] { ("For 15 minutes", 15), ("For 1 hour", 60), ("Until I resume", 0) })
            pause.DropDownItems.Add(title, null, async (_, _) => await app.Command(JsonSerializer.Serialize(new { type = "pause", minutes })));
        menu.Items.Add(save);
        menu.Items.Add(pause);
        menu.Items.Add(toggle);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit Rewind Cat", null, (_, _) =>
        {
            if (!app.Busy || MessageBox.Show("A clip is still saving or converting. Quit and interrupt the job?",
                "Rewind Cat", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                Application.ExitThread();
        });
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) OpenWindow(); };
        tray.Icon = paused;
        tray.Visible = true;
    }

    public void Launch(bool background)
    {
        app.Launch(background);
        app.Listen(AppContext.BaseDirectory);
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case 0x0312 when m.WParam == shortcutId: // WM_HOTKEY
                if (save.Enabled) _ = app.Command("""{"type":"save-shortcut"}""");
                break;
            case 0x0312 when m.WParam == OpenId:
                OpenLastClip();
                break;
            case 0x02b1 when m.WParam is 7 or 8: // WM_WTSSESSION_CHANGE
                locked = m.WParam == 7;
                app.Suspend(asleep || locked);
                break;
            case 0x0218 when m.WParam is 4 or 7 or 18: // WM_POWERBROADCAST
                asleep = m.WParam == 4;
                app.Suspend(asleep || locked);
                break;
        }
        base.WndProc(ref m);
    }

    public bool RegisterShortcut(string value)
    {
        if (value == shortcut) return true;
        int id = shortcutId == 1 ? 2 : 1;
        if (value.Length != 0)
        {
            var parts = value.Split('+');
            int key = parts[^1].Length == 1 ? parts[^1][0] : (int)Enum.Parse<Keys>(parts[^1]);
            int modifiers = 0x4000; // MOD_NOREPEAT
            foreach (var part in parts[..^1]) modifiers |= part switch { "Ctrl" => 2, "Alt" => 1, "Shift" => 4, _ => 0 };
            if (!RegisterHotKey(Handle, id, modifiers, key)) return false;
            // A save can finish after pause unregisters the save key. Leave it free for resume.
            saveShortcut = value;
        }
        if (shortcut.Length != 0) UnregisterHotKey(Handle, shortcutId);
        shortcutId = id;
        shortcut = value;
        save.ShortcutKeyDisplayString = value;
        return true;
    }

    public void ClipSaved(int count)
    {
        if (openHint == "")
        {
            foreach (char digit in "87")
            {
                if (saveShortcut == "Ctrl+Shift+" + digit || !RegisterHotKey(Handle, OpenId, 0x4000 | 2 | 4, digit)) continue;
                openHint = "   Ctrl+Shift+" + digit;
                break;
            }
        }
        banner.Display(count, openHint);
    }

    private void OpenLastClip()
    {
        banner.Hide();
        app.OpenLastClip();
    }

    public void OpenVideo(string file) => Process.Start(new ProcessStartInfo(file) { UseShellExecute = true })?.Dispose();

    public void InstallUpdate(string installer)
    {
        using var setup = Process.Start(new ProcessStartInfo(installer) { UseShellExecute = true });
        if (setup == null) throw new IOException("Could not launch Setup.");
        Application.ExitThread();
    }

    bool IDesktop.OpenAtLogin
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue("Reelback") is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue("Reelback", $"\"{Application.ExecutablePath}\" --login");
            else key.DeleteValue("Reelback", false);
        }
    }

    public string Downloads
    {
        get
        {
            Guid downloads = new("374DE290-123F-4565-9164-39C4925E467B");
            int hr = SHGetKnownFolderPath(ref downloads, 0, 0, out var path);
            try
            {
                return hr == 0 ? Marshal.PtrToStringUni(path)! :
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            }
            finally { Marshal.FreeCoTaskMem(path); }
        }
    }

    RunningApp[] IDesktop.Applications(string[]? audioNames) => WindowsApps.List(audioNames);
    RunningApp? IDesktop.CurrentWindow(RunningApp? previous) => WindowsApps.CurrentWindow(previous);
    bool IDesktop.AppAudioSupported => WindowsAudio.AppAudioSupported;

    IDisposable IDesktop.CaptureVideo(RunningApp? app, Action<byte[], bool> write, Action<string> failed) =>
        new WindowsCapture(media.FFmpeg, app, write, failed);

    IDisposable IDesktop.CaptureAudio(RunningApp? app, bool mic, Action<byte[]> write, Action<string> failed) =>
        new WindowsAudio(app, mic, write, failed);

    public void Tray(string title, bool running, bool canSave, bool applications)
    {
        string action = applications ? "Resume capture" : running ? "Pause and clear replay" : "Start replay";
        if (label.Text == title && canSave == save.Enabled && tray.Icon == (running ? icon : paused) && toggle.Text == action) return;
        var tooltip = "Rewind Cat · " + title;
        tray.Text = tooltip[..Math.Min(tooltip.Length, 127)];
        tray.Icon = running ? icon : paused;
        label.Text = title;
        save.Enabled = canSave;
        pause.Visible = applications && running;
        toggle.Visible = !applications || !running;
        toggle.Text = action;
    }

    void IDesktop.Show() => OpenWindow();

    public async void OpenWindow()
    {
        if (window != null)
        {
            if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
            window.Activate();
            return;
        }

        var form = new Form { Text = "Rewind Cat", Icon = icon, StartPosition = FormStartPosition.CenterScreen };
        var scale = DeviceDpi / 96f;
        var bounds = Screen.FromControl(this).WorkingArea;
        form.MinimumSize = new Size((int)(780 * scale), (int)(560 * scale));
        form.ClientSize = new Size(Math.Min(bounds.Width - 60, (int)(1100 * scale)), Math.Min(bounds.Height - 80, (int)(760 * scale)));
        var view = new WebView2
        {
            Dock = DockStyle.Fill, AllowExternalDrop = true,
            CreationProperties = new CoreWebView2CreationProperties
            {
                UserDataFolder = Path.Combine(data, "View"), IsInPrivateModeEnabled = true,
                AdditionalBrowserArguments = "--disable-background-networking --disable-sync",
            },
        };
        window = form;
        web = view;
        form.Controls.Add(view);
        form.FormClosed += (_, _) => { app.Hidden(); web = null; window = null; };
        form.Show();
        try
        {
            await view.EnsureCoreWebView2Async();
            if (view != web) return;
            var core = view.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.NavigationStarting += (_, e) => e.Cancel = e.Uri != index;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.WebMessageReceived += async (_, e) =>
            {
                if (view != web || e.Source != index) return;
                if (e.AdditionalObjects is { Count: > 0 } files)
                {
                    using var json = JsonDocument.Parse(e.WebMessageAsJson);
                    var drop = json.RootElement;
                    app.Drop([.. files.OfType<CoreWebView2File>().Select(f => f.Path)],
                        drop.GetProperty("x").GetDouble(), drop.GetProperty("y").GetDouble());
                }
                else await app.Command(e.WebMessageAsJson);
            };
            core.Navigate(index);
        }
        catch (Exception e)
        {
            if (view != web) return;
            MessageBox.Show(form, "Could not open the library. Check that Microsoft Edge WebView2 Runtime is installed.\n\n" + e.Message,
                "Rewind Cat", MessageBoxButtons.OK, MessageBoxIcon.Error);
            form.Close();
        }
    }

    public void Send(string message) => web?.CoreWebView2?.PostWebMessageAsJson(message);
    public string VideoUrl(string file) => new Uri(file).AbsoluteUri;
    public void ClearVideoUrls() { }

    public string[] MediaFiles(bool paste)
    {
        if (paste) return [.. Clipboard.GetFileDropList().Cast<string>()];
        using var dialog = new OpenFileDialog
        {
            Title = "Import videos and audio", Multiselect = true, CheckFileExists = true,
            Filter = "Videos and audio|*.mp4;*.mov;*.mkv;*.webm;*.avi;*.wmv;*.flv;*.m4v;*.ts;*.mts;*.m2ts;*.mpg;*.mpeg;*.3gp;*.mp3;*.wav;*.m4a;*.aac;*.flac;*.ogg;*.opus;*.wma;*.aiff;*.aif;*.ac3",
        };
        return dialog.ShowDialog(window) == DialogResult.OK ? dialog.FileNames : [];
    }

    public string? ChooseFolder(string current)
    {
        using var dialog = new FolderBrowserDialog { InitialDirectory = current, Description = "Save replays to", UseDescriptionForTitle = true };
        return dialog.ShowDialog(window) == DialogResult.OK ? dialog.SelectedPath : null;
    }

    public void Reveal(string path) => Process.Start("explorer.exe", (File.Exists(path) ? "/select," : "") + $"\"{path}\"")?.Dispose();

    public void Copy(string value, bool file)
    {
        if (file) Clipboard.SetFileDropList(new() { value });
        else Clipboard.SetText(value);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            app.Dispose();
            if (openHint != "") UnregisterHotKey(Handle, OpenId);
            banner.Dispose();
            WTSUnRegisterSessionNotification(Handle);
            window?.Dispose();
            tray.Dispose();
            menu.Dispose();
            icon.Dispose();
            paused.Dispose();
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(nint hWnd, int id, int modifiers, int vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint hWnd, int id);
    [DllImport("wtsapi32.dll")] private static extern bool WTSRegisterSessionNotification(nint hWnd, int flags);
    [DllImport("wtsapi32.dll")] private static extern bool WTSUnRegisterSessionNotification(nint hWnd);
    [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath(ref Guid id, int flags, nint token, out nint path);
}

// No taskbar entry, activation or WebView. The whole surface is clickable.
internal sealed class ClipBanner : Form
{
    private readonly System.Windows.Forms.Timer timeout = new() { Interval = 4000 };
    private string title = "", action = "";
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= 0x08000000 | 0x80; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            return parameters;
        }
    }

    public ClipBanner()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Color.FromArgb(25, 26, 39);
        Cursor = Cursors.Hand;
        timeout.Tick += (_, _) => Hide();
        VisibleChanged += (_, _) => { if (!Visible) timeout.Stop(); };
    }

    public void Display(int count, string hint)
    {
        title = count == 1 ? "Clip saved" : $"{count} clips saved";
        action = (count == 1 ? "▶  View clip" : "▶  View first clip") + hint;
        AccessibleName = title + ". " + action;
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        // Create the handle on the target display before reading its DPI.
        Location = area.Location;
        _ = Handle;
        var size = LogicalToDeviceUnits(new Size(274, 76));
        int margin = LogicalToDeviceUnits(18);
        Bounds = new Rectangle(area.Right - margin - size.Width, area.Top + margin, size.Width, size.Height);
        Show();
        Invalidate();
        timeout.Stop();
        timeout.Start();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        using var heading = new Font(Font.FontFamily, 12, FontStyle.Bold);
        const TextFormatFlags center = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter;
        TextRenderer.DrawText(e.Graphics, title, heading, new Rectangle(0, Height / 8, Width, Height * 3 / 8), Color.White, center);
        TextRenderer.DrawText(e.Graphics, action, Font, new Rectangle(0, Height / 2, Width, Height / 3), Color.FromArgb(255, 136, 161), center);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) timeout.Dispose();
        base.Dispose(disposing);
    }
}
