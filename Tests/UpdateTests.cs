using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Reelback;

static class UpdateTests
{
    private const string Asset = "RewindCat-win-x64.exe";
    private static readonly byte[] Installer = [1, 2, 3, 4];

    private sealed class Releases : HttpMessageHandler
    {
        public int Checks;
        public string Tag = "v999.10.0";
        public string Name = Asset;
        public bool Preview, Offline;
        public byte[] Download = Installer;
        public string? DownloadUrl;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.Host == "api.github.com")
            {
                Checks++;
                if (Offline) throw new HttpRequestException();
                var release = new
                {
                    tag_name = Tag, prerelease = Preview, draft = false,
                    assets = new[] { new { name = Name, size = Installer.Length,
                        digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Installer)),
                        browser_download_url = "https://untrusted.example/other.exe" } }
                };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(release)) });
            }
            DownloadUrl = request.RequestUri.AbsoluteUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Download) });
        }
    }

    public static async Task Run(string root)
    {
        static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
        var feed = new Releases();
        using var http = new HttpClient(feed);
        var updates = new Updates(http, Asset, root);
        var desktop = new Desktop(root);
        var prefs = new Preferences(root, root);
        var settings = prefs.Read() with { Enabled = false };
        prefs.Write(settings with { AutoUpdates = false });
        using var app = new Controller(desktop, root, new Media("", "", Path.Combine(root, "Work")), updates: updates);
        Task Command(string type) => app.Command(JsonSerializer.Serialize(new { type }));
        app.Launch(false);
        await Command("ready");
        Check(feed.Checks == 0, "checked despite opt-out");
        await app.Command(JsonSerializer.Serialize(new { type = "apply", settings, login = false }, Preferences.Json));
        await Command("ready");
        Check(feed.Checks == 1 && updates.Available == "999.10.0" && feed.DownloadUrl == null, "expected one automatic metadata check only");
        feed.Offline = true;
        await Command("check-update");
        Check(updates.Error != null && !desktop.Alert && desktop.State.GetProperty("state").GetString() == "paused", "offline check affected recording");
        feed.Offline = false;
        foreach (var tag in new[] { updates.Current, "v0.0.0", "v999.0.0/other", "999.0.0-rc1" })
        {
            feed.Tag = tag;
            await Command("check-update");
            Check(updates.Available == null, "offered " + tag);
        }
        feed.Tag = "v999.10.0";
        feed.Preview = true;
        await Command("check-update");
        Check(updates.Available == null, "offered prerelease");
        feed.Preview = false;
        feed.Name = "RewindCat-osx-arm64.dmg";
        await Command("check-update");
        await Command("download-update");
        Check(feed.DownloadUrl == null, "downloaded another platform’s installer");
        feed.Name = Asset;
        await Command("check-update");
        feed.Download = [1, 2, 3, 5];
        await Command("download-update");
        await Command("install-update");
        Check(updates.Error != null && desktop.Installer == null, "opened corrupt download");
        feed.Download = Installer;
        await Command("download-update");
        Check(feed.DownloadUrl == "https://github.com/Rixcy/rewindcat/releases/download/v999.10.0/RewindCat-win-x64.exe" &&
            updates.Phase == "ready" && desktop.Installer == null, "wrong installer or opened without confirmation");
        var path = Directory.GetFiles(root, Asset, SearchOption.AllDirectories).Single();
        File.WriteAllBytes(path, [0, 0, 0, 0]);
        await Command("install-update");
        Check(desktop.Installer == null && updates.Error != null, "opened a replaced installer");
        await Command("download-update");
        app.Suspend(true);
        await Command("install-update");
        Check(desktop.Installer == null, "updated while locked");
        app.Suspend(false);
        await Command("install-update");
        Check(desktop.Installer == path && File.ReadAllBytes(path).SequenceEqual(Installer), "failed to hand off the verified installer");
        Console.WriteLine("PASS: update consent, release selection, offline use, integrity and installer handoff");
    }
}
