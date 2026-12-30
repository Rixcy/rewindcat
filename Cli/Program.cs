using System.IO.Pipes;
using System.Text.Json;
using Reelback;

if (args is [] or ["--help" or "-h" or "help"])
{
    Console.WriteLine("""
        reelbackctl status       Show replay state, sources, limits and warnings.
        reelbackctl start        Resume rolling replay until paused.
        reelbackctl pause        Pause replay and discard unsaved history.
        reelbackctl snip [N]     Save the last N seconds (default: all buffered).
        reelbackctl record N     Save the next N seconds, then return to prior state.
        reelbackctl search QUERY Search saved transcripts and app names.

        reelbackctl frames <clip> [--from S] [--to S] [--interval S | --scene | --count N]
                                 Save PNG frames to look at (default: --count 10).
        reelbackctl trim <clip> <start> <end> [--name <label>]
                                 Save part of a clip as a new clip.
        reelbackctl export <clip> [--format discord|mp4|mov|mkv|m4a] [--burn]
                                 [--from S] [--to S]
                                 Save a copy to share. discord fits in 10 MB,
                                 --burn draws captions into the picture.

        Open Rewind Cat and complete setup first. For snip and record, N is a whole
        number from 1 to the configured replay length. <clip> is the file name or
        ID of a clip in the save folder, not a path. S, start and end are seconds
        from the start of the clip, such as 2.5. Originals are never changed.
        Output is one JSON object per command.
        Exit 0 = success, 1 = operation failed, 2 = usage, 3 = connection failed.
        """);
    return 0;
}

static int Fail(string error, int code)
{
    Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error }));
    return code;
}

var request = ControlRequest.Parse(args);
if (request == null) return Fail("Invalid arguments. See reelbackctl --help.", 2);

bool connected = false;
try
{
    using var pipe = new NamedPipeClientStream(".", ControlRequest.Endpoint(AppContext.BaseDirectory),
        PipeDirection.InOut, ControlRequest.Options, System.Security.Principal.TokenImpersonationLevel.Identification);
    await pipe.ConnectAsync(1500);
    connected = true;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(
        request.Clip != null ? 3600 : request.Action is "record" or "snip" ? 900 + (request.Seconds ?? 0)
            : request.Action == "search" ? 30 : 10));
    await request.WriteAsync(pipe, timeout.Token);
    using var reader = new StreamReader(pipe);
    string reply = await reader.ReadLineAsync(timeout.Token) ?? throw new EndOfStreamException();
    using var json = JsonDocument.Parse(reply);
    bool ok = json.RootElement.GetProperty("ok").GetBoolean();
    Console.WriteLine(reply);
    return ok ? 0 : 1;
}
catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException or OperationCanceledException or JsonException)
{
    return Fail(connected ? "Lost contact with Rewind Cat. Check status and Clips before retrying."
        : "Open Rewind Cat from the same installation and account, then retry.", 3);
}
