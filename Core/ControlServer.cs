using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Reelback;

// Each listener handles one short, length-prefixed request. Keep other
// listeners available for status and pause during a recording or conversion.
internal static class ControlServer
{
    public static void Start(string directory, Func<ControlRequest, CancellationToken, Task<object>> execute,
        CancellationToken lifetime)
    {
        string name = ControlRequest.Endpoint(directory);
        for (int i = 0; i < 4; i++) _ = Listen(name, execute, lifetime);
    }

    private static async Task Listen(string name, Func<ControlRequest, CancellationToken, Task<object>> execute,
        CancellationToken lifetime)
    {
        // Stay on the desktop's synchronization context, including after a save.
        while (!lifetime.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 4,
                    PipeTransmissionMode.Byte, ControlRequest.Options);
                await pipe.WaitForConnectionAsync(lifetime);
                try { await Serve(pipe, execute, lifetime); }
                catch (Exception e) when (e is IOException or OperationCanceledException) { }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // An unavailable local endpoint must not stop desktop replay.
                await Task.Delay(2000);
            }
        }
    }

    private static async Task Serve(Stream pipe, Func<ControlRequest, CancellationToken, Task<object>> execute,
        CancellationToken lifetime)
    {
        using var client = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        client.CancelAfter(3000);
        var request = await ControlRequest.ReadAsync(pipe, client.Token);
        client.CancelAfter(Timeout.Infinite);
        var disconnected = WatchDisconnect(pipe, client);
        object reply;
        try
        {
            if (request == null) throw new ArgumentException("Invalid Rewind Cat command.");
            reply = await execute(request, client.Token);
        }
        catch (Exception e)
        {
            reply = new { ok = false, error = e is OperationCanceledException ? "Interrupted before it finished." : e.Message };
        }
        client.CancelAfter(3000);
        try
        {
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply, Preferences.Json) + "\n"), client.Token);
            // Let Windows clients drain the reply before closing the server handle.
            await disconnected;
        }
        finally
        {
            client.Cancel();
            await disconnected;
        }
    }

    private static async Task WatchDisconnect(Stream pipe, CancellationTokenSource client)
    {
        try { await pipe.ReadExactlyAsync(new byte[1], client.Token); }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        client.Cancel();
    }
}
