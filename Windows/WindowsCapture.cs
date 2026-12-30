using System.Collections;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Reelback;

internal sealed class WindowsCapture : IDisposable
{
    private readonly Thread worker;
    private readonly Lock gate = new();
    private SafeFileHandle? encoder;
    private volatile bool stopping;

    public WindowsCapture(string ffmpeg, RunningApp? app, Action<byte[], bool> write, Action<string> failed)
    {
        worker = new Thread(() => Capture(ffmpeg, app, write, failed))
        {
            Name = "Rewind Cat video", IsBackground = true
        };
        worker.Start();
    }

    public void Dispose()
    {
        lock (gate)
        {
            stopping = true;
            encoder?.Dispose(); // Kills FFmpeg and unblocks the pipe reader.
        }
        if (Thread.CurrentThread != worker) worker.Join(1000);
    }

    private void Capture(string ffmpeg, RunningApp? app, Action<byte[], bool> write, Action<string> failed)
    {
        string error = app == null ? "Rewind Cat couldn't start screen recording. Check your main display and try again."
            : $"Rewind Cat couldn't record {app.Name}. Check that its window is open and not minimized.";
        try
        {
            var chunk = new byte[64 * 1024];
            foreach (var command in Commands(app))
            {
                // An HWND can be recycled between enumeration and an encoder probe.
                if (stopping || app != null && !WindowsApps.OwnsWindow(app)) break;
                using var pipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable, chunk.Length);
                using var job = Encoder.Start(ffmpeg, command, pipe);
                lock (gate)
                {
                    if (stopping) return;
                    encoder = job;
                }

                // Probe by actually encoding, not by trusting a driver or encoder
                // listing. Never switch encoders underneath an existing replay.
                bool started = false;
                using var timeout = new System.Threading.Timer(_ => job.Dispose(), null, 4000, Timeout.Infinite);
                var reader = new H264Reader((frame, keyframe) =>
                {
                    if (stopping || job.IsClosed) return;
                    if (!started)
                    {
                        if (app != null && !WindowsApps.OwnsWindow(app)) throw new InvalidOperationException();
                        timeout.Change(Timeout.Infinite, Timeout.Infinite);
                        started = true;
                        if (app == null) error = "Screen recording stopped. Check your display and start recording again.";
                    }
                    write(frame, keyframe);
                });
                try
                {
                    int count;
                    while (!stopping && (count = pipe.Read(chunk)) > 0)
                        reader.Push(chunk.AsSpan(0, count));
                }
                catch (Exception e) when (!started && e is IOException or InvalidDataException) { }
                if (started) break;
            }
        }
        catch (Exception) { /* Report the failing device, not driver errors or paths. */ }
        if (!stopping) failed(error);
    }

    // DEVMODEW. EnumDisplaySettings returns physical pixels even with mixed DPI.
    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DisplayMode
    {
        [FieldOffset(68)] public short Size;
        [FieldOffset(84)] public int Orientation;
        [FieldOffset(172)] public int Width;
        [FieldOffset(176)] public int Height;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplaySettingsW(nint device, int mode, ref DisplayMode display);

    private static IEnumerable<string> Commands(RunningApp? app)
    {
        var display = new DisplayMode { Size = (short)Marshal.SizeOf<DisplayMode>() };
        if (app == null && !EnumDisplaySettingsW(0, -1, ref display)) yield break;
        var (w, h) = app == null ? (display.Width, display.Height) : WindowsApps.ClientSize((nint)app.Window);
        if (w < 2 || h < 2) yield break;
        double scale = Math.Min(1, Math.Min(1920d / w, 1080d / h));
        int width = Math.Max(2, (int)Math.Round(w * scale / 2) * 2);
        int height = Math.Max(2, (int)Math.Round(h * scale / 2) * 2);

        const string nvidia = "-c:v h264_nvenc -preset p3 -tune ll -zerolatency 1 -delay 0 -forced-idr 1";
        const string intel = "-c:v h264_qsv -preset veryfast -async_depth 1 -adaptive_i 0 -forced_idr 1";
        const string amd = "-c:v h264_amf -usage ultralowlatency -quality speed -async_depth 1 -forced_idr 1";
        const string software = "-c:v libx264 -preset ultrafast -tune zerolatency -threads 4 -forced-idr 1 -x264-params repeat-headers=1:scenecut=0";
        string[] codecs = [intel, nvidia, amd, software];
        string convert = $"scale={width}:{height}:flags=fast_bilinear,format=nv12,setsar=1";

        // DXGI output zero is the primary display, but duplication supplies an
        // unrotated texture. For a rotated display, GDI returns it upright.
        if (display.Orientation == 0)
        {
            string source = app == null ? "-filter_complex ddagrab=output_idx=0:framerate=30:dup_frames=1"
                : $"-filter_complex gfxcapture=hwnd={app.Window}:width={width}:height={height}:resize_mode=scale_aspect:max_framerate=30,fps=30";
            string scaled = $"{source},scale_d3d11=width={width}:height={height}:format=nv12";
            string gpu = app != null || width == w && height == h ? source : scaled;
            yield return $"{gpu} {nvidia}";
            yield return $"{gpu} {amd}";
            yield return $"{scaled},hwdownload,format=nv12 {intel}";
            // Also works with older FFmpeg builds and on hybrid GPU laptops
            // where the hardware encoder doesn't own the display's texture.
            foreach (var codec in codecs) yield return $"{source},hwdownload,format=bgra,{convert} {codec}";
        }
        if (app != null) yield break; // Never substitute a desktop capture for a window.
        string gdi = "-f gdigrab -framerate 30 -offset_x 0 -offset_y 0 " +
                     $"-video_size {w}x{h} -i desktop -vf {convert}";
        if (display.Orientation == 0) yield return $"{gdi} {software}";
        else foreach (var codec in codecs) yield return $"{gdi} {codec}";
    }

    private static class Encoder
    {
        private const string Options = "-nostdin -hide_banner -loglevel quiet -nostats -xerror -filter_threads 2 -filter_complex_threads 2";
        // Put headers before every IDR and the delimiter *before* those headers.
        private const string Output = "-an -r 30 -fps_mode cfr -g 30 -bf 0 -force_key_frames expr:gte(n,n_forced*30) " +
            "-b:v 4M -maxrate 4M -bufsize 4M -aud 0 -bsf:v dump_extra=freq=keyframe,h264_metadata=aud=insert " +
            "-flush_packets 1 -f h264 pipe:1";

        // Assign the child to a kill-on-close job *at creation*. Process.Start
        // followed by AssignProcessToJobObject leaves a parent-crash race.
        public static SafeFileHandle Start(string path, string command, AnonymousPipeServerStream pipe)
        {
            var job = CreateJobObjectW(0, 0);
            try
            {
                var limits = new JobLimits { Flags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                Check(!job.IsInvalid && SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<JobLimits>()));
                using var writer = pipe.ClientSafePipeHandle;
                Launch(Path.GetFullPath(path), command, job, writer);
                return job;
            }
            catch
            {
                job.Dispose();
                throw;
            }
        }

        private static void Launch(string path, string command, SafeFileHandle job, SafePipeHandle output)
        {
            using var sink = File.OpenHandle(@"\\.\NUL", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Inheritable);
            var start = new StartupInfo
            {
                Size = Marshal.SizeOf<StartupInfo>(), Flags = 0x100, // STARTF_USESTDHANDLES
                Input = sink.DangerousGetHandle(), Output = output.DangerousGetHandle(), Error = sink.DangerousGetHandle()
            };
            nint size = 0;
            InitializeProcThreadAttributeList(0, 2, 0, ref size);
            var memory = Marshal.AllocHGlobal(size + 3 * nint.Size);
            try
            {
                Check(InitializeProcThreadAttributeList(memory, 2, 0, ref size));
                start.Attributes = memory;
                // Both attribute values must stay alive until the list is deleted.
                nint handles = memory + size;
                Marshal.WriteIntPtr(handles, job.DangerousGetHandle());
                Marshal.WriteIntPtr(handles, nint.Size, start.Input);
                Marshal.WriteIntPtr(handles, 2 * nint.Size, start.Output);
                const int jobList = 0x2000D, handleList = 0x20002;
                Check(UpdateProcThreadAttribute(memory, 0, jobList, handles, nint.Size, 0, 0));
                Check(UpdateProcThreadAttribute(memory, 0, handleList, handles + nint.Size, 2 * nint.Size, 0, 0));

                // FFREPORT would otherwise make FFmpeg silently log to disk.
                string environment = string.Join('\0', Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
                    .Where(e => !string.Equals((string)e.Key, "FFREPORT", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(e => (string)e.Key, StringComparer.OrdinalIgnoreCase).Select(e => $"{e.Key}={e.Value}")) + "\0\0";
                const int noWindow = 0x08000000, extendedStartup = 0x80000, unicodeEnvironment = 0x400;
                var args = new StringBuilder($"\"{path}\" {Options} {command} {Output}");
                Check(CreateProcessW(path, args, 0, 0, true, noWindow | extendedStartup | unicodeEnvironment,
                    environment, Path.GetDirectoryName(path), ref start, out var child));
                CloseHandle(child.Thread);
                CloseHandle(child.Process);
            }
            finally
            {
                if (start.Attributes != 0) DeleteProcThreadAttributeList(memory);
                Marshal.FreeHGlobal(memory);
            }
        }

        private static void Check(bool success)
        {
            if (!success) throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobLimits
        {
            public long ProcessTime, JobTime;
            public int Flags;
            public nint MinWorkingSet, MaxWorkingSet;
            public int ProcessLimit;
            public nint Affinity;
            public int Priority, Scheduling;
            public long Reads, Writes, Other, BytesRead, BytesWritten, OtherBytes;
            public nint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfo
        {
            public int Size;
            public nint Reserved, Desktop, Title;
            public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
            public short Show, ReservedSize;
            public nint ReservedData, Input, Output, Error, Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ChildInfo
        {
            public nint Process, Thread;
            public int ProcessId, ThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeFileHandle CreateJobObjectW(nint attributes, nint name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref JobLimits limits, int length);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool UpdateProcThreadAttribute(nint list, int flags, nint key, nint value, nint size, nint previous, nint returned);
        [DllImport("kernel32.dll")]
        private static extern void DeleteProcThreadAttributeList(nint list);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessW(string path, StringBuilder args, nint processSecurity, nint threadSecurity,
            bool inherit, int flags, string environment, string? directory, ref StartupInfo start, out ChildInfo child);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(nint handle);
    }
}
