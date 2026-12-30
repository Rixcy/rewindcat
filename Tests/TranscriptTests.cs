using System.Text.Json;

namespace Reelback;

internal static class TranscriptTests
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    public static void Run(Media media, string root)
    {
        Sidecars(media, root);
        Timeline();
        var masked = Censor.Apply([new(1000, 4000, "Hello, classic pass. DAMN! That's bullshit.", "Discord")]);
        Check(masked.Cues is [{ Text: "Hello, classic pass. ****! That's ********.", Speaker: "Discord" }]
            && masked.Muted.Count == 2 && masked.Muted[0].Start > 2000 && masked.Muted[1].Start > 3000,
            "expected whole English words, preserving case, punctuation and the speaker around them");
        var heard = new Cue(0, 2000, "Oh dam!", "Discord") { Timing = [new(0, 2, 0, 400), new(3, 3, 1400, 1740)] };
        var corrected = Censor.Align([new(0, 2000, "Oh damn!", "Discord")],
            [heard with { Speaker = "Microphone", Timing = [new(0, 2, 20, 130), new(3, 3, 320, 580)] }, heard]);
        var clean = Censor.Apply(corrected);
        Check(clean.Cues is [{ Text: "Oh ****!" }] && clean.Muted is [{ Start: 1400, End: 1740, Estimated: true }],
            "timing an older transcript undid a correction, picked the wrong speaker or restored a deleted line");
        Console.WriteLine("PASS: transcript edits, word censor, conflicts, links and lines carried across trims, splits, reorders and voices");
    }

    private static void Sidecars(Media media, string root)
    {
        string data = Path.Combine(root, "data"), folder = Directory.CreateDirectory(Path.Combine(root, "clips")).FullName;
        const string id = "Reelback 2026-12-23 20.14.06.251 - Coast Run";
        string file = Path.Combine(folder, id + ".txt");
        File.WriteAllBytes(Path.Combine(folder, id + ".mp4"), [1]);
        new Preferences(data, root).Write(new(folder, "Ctrl+Shift+9", Enabled: false));
        var desktop = new Desktop(root);
        using var app = new Controller(desktop, data, media);
        app.Launch(false);
        app.Command("""{"type":"ready"}""").GetAwaiter().GetResult();

        void Edit(int start, int end, string was, string? text, bool rejected = false, string clip = id, string? speaker = null)
        {
            desktop.Warning = null;
            app.Command(JsonSerializer.Serialize(new { type = "edit-cue", id = clip, cue = new { start, end, text = was, speaker }, text }))
                .GetAwaiter().GetResult();
            Check(desktop.Warning != null == rejected, $"edit of “{was}” gave: {desktop.Warning ?? "no error"}");
            if (rejected) app.Command("""{"type":"dismiss"}""").GetAwaiter().GetResult();
            Check(Directory.GetFiles(folder).Length == 2, "an edit left a working file behind");
        }
        string[] Shown() => [.. desktop.Transcript.GetProperty("cues").EnumerateArray().Select(c => c.GetProperty("text").GetString()!)];

        File.WriteAllText(file, "Race night\r\n[00:01.000 - 00:02.500] Go go\r\n[00:03.000 - 00:03.400] Uh\r\n[01:53.250 - 01:55.000] No way!\r\n");
        Edit(1000, 2500, "Go go", " Go,\n[00:09.000 - 00:10.000] go!\t");
        Check(File.ReadAllText(file) == "Race night\r\n[00:01.000 - 00:02.500] Go, [00:09.000 - 00:10.000] go!\n"
            + "[00:03.000 - 00:03.400] Uh\r\n[01:53.250 - 01:55.000] No way!\r\n", "edit touched other lines or added one");
        Edit(3000, 3400, "Uh", null);
        Check(Shown() is [_, "No way!"] && !File.ReadAllText(file).Contains("Uh"), "stray line still shown or saved");

        string before = File.ReadAllText(file);
        File.WriteAllText(file, before.Replace("No way!", "Changed elsewhere"));
        Edit(113250, 115000, "No way!", "Lost update", rejected: true);
        Check(File.ReadAllText(file).Contains("Changed elsewhere") && Shown()[1] == "Changed elsewhere", "overwrote or hid an outside change");
        before = File.ReadAllText(file);
        Edit(113250, 115000, "Changed elsewhere", " \n ", rejected: true);
        Edit(113250, 115000, "Changed elsewhere", new string('a', 501), rejected: true);
        Edit(113250, 115000, "Changed elsewhere", "x", rejected: true, clip: "../clips/" + id);
        Edit(113250, 115000, "Changed elsewhere", "x", rejected: true, clip: file);
        Check(File.ReadAllText(file) == before, "a rejected edit changed the transcript");

        string revision = desktop.Transcript.GetProperty("revision").GetString()!;
        File.WriteAllText(file, before.Replace("Changed elsewhere", "New words"));
        app.Command(JsonSerializer.Serialize(new { type = "censor", id, revision, words = new[] { new { line = 1, offset = 0 } } }))
            .GetAwaiter().GetResult();
        Check(desktop.Warning?.Contains("changed") == true && Directory.GetFiles(folder).Length == 2,
            "accepted a word from a stale transcript");
        app.Command("""{"type":"dismiss"}""").GetAwaiter().GetResult();

        // Two people can say the same thing at once. Keep the names apart.
        const string talk = "[00:01.000 - 00:02.000 | Discord] Go\n[00:01.000 - 00:02.000 | Microphone] Go\n";
        File.WriteAllText(file, talk);
        Edit(1000, 2000, "Go", "Went", rejected: true);
        Edit(1000, 2000, "Go", "Gone", speaker: "Microphone");
        Check(File.ReadAllText(file) == talk.Replace("Microphone] Go", "Microphone] Gone"), "edited the wrong speaker or lost a name");
        File.WriteAllText(file, before);

        // An emptied transcript is still an answer. It must not be transcribed again.
        Edit(1000, 2500, "Go, [00:09.000 - 00:10.000] go!", null);
        Edit(113250, 115000, "Changed elsewhere", null);
        var clip = Clip.Find(folder, id);
        Check(Shown().Length == 0 && File.ReadAllText(file) == "No speech detected.\nRace night\r\n" && clip.Cues() is [], "lost notes or an emptied transcript");
        File.WriteAllText(file, "Notes without times");
        Check(clip.Cues() == null, "untimed text counted as a transcript");

        if (OperatingSystem.IsWindows()) return; // Links need elevation there.
        string outside = Path.Combine(root, "outside.txt");
        File.Move(file, outside);
        File.WriteAllText(outside, "[00:01.000 - 00:02.000] Private\n");
        File.CreateSymbolicLink(file, outside);
        Edit(1000, 2000, "Private", "Followed", rejected: true);
        Check(File.ReadAllText(outside).Contains("Private") && Shown().Length == 0, "read or wrote through a link");
    }

    private static void Timeline()
    {
        Cue[] lines = [new(1000, 2000, "a"), new(2000, 4000, "b"), new(6000, 6200, "c"), new(8000, 9000, "d")];
        var sources = new Dictionary<string, EditSource>
        {
            ["one"] = new(10, null, ["Mix"], true, false), ["two"] = new(5, null, ["Mix"], true, false),
            ["split"] = new(10, null, ["Mix", "Discord", "Microphone"], true, false),
        };
        CutSegment Part(double start, double end, double at, int stream = 0, string path = "one") =>
            new(path, start, end, at, 1, stream) { Cues = path == "two" ? [new(500, 1500, "x")] : lines };
        void Expect(string name, string? expected, params CutSegment[] sounds)
        {
            var cues = Media.Carry(sounds, sources);
            string? actual = cues == null ? null : string.Join(" ", cues.Select(c => $"{c.Text}{c.Start}-{c.End}"));
            Check(actual == expected, $"{name}: expected {expected ?? "Whisper"}, got {actual ?? "Whisper"}");
        }

        Expect("untouched", "a1000-2000 b2000-4000 c6000-6200 d8000-9000", Part(0, 10, 0));
        Expect("trim", "a0-500 b500-2500 c4500-4700", Part(1.5, 7, 0));
        Expect("a neighbour's last breath", "b300-2300", Part(1.7, 4.3, 0));
        Expect("short line kept whole", "c100-300", Part(5.9, 6.3, 0));
        Expect("split in place", "a1000-2000 b2000-4000 c6000-6200 d8000-9000", Part(0, 3, 0), Part(3, 6.1, 3), Part(6.1, 10, 6.1));
        Expect("middle removed", "a1000-2000 b2000-3000 d4000-5000", Part(0, 3, 0), Part(7, 10, 3));
        Expect("reordered", "d1000-2000 a4000-5000 b5000-6000", Part(7, 10, 0), Part(0, 3, 3));
        Expect("split line played apart", "b1000-2000 b7000-8000", Part(3, 4, 1), Part(2, 3, 7));
        Expect("two clips", "x500-1500 a4000-5000", Part(0, 3, 0, path: "two"), Part(0, 2, 3));
        Expect("same moment twice", "a1000-2000 a6000-7000", Part(0, 2, 0), Part(0, 2, 5));
        Expect("silence", "", Part(4.5, 5.5, 0));

        var named = Media.Carry([Part(1, 5, 0) with { Cues = [new(2000, 3000, "x", "Discord"), new(2000, 3000, "x", "Microphone")] }], sources);
        Check(named is [{ Start: 1000, Speaker: "Discord" }, { Start: 1000, Speaker: "Microphone" }], "cut lost who spoke");

        Expect("import or no transcript", null, Part(0, 10, 0), Part(0, 5, 2, path: "two") with { Cues = null });
        Expect("detached voices, one split", "a1000-2000 b2000-4000", Part(0, 5, 0, 1, "split"),
            Part(0, 3, 0, 2, "split"), Part(3, 5, 3, 2, "split"));
        Expect("muted voice", null, Part(0, 5, 0, 1, "split"));
        Expect("trimmed voice", null, Part(0, 5, 0, 1, "split"), Part(0, 3, 0, 2, "split"));
        Expect("moved voice", null, Part(0, 5, 0, 1, "split"), Part(0, 5, 1, 2, "split"));
    }
}
