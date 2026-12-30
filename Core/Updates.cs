using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Reelback;

// Only release metadata is fetched automatically. Never take a URL, command
// or installer path from the WebView or from a release description.
internal sealed class Updates(HttpClient http, string asset, string data)
{
    private const string Repository = "Rixcy/rewindcat";
    private static readonly HttpClient GitHub = new() { MaxResponseContentBufferSize = 2 * 1024 * 1024 };
    private static readonly Version Installed = Version.Parse(typeof(Updates).Assembly.GetName().Version!.ToString(3));
    private readonly string installer = Path.Combine(data, "Updates", asset);
    private DateTime nextCheck;
    private string? tag, digest;
    private long size;
    private volatile int percent;

    public Updates(string data) : this(GitHub, OperatingSystem.IsWindows() ? "RewindCat-win-x64.exe" :
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "RewindCat-osx-arm64.dmg" : "RewindCat-osx-x64.dmg", data) { }

    public string Current => Installed.ToString();
    public string? Available { get; private set; }
    public string Phase { get; private set; } = "idle";
    public int Percent => percent;
    public string? Error { get; private set; }

    public void CheckIfDue(CancellationToken token)
    {
        if (DateTime.UtcNow >= nextCheck) _ = Check(token);
    }

    public async Task Check(CancellationToken token)
    {
        if (Phase is "checking" or "downloading" or "ready" or "verifying") return;
        nextCheck = DateTime.UtcNow.AddDays(1);
        Phase = "checking";
        Error = Available = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
            request.Headers.UserAgent.ParseAdd("RewindCat");
            using var response = await http.SendAsync(request, timeout.Token);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
            var release = json.RootElement;
            tag = release.GetProperty("tag_name").GetString();
            if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean() ||
                tag == null || !Version.TryParse(tag.StartsWith('v') ? tag[1..] : tag, out var version) ||
                version.Build < 0 || version.Revision >= 0 || tag != version.ToString() && tag != "v" + version)
                throw new InvalidDataException();
            if (version <= Installed)
            {
                Phase = "current";
                Discard();
                return;
            }
            var file = release.GetProperty("assets").EnumerateArray().Single(a => a.GetProperty("name").GetString() == asset);
            size = file.GetProperty("size").GetInt64();
            digest = file.GetProperty("digest").GetString();
            if (size is <= 0 or > 1024 * 1024 * 1024 || digest is not { Length: 71 } ||
                !digest.StartsWith("sha256:", StringComparison.Ordinal) || !digest[7..].All(char.IsAsciiHexDigit))
                throw new InvalidDataException();
            Available = version.ToString();
            Phase = "available";
        }
        catch (Exception)
        {
            Phase = "idle";
            Error = "Couldn’t check GitHub for a compatible release. Try again later.";
        }
    }

    private void Discard()
    {
        try { File.Delete(installer); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public async Task Download(CancellationToken token)
    {
        if (Phase != "available") return;
        Phase = "downloading";
        Error = null;
        percent = 0;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(installer)!);
            Discard();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(20));
            await Fetch(timeout.Token);
            if (OperatingSystem.IsWindows()) File.WriteAllText(installer + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
            Phase = "ready";
        }
        catch (Exception)
        {
            Phase = "available";
            Error = "Couldn’t download or verify the installer. Check your connection and disk space, then retry.";
            Discard();
        }
    }

    private async Task Fetch(CancellationToken token)
    {
        using var response = await http.GetAsync($"https://github.com/{Repository}/releases/download/{tag}/{asset}",
            HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new FileStream(installer, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        int count;
        while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (output.Position + count > size) throw new InvalidDataException();
            hash.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            percent = (int)(output.Position * 100 / size);
        }
        if (output.Position != size || !Matches(hash.GetHashAndReset())) throw new InvalidDataException();
    }

    private bool Matches(byte[] hash) => string.Equals(digest, "sha256:" + Convert.ToHexString(hash), StringComparison.OrdinalIgnoreCase);

    public async Task Install(IDesktop desktop, Func<bool> canQuit, CancellationToken token)
    {
        if (Phase != "ready" || !canQuit()) return;
        Phase = "verifying";
        Error = null;
        try
        {
            // The file may have changed while the user was finishing a clip.
            using var file = File.OpenRead(installer);
            if (file.Length != size || !Matches(await SHA256.HashDataAsync(file, token))) throw new InvalidDataException();
            Phase = "ready";
            if (!token.IsCancellationRequested && canQuit()) desktop.InstallUpdate(installer);
        }
        catch (Exception)
        {
            if (Phase == "ready") Error = "Couldn’t open the installer. Try again.";
            else
            {
                Phase = "available";
                Error = "The installer changed or is missing. Download it again.";
            }
        }
    }
}
