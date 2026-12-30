using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Reelback;

static class SearchTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static void Run(string root)
    {
        string folder = Path.Combine(root, "search-clips");
        Directory.CreateDirectory(folder);

        var t1 = new DateTime(2026, 12, 23, 20, 14, 6, 251);
        var t2 = new DateTime(2026, 12, 23, 19, 48, 53, 100);
        var t3 = new DateTime(2026, 12, 23, 19, 21, 11, 5);
        var t4 = new DateTime(2026, 12, 22, 18, 3, 54, 0);
        var t5 = new DateTime(2026, 12, 22, 17, 56, 8, 0);

        Clip WriteClip(DateTime time, string? app, string? transcript = null)
        {
            var clip = Clip.New(folder, time, app);
            File.WriteAllBytes(clip.Video, [0, 0, 0, 1]);
            if (transcript != null) File.WriteAllText(clip.Text, transcript);
            return clip;
        }

        var coast = WriteClip(t1, "Coast Run", Cue.Transcript([
            new(108_000, 110_500, "You're not going to make that corner."),
            new(111_000, 112_800, "Watch the inside."),
            new(113_000, 116_500, "No way! Please tell me you clipped that."),
            new(117_000, 118_500, "Already did, café victory 日本語."),
        ]));
        var night = WriteClip(t2, "Night Drive", Cue.Transcript([
            new(12_400, 15_200, "That drift through the tunnel was clean."),
        ]));
        var coastNoText = WriteClip(t3, "Coast Run");
        var display = WriteClip(t4, null, Cue.Transcript([
            new(4_500, 7_000, "Clipped on the main screen too."),
        ]));
        var silent = WriteClip(t5, null, Cue.Transcript([]));

        // Unrelated files, oversized transcripts and symlinks must stay outside search results.
        File.WriteAllBytes(Path.Combine(folder, "notes.mp4"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "[00:01.000 - 00:02.000] clipped secret\n");

        var huge = WriteClip(new DateTime(2026, 12, 21, 10, 0, 0, 0), "Oversized");
        string hugeLine = "[00:01.000 - 00:02.000] clipped huge " + new string('x', (int)Clip.MaxTranscriptBytes) + "\n";
        File.WriteAllText(huge.Text, hugeLine);

        string external = Path.Combine(root, "outside-secret.txt");
        File.WriteAllText(external, "[00:01.000 - 00:02.000] clipped symlink secret\n");
        var linkClip = Clip.New(folder, new DateTime(2026, 12, 20, 10, 0, 0, 0), "LinkedText");
        File.WriteAllBytes(linkClip.Video, [0, 0, 0, 1]);
        File.CreateSymbolicLink(linkClip.Text, external);

        var linkVideo = Clip.New(folder, new DateTime(2026, 12, 19, 10, 0, 0, 0), "LinkedVideo");
        File.CreateSymbolicLink(linkVideo.Video, coast.Video);
        File.WriteAllText(linkVideo.Text, "[00:01.000 - 00:02.000] clipped video symlink\n");

        var index = new ClipIndex();

        // Transcript search across apps + main screen, case-insensitive, newest first.
        var clipped = index.Search(folder, "CLIPPED");
        Check(clipped.Length == 2
            && clipped[0].Clip.Id == coast.Id && clipped[0].Cues.Length == 1 && clipped[0].Cues[0].Start == 113_000
            && clipped[1].Clip.Id == display.Id && clipped[1].Clip.Source == null && clipped[1].Cues.Length == 1 && clipped[1].Cues[0].Start == 4_500,
            "transcript search missed match, wrong order, or leaked symlink/oversized clip");
        int coldLoads = index.Loads;
        Check(coldLoads == 4, $"expected 4 regular <=1MB transcripts loaded, got {coldLoads}");

        // Warm cache hit: different queries must not re-read unchanged files.
        var phrase = index.Search(folder, "that corner");
        Check(phrase.Length == 1 && phrase[0].Clip.Id == coast.Id && phrase[0].Cues[0].End == 110_500, "multi-word phrase search failed");
        var unicode = index.Search(folder, "café victory 日本語");
        Check(unicode.Length == 1 && unicode[0].Clip.Id == coast.Id && unicode[0].Cues[0].Start == 117_000, "non-ASCII UTF-8 search failed");
        Check(index.Search(folder, "speech").Length == 0, "placeholder 'No speech detected.' should not match cue search");
        Check(index.Loads == coldLoads, $"cache should have served repeat searches without disk reads ({index.Loads} vs {coldLoads})");

        // App-name matching and optional app filter (including clips without transcripts).
        var byAppName = index.Search(folder, "coast run");
        Check(byAppName.Length == 2 && byAppName[0].Clip.Id == coast.Id && byAppName[1].Clip.Id == coastNoText.Id && byAppName[1].Cues.Length == 0,
            "app-name search missed clip without transcript");
        var appFiltered = index.Search(folder, "clipped", "Coast Run");
        Check(appFiltered.Length == 1 && appFiltered[0].Clip.Id == coast.Id, "app filter did not narrow search");
        var appOnly = index.Search(folder, "", "Night Drive");
        Check(appOnly.Length == 1 && appOnly[0].Clip.Id == night.Id && appOnly[0].Cues.Length == 0, "app-only filter failed");
        Check(index.Search(folder, "tunnel", "Night Drive").Length == 1 && index.Loads == coldLoads,
            "filtering another app evicted warm cache entries");

        // Cache invalidation: size change even with identical mtime.
        var coastWriteTime = File.GetLastWriteTimeUtc(coast.Text);
        File.WriteAllText(coast.Text, Cue.Transcript([new(5_000, 8_000, "Updated transcript with extra length for size check.")]));
        File.SetLastWriteTimeUtc(coast.Text, coastWriteTime);
        Check(index.Search(folder, "clipped").Select(m => m.Clip.Id).SequenceEqual([display.Id]), "stale cache returned deleted cue after size change");
        var updated = index.Search(folder, "extra length");
        Check(updated.Length == 1 && updated[0].Clip.Id == coast.Id && index.Loads == coldLoads + 1, "size-based cache invalidation failed");

        // Cache invalidation: mtime change with identical byte length.
        string nightSameSize = Cue.Transcript([new(12_400, 15_200, "That drift through the bridge was clean.")]);
        Check(Encoding.UTF8.GetByteCount(nightSameSize) == new FileInfo(night.Text).Length, "same-size fixture mismatch");
        var nightWriteTime = File.GetLastWriteTimeUtc(night.Text);
        File.WriteAllText(night.Text, nightSameSize);
        File.SetLastWriteTimeUtc(night.Text, nightWriteTime.AddSeconds(2));
        Check(index.Search(folder, "tunnel").Length == 0, "stale cache returned old cue after mtime change");
        var bridge = index.Search(folder, "bridge");
        Check(bridge.Length == 1 && bridge[0].Clip.Id == night.Id && index.Loads == coldLoads + 2, "mtime-based cache invalidation failed");

        // Cache invalidation: transcript deletion and oversized replacement.
        File.Delete(night.Text);
        Check(index.Search(folder, "bridge").Length == 0, "deleted transcript remained in cache");
        File.WriteAllText(coast.Text, hugeLine);
        Check(index.Search(folder, "extra length").Length == 0 && index.Search(folder, "clipped huge").Length == 0,
            "oversized replacement leaked stale or >1MB transcript");

        // Restore coast transcript and verify WebView Controller search keeps paths out of web messages.
        File.WriteAllText(coast.Text, Cue.Transcript([new(113_000, 116_500, "No way! Please tell me you clipped that.")]));
        var data = Path.Combine(root, "search-controller-data");
        var prefs = new Preferences(data, root);
        var desktop = new Desktop(root);
        prefs.Write(prefs.Read() with { Folder = folder, Enabled = false, SystemAudio = false, Transcribe = false });
        SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
        using (var controller = new Controller(desktop, data, new Media("", "", Path.Combine(data, "Work"))))
        {
            controller.Launch(false);
            controller.Command("""{"type":"ready"}""").GetAwaiter().GetResult();
            controller.Command("""{"type":"search","request":42,"query":"clipped","app":"Coast Run"}""").GetAwaiter().GetResult();
            Check(desktop.SearchReply.GetProperty("request").GetInt32() == 42, "search reply missing request id");
            var webClips = desktop.SearchReply.GetProperty("clips");
            Check(webClips.GetArrayLength() == 1
                && webClips[0].GetProperty("id").GetString() == coast.Id
                && webClips[0].GetProperty("cues")[0].GetProperty("start").GetInt32() == 113_000,
                "controller webview search returned wrong match");
            Check(!desktop.SearchRaw!.Contains(folder, StringComparison.OrdinalIgnoreCase)
                && !webClips[0].TryGetProperty("video", out _)
                && !webClips[0].TryGetProperty("transcript", out _),
                "file path crossed security boundary to webview: " + desktop.SearchRaw);
        }

        // Named-pipe ControlRequest framing: spaces, non-ASCII UTF-8, >255 bytes, and rejection of bad frames.
        static ControlRequest? RoundTrip(params string[] args)
        {
            var req = ControlRequest.Parse(args);
            Check(req != null, "failed to parse valid args: " + string.Join(" ", args));
            using var stream = new MemoryStream();
            req!.WriteAsync(stream, default).GetAwaiter().GetResult();
            stream.Position = 0;
            return ControlRequest.ReadAsync(stream, default).GetAwaiter().GetResult();
        }
        Check(RoundTrip("search", "clipped that corner") is { Action: "search", Query: "clipped that corner" }, "query with spaces failed framing");
        Check(RoundTrip("search", "clipped", "that") is { Action: "search", Query: "clipped that" }, "multi-arg search query failed");
        Check(RoundTrip("search", "café 日本語 🎬") is { Action: "search", Query: "café 日本語 🎬" }, "non-ASCII query failed framing");
        string longUtf8 = string.Concat(Enumerable.Repeat("café ", 60)).Trim(); // > 300 UTF-8 bytes
        Check(Encoding.UTF8.GetByteCount(longUtf8) > 255 && RoundTrip("search", longUtf8)?.Query == longUtf8, ">255-byte query failed framing");
        Check(ControlRequest.Parse(["search"]) == null
            && ControlRequest.Parse(["search", "   "]) == null
            && ControlRequest.Parse(["search", "bad\nline"]) == null
            && ControlRequest.Parse(["search", new string('a', ControlRequest.MaxQueryLength + 1)]) == null,
            "invalid search arguments were accepted");
        using (var bad = new MemoryStream())
        {
            byte[] header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, ControlRequest.MaxFrameBytes + 1);
            bad.Write(header);
            bad.Position = 0;
            bool rejected = false;
            try { ControlRequest.ReadAsync(bad, default).GetAwaiter().GetResult(); }
            catch (IOException) { rejected = true; }
            Check(rejected, "oversized control frame was not rejected");
        }

        Console.WriteLine("PASS: transcript & app search, cache invalidation, webview boundary and UTF-8 pipe framing");
    }
}
