using Reelback;

static class CaptionTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static void Run()
    {
        // Older transcripts have no labels, whatever their speech looks like.
        const string old = "[00:01.000 - 00:02.500] Note: hold the bridge.\r\n[00:03.000 - 00:04.000] [Music] | Discord] go\nnot a cue\n[00:06.000 - 00:05.000] backwards\n";
        var unlabeled = Cue.Parse(old).ToArray();
        Check(unlabeled.SequenceEqual([new(1000, 2500, "Note: hold the bridge."), new(3000, 4000, "[Music] | Discord] go")]),
            "speech in an old transcript became a speaker: " + string.Join(", ", unlabeled.AsEnumerable()));
        Check(Cue.Transcript(unlabeled) == "[00:01.000 - 00:02.500] Note: hold the bridge.\n[00:03.000 - 00:04.000] [Music] | Discord] go\n",
            "unlabeled transcripts changed format");
        Check(Cue.Parse("No speech detected.\n").ToArray() is [], "empty transcript");

        const string mixed = "[00:01.000 - 00:02.000 | Discord] On your left!\n[00:01.500 - 00:03.000] Someone edited this in.\n[59:58.000 - 59:59.999 | Microphone] Note: got it.\n";
        var labeled = Cue.Parse(mixed).ToArray();
        Check(labeled.SequenceEqual([new(1000, 2000, "On your left!", "Discord"), new(1500, 3000, "Someone edited this in."),
            new(3598000, 3599999, "Note: got it.", "Microphone")]), "speaker labels: " + string.Join(", ", labeled.AsEnumerable()));
        Check(Cue.Transcript(labeled) == mixed, "labels changed on a round trip");
        // App names can hold the characters that end a label.
        var awkward = Cue.Parse(Cue.Transcript([new(0, 1000, "Hi", "Game [Beta] | EU\n2")])).Single();
        Check(awkward is { Speaker: "Game (Beta) | EU 2", Text: "Hi" }, "an app name broke its cue: " + awkward);

        var merged = Cue.Merge([
            ("Discord", [new(0, 4000, "a"), new(5000, 6000, "d"), new(9000, 9500, "f")]),
            ("Microphone", [new(1000, 2000, "b"), new(3000, 3500, "c"), new(5000, 5200, "e")]),
        ]);
        Check(string.Concat(merged.Select(c => c.Text)) == "abcdef" && string.Concat(merged.Select(c => c.Speaker![0])) == "DMMDMD",
            "tracks out of order: " + Cue.Transcript(merged));

        Check(Cue.Subtitles([new(1000, 2500, "<i>{\\an8}Go</i>"), new(61001, 62000, "Copy", "A<b>\\{x}"), new(61500, 63000, "Yes", "Microphone")]) ==
            "1\n00:00:01,000 --> 00:00:02,500\n‹i›(/an8)Go‹/i›\n\n"
            + "2\n00:01:01,001 --> 00:01:02,000\n<b><font color=\"#ff88a1\">A‹b›/(x):</font></b> Copy\n\n"
            + "3\n00:01:01,500 --> 00:01:03,000\n<b><font color=\"#51e8c1\">Microphone:</font></b> Yes\n\n", "SRT text or badge");

        static (int, string?)[] Voices(string[] tracks, params string[] skip) => new EditSource(1, null, tracks, true, false).Voices(skip);
        string[] all = ["Mix", "Game", "Discord", "Microphone"];
        Check(Voices(all).SequenceEqual([(1, "Game"), (2, "Discord"), (3, "Microphone")]), "the mix is not a speaker");
        Check(Voices(all, "game", "Absent").SequenceEqual([(2, "Discord"), (3, "Microphone")]), "left-out track or stream numbers");
        Check(Voices(all, all).Length == 0, "transcribed tracks nobody chose");
        foreach (string[] tracks in new[] { ["Mix"], ["Microphone"], new[] { "Audio 1", "Audio 2" } })
            Check(Voices(tracks, tracks).SequenceEqual([(0, null)]), "a clip without isolated tracks must use its first stream");
        Console.WriteLine("PASS: labeled and older transcripts, chronological merge, track choice and SRT");
    }

    // Two people take turns over a game that plays the whole speech.
    public static string Conversation(Media media, Media.Job job, Replay replay, byte[] speech)
    {
        const int rate = ReplayBuffer.SampleRate;
        long first = replay.Video[^1].End - replay.StereoSamples / 2;
        AudioPacket Say(double from, double to, int track)
        {
            int start = (int)(from * rate), end = Math.Min(speech.Length / 4, (int)(to * rate));
            return new(first + start, first + end, speech[(start * 4)..(end * 4)], track);
        }
        return media.Mux(job, replay with
        {
            Tracks = [new("Game"), new("Discord"), new("Microphone")],
            Audio = [Say(0, 11, 0), Say(0, 4.9, 1), Say(4.9, 7.9, 2), Say(7.9, 11, 1)],
        }, true, default);
    }

    public static void Transcribe(Media media, string movie)
    {
        List<Cue> Run(params string[] skip) => media.Transcribe(movie, skip, default).GetAwaiter().GetResult();
        var cues = Run("Game");
        string text = Cue.Transcript(cues);
        var turns = cues.Select(c => c.Speaker).Where((s, i) => i == 0 || cues[i - 1].Speaker != s);
        Check(turns.SequenceEqual(["Discord", "Microphone", "Discord"]), "wrong speakers or order: " + text);
        Check(cues.Where(c => c.Speaker == "Microphone").All(c => c.Start >= 4500 && c.End <= 8500), "microphone timing: " + text);
        Check(cues.First().Text.Contains("Americans", StringComparison.OrdinalIgnoreCase)
            && !cues.First(c => c.Speaker == "Microphone").Text.Contains("Americans", StringComparison.OrdinalIgnoreCase), "speech on the wrong track: " + text);
        Check(Run("Discord", "game").SequenceEqual(cues.Where(c => c.Speaker == "Microphone")), "another track changed the microphone's lines");
        // Only the microphone speaks here, and its lines use the range's own clock.
        var part = media.Transcribe(movie, ["Game"], default, new ClipRange(5, 7.5)).GetAwaiter().GetResult();
        Check(part.Count > 0 && part.All(c => c.Speaker == "Microphone" && c.End <= 2500), "wrong part of the clip: " + Cue.Transcript(part));
        try { Run("Game", "Discord", "Microphone"); }
        catch (ArgumentException) { Console.WriteLine("PASS: two speakers in order, without the game\n" + text.TrimEnd()); return; }
        throw new Exception("transcribed a clip with no chosen track");
    }
}
