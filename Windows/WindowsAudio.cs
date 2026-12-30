using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wasapi.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace Reelback;

internal sealed class WindowsAudio : IDisposable
{
    public static bool AppAudioSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348);
    private readonly CancellationTokenSource stop = new();
    private readonly Thread worker;

    // Take a snapshot, not a subscription. NAudio's AudioSessionManager also
    // registers for notifications (MTA only) and can throw on its finalizer
    // thread if registration fails. The picker runs on the UI thread.
    public static HashSet<int> Renderers()
    {
        HashSet<int> pids = [];
        if (!AppAudioSupported) return pids;
        var references = new Stack<object>();
        T Keep<T>(T value) where T : class { references.Push(value); return value; }
        try
        {
            var enumerator = Keep((IDeviceEnumerator)new DeviceEnumerator());
            var devices = Keep(enumerator.EnumAudioEndpoints(DataFlow.Render, DeviceState.Active));
            for (int i = 0, count = devices.GetCount(); i < count; i++)
            {
                try
                {
                    var device = Keep(devices.Item(i));
                    var manager = Keep(device.Activate(typeof(ISessionManager).GUID, 23, 0)); // CLSCTX_ALL
                    var sessions = Keep(manager.GetSessionEnumerator());
                    for (int j = 0, n = sessions.GetCount(); j < n; j++)
                    {
                        if (Keep(sessions.GetSession(j)) is IAudioSessionControl2 session
                            && session.GetState(out var state) >= 0 && state != AudioSessionState.AudioSessionStateExpired
                            && session.IsSystemSoundsSession() == 1 && session.GetProcessId(out uint pid) >= 0)
                            pids.Add((int)pid);
                    }
                }
                catch (COMException) { /* This endpoint disconnected mid-scan. */ }
            }
        }
        catch (Exception) { /* An unavailable audio service must not hide the windows. */ }
        finally { foreach (var reference in references) Marshal.ReleaseComObject(reference); }
        return pids;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class DeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceEnumerator { IDevices EnumAudioEndpoints(DataFlow flow, DeviceState state); }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevices { int GetCount(); IDevice Item(int index); }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice { ISessionManager Activate(in Guid iid, int context, nint parameters); }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISessionManager
    {
        nint GetAudioSessionControl(nint id, int flags);
        nint GetSimpleAudioVolume(nint id, int flags);
        ISessions GetSessionEnumerator();
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISessions { int GetCount(); IAudioSessionControl GetSession(int index); }

    public WindowsAudio(RunningApp? app, bool mic, Action<byte[]> write, Action<string> failed)
    {
        worker = new Thread(() =>
        {
            try { Capture(app, mic, write); }
            catch (Exception)
            {
                if (!stop.IsCancellationRequested) failed(app != null ? $"Rewind Cat couldn't isolate audio from {app.Name}."
                    : mic ? "Rewind Cat couldn't record your microphone. Check the default microphone and microphone access in Windows Settings."
                    : "Rewind Cat couldn't record system sound. Check your default output device and try again.");
            }
        }) { Name = "Rewind Cat audio", IsBackground = true };
        worker.Start();
    }

    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        stop.Cancel();
        if (Thread.CurrentThread != worker && worker.Join(1000)) stop.Dispose();
    }

    private void Capture(RunningApp? app, bool mic, Action<byte[]> write)
    {
        if (app != null && (mic || !AppAudioSupported || app.Pid <= 0)) throw new InvalidOperationException();
        var token = stop.Token;
        token.ThrowIfCancellationRequested();
        using var ready = app == null ? null : new AutoResetEvent(false);
        using var client = app == null ? DefaultDevice(mic) : ProcessLoopback(app, token);
        var format = new WaveFormat(48_000, 16, mic ? 1 : 2);
        var flags = AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality;
        if (!mic) flags |= AudioClientStreamFlags.Loopback;
        if (ready != null) flags |= AudioClientStreamFlags.EventCallback;
        // Keep the 100 ms shared buffer and polling for default devices: older
        // Windows 10 builds don't signal loopback events. Process loopback is
        // event-driven and doesn't implement the usual device mix-format query.
        client.Initialize(AudioClientShareMode.Shared, flags, ready == null ? TimeSpan.TicksPerMillisecond * 100 : 0,
            0, format, Guid.Empty);
        var packets = client.AudioCaptureClient;
        if (ready != null) client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
        WaitHandle[] waits = ready == null ? [token.WaitHandle] : [token.WaitHandle, ready];
        token.ThrowIfCancellationRequested();
        client.Start();
        try
        {
            while (WaitHandle.WaitAny(waits, ready == null ? 20 : 500) != 0)
            {
                while (!token.IsCancellationRequested && packets.GetNextPacketSize() > 0)
                {
                    nint data = packets.GetBuffer(out int frames, out var state);
                    if (frames == 0) break;
                    byte[] pcm;
                    try
                    {
                        pcm = new byte[checked(frames * format.BlockAlign)];
                        if ((state & AudioClientBufferFlags.Silent) == 0) Marshal.Copy(data, pcm, 0, pcm.Length);
                    }
                    finally { packets.ReleaseBuffer(frames); }
                    if (!token.IsCancellationRequested) write(pcm);
                }
            }
        }
        finally { client.Stop(); }
    }

    private static AudioClient DefaultDevice(bool mic)
    {
        using var devices = new MMDeviceEnumerator();
        using var device = devices.GetDefaultAudioEndpoint(mic ? DataFlow.Capture : DataFlow.Render,
            mic ? Role.Console : Role.Multimedia);
        return device.AudioClient;
    }

    // Microsoft's ApplicationLoopback sample uses a virtual render endpoint,
    // not the default speakers. NAudio exposes the COM interfaces but its
    // AudioClient.ActivateAsync doesn't take process activation parameters.
    private static AudioClient ProcessLoopback(RunningApp app, CancellationToken token)
    {
        using var process = Process.GetProcessById(app.Pid);
        if (!string.Equals(process.ProcessName, app.Name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException();

        // AUDIOCLIENT_ACTIVATION_PARAMS: activation type, target PID, mode.
        const int processLoopback = 1, includeTargetProcessTree = 0;
        int[] parameters = [processLoopback, app.Pid, includeTargetProcessTree];
        var pin = GCHandle.Alloc(parameters, GCHandleType.Pinned);
        try
        {
            var variant = new PropVariant
            {
                vt = (short)VarEnum.VT_BLOB,
                blobVal = new Blob { Length = parameters.Length * sizeof(int), Data = pin.AddrOfPinnedObject() }
            };
            var completion = new Completion();
            ActivateAudioInterfaceAsync(@"VAD\Process_Loopback", typeof(IAudioClient).GUID, variant, completion, out var operation);
            try
            {
                if (!completion.Ready.Task.Wait(TimeSpan.FromSeconds(5), token)) throw new TimeoutException();
                operation.GetActivateResult(out int result, out object activated);
                Marshal.ThrowExceptionForHR(result);
                return new AudioClient((IAudioClient)activated);
            }
            finally { Marshal.ReleaseComObject(operation); }
        }
        finally { pin.Free(); }
    }

    private sealed class Completion : IActivateAudioInterfaceCompletionHandler
    {
        public readonly TaskCompletionSource Ready = new();
        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation) => Ready.TrySetResult();
    }

    [DllImport("mmdevapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    private static extern void ActivateAudioInterfaceAsync(string device, in Guid iid, in PropVariant parameters,
        IActivateAudioInterfaceCompletionHandler completion, out IActivateAudioInterfaceAsyncOperation operation);
}
