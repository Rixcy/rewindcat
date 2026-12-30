using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Reelback;

internal sealed record ControlRequest(string Action, int? Seconds = null, string? Query = null)
{
    public const int MaxFrames = 300;
    private const int MaxArgument = 255; // Keeps any clip request under MaxFrameBytes.
    private string[]? Arguments { get; init; }
    public string? Clip { get; init; }
    public double? From { get; init; }
    public double? To { get; init; }
    public double? Interval { get; init; }
    public int? Count { get; init; }
    public bool Scene { get; init; }
    public string? Name { get; init; }
    public string? Format { get; init; }
    public bool Burn { get; init; }

    public const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    public const int MaxQueryLength = 500;
    public const int MaxFrameBytes = 4096;

    // Scope the endpoint to this installation and login. Keep the Unix socket
    // name short even when the application bundle lives under a long path.
    public static string Endpoint(string directory)
    {
        using var process = Process.GetCurrentProcess();
        string session = OperatingSystem.IsWindows() ? process.SessionId.ToString() : "";
        string scope = Environment.UserName + "|" + session + "|" + Path.TrimEndingDirectorySeparator(directory);
        if (OperatingSystem.IsWindows()) scope = scope.ToUpperInvariant();
        return "reelback-v2-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)), 0, 12);
    }

    public static ControlRequest? Parse(string[] args) => args switch
    {
        ["status" or "start" or "pause" or "snip"] => new(args[0]),
        ["snip" or "record", var value] when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture,
            out int seconds) && seconds is >= 1 and <= 300 => new(args[0], seconds),
        ["search", .. var rest] when rest.Length > 0
            && string.Join(' ', rest).Trim() is { Length: >= 1 and <= MaxQueryLength } query
            && !query.Any(char.IsControl) => new("search", Query: query),
        ["frames" or "trim" or "export", ..] => ParseClip(args),
        _ => null
    };

    public async Task WriteAsync(Stream pipe, CancellationToken token)
    {
        string[] payload = Action switch
        {
            _ when Arguments != null => Arguments,
            "search" => [Action, Query!],
            _ when Seconds is int n => [Action, n.ToString(CultureInfo.InvariantCulture)],
            _ => [Action],
        };
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (body.Length > MaxFrameBytes) throw new ArgumentException("Request is too large.");
        byte[] frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        await pipe.WriteAsync(frame, token);
    }

    public static async Task<ControlRequest?> ReadAsync(Stream pipe, CancellationToken token)
    {
        byte[] header = new byte[4];
        await pipe.ReadExactlyAsync(header, token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 2 or > MaxFrameBytes) throw new IOException("Invalid request length.");
        byte[] body = new byte[length];
        await pipe.ReadExactlyAsync(body, token);
        try
        {
            var args = JsonSerializer.Deserialize<string[]>(body);
            return args == null ? null : Parse(args);
        }
        catch (JsonException) { return null; }
    }

    private static ControlRequest? ParseClip(string[] args)
    {
        if (args.Any(a => string.IsNullOrEmpty(a) || a.Length > MaxArgument)) return null;
        ControlRequest? request = new(args[0]) { Arguments = args };
        var values = new List<string>();
        var options = new HashSet<string>();
        for (int i = 1; i < args.Length && request != null; i++)
        {
            string option = args[i];
            if (!option.StartsWith("--", StringComparison.Ordinal)) { values.Add(option); continue; }
            if (!options.Add(option)) return null;
            bool flag = option is "--scene" or "--burn";
            if (!flag && ++i == args.Length) return null;
            string value = flag ? "" : args[i];
            request = (request.Action, option) switch
            {
                ("frames" or "export", "--from") when Time(value) is { } from => request with { From = from },
                ("frames" or "export", "--to") when Time(value) is { } to => request with { To = to },
                ("frames", "--interval") when Time(value) is > 0 and var interval => request with { Interval = interval },
                ("frames", "--count") when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int count)
                    && count is >= 1 and <= MaxFrames => request with { Count = count },
                ("frames", "--scene") => request with { Scene = true },
                ("trim", "--name") => request with { Name = value },
                ("export", "--format") when value is "discord" or "mp4" or "mov" or "mkv" or "m4a" => request with { Format = value },
                ("export", "--burn") => request with { Burn = true },
                _ => null
            };
        }
        if (request == null) return null;
        if (request.Action != "trim") request = values.Count == 1 ? request with { Clip = values[0] } : null;
        else request = values.Count == 3 && Time(values[1]) is { } start && Time(values[2]) is { } end
            ? request with { Clip = values[0], From = start, To = end } : null;
        bool valid = request != null && !(request.To <= (request.From ?? 0))
            && options.Count(o => o is "--interval" or "--count" or "--scene") <= 1;
        return valid ? request : null;
    }

    private static double? Time(string value) =>
        double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double seconds)
        && double.IsFinite(seconds) ? seconds : null;
}
