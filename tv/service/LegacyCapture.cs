using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace Service
{
    // Older AU9000 firmware lacks RGB measurement but provides a frame-capture C API.
    // This is a separate API from libvideo-capture.so and its restricted tz dependency.
    static class LegacyCapture
    {
        const string Library = "libsec-video-capture.so.0";
        const int Width = 320, Height = 180;
        const int HeaderSize = 128, GuardSize = 128;
        const int YCapacity = 1024 * 1024, UvCapacity = 2 * 1024 * 1024;
        static bool _invalidLayout;

        [DllImport("libdl.so.2")] static extern IntPtr dlopen(string name, int flags);
        [DllImport("libdl.so.2")] static extern IntPtr dlerror();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int CaptureFrame(int width, int height, IntPtr info);

        public static bool SupportsModel(string model) =>
            IntPtr.Size == 4 && RuntimeInformation.ProcessArchitecture == Architecture.Arm &&
            model != null && Regex.IsMatch(model, @"^[A-Z]{2}\d{2,3}AU9000", RegexOptions.CultureInvariant);

        public static bool Run(Action<EdgeFrame> onFrame, Action<string, string> log,
            CaptureStatus status, Func<int> delayMs, CancellationToken token)
        {
            if (_invalidLayout)
                return Fail(CaptureFailure.Hardware, "legacy capture disabled after an unexpected buffer layout; restart the app", log, status);
            if (IntPtr.Size != 4 || RuntimeInformation.ProcessArchitecture != Architecture.Arm)
                return Fail(CaptureFailure.Library, "legacy capture requires the verified ARM32 ABI", log, status);

            dlerror();
            IntPtr library = dlopen(Library, 2); // RTLD_NOW
            if (library == IntPtr.Zero)
                return Fail(CaptureFailure.Library, $"loading {Library} failed: {Marshal.PtrToStringAnsi(dlerror())}", log, status);

            try
            {
                if (!NativeLibrary.TryGetExport(library, "secvideo_api_capture_screen", out IntPtr entry))
                    return Fail(CaptureFailure.Symbols, $"{Library} has no secvideo_api_capture_screen", log, status);
                var capture = Marshal.GetDelegateForFunctionPointer<CaptureFrame>(entry);
                log("CaptureBackend", $"legacy frame capture: {Library}, request={Width}x{Height}");

                using var header = new GuardedBuffer(HeaderSize);
                using var y = new GuardedBuffer(YCapacity);
                using var uv = new GuardedBuffer(UvCapacity);
                byte[] yData = new byte[Width * Height], uvData = new byte[Width * Height / 2];
                byte[] emptyHeader = new byte[HeaderSize];
                EdgeFrame previous = null;
                long frames = 0;
                while (!token.IsCancellationRequested)
                {
                    var watch = Stopwatch.StartNew();
                    // Verified ARM32 fields: capacities at 0/4, returned dimensions at 8/12,
                    // destination pointers at 16/20, format at 24, protected flag at 28.
                    // Firmware also writes through offset 60, so a 36-byte struct is too small.
                    Marshal.Copy(emptyHeader, 0, header.Pointer, HeaderSize);
                    Marshal.WriteInt32(header.Pointer, 0, YCapacity);
                    Marshal.WriteInt32(header.Pointer, 4, UvCapacity);
                    Marshal.WriteIntPtr(header.Pointer, 16, y.Pointer);
                    Marshal.WriteIntPtr(header.Pointer, 20, uv.Pointer);
                    int ret = capture(Width, Height, header.Pointer);
                    if (!header.GuardsIntact || !y.GuardsIntact || !uv.GuardsIntact)
                    {
                        // Do not call an incompatible native ABI again on automatic retries.
                        _invalidLayout = true;
                        return Fail(CaptureFailure.Hardware, "legacy capture wrote outside a buffer", log, status);
                    }
                    if (ret != 0)
                        return Fail(CaptureFailure.Hardware,
                            ret == -4 ? "legacy capture: protected content is unavailable" : $"legacy capture failed: ret={ret}", log, status);
                    if (Marshal.ReadInt32(header.Pointer, 28) != 0)
                        return Fail(CaptureFailure.Hardware, "legacy capture: protected content is unavailable", log, status);
                    int width = Marshal.ReadInt32(header.Pointer, 8), height = Marshal.ReadInt32(header.Pointer, 12);
                    int format = Marshal.ReadInt32(header.Pointer, 24);
                    if (width < 2 || width > Width || height < 2 || height > Height || (width & 1) != 0 || (height & 1) != 0 || format != 0)
                    {
                        _invalidLayout = true;
                        return Fail(CaptureFailure.Hardware, $"unexpected legacy frame: {width}x{height}, format={format}", log, status);
                    }
                    int pixels = width * height;
                    Marshal.Copy(y.Pointer, yData, 0, pixels);
                    Marshal.Copy(uv.Pointer, uvData, 0, pixels / 2);
                    var frame = LegacyYuv.Edges(yData, uvData, width, height);
                    if (previous != null && frame.Rgb.AsSpan().SequenceEqual(previous.Rgb)) frame = previous;
                    previous = frame;

                    // Keep capture work below 10 fps; the saved delay remains an additional
                    // pacing control (20 ms => 120 ms/frame, 100 ms => 200 ms/frame).
                    int wait = Math.Max(0, 100 + delayMs() - (int)watch.ElapsedMilliseconds);
                    if (token.WaitHandle.WaitOne(wait)) return true;
                    status.Frame(frame, (int)watch.ElapsedMilliseconds, frame.Rgb.Length / 3, 0, 0);
                    onFrame(frame);
                    if (++frames == 1 || frames % 200 == 0)
                        log("LegacyFrame", $"#{frames} size={width}x{height} format=NV12 frameMs={watch.ElapsedMilliseconds}");
                }
                return true;
            }
            finally { NativeLibrary.Free(library); }
        }

        static bool Fail(CaptureFailure failure, string message, Action<string, string> log, CaptureStatus status)
        {
            log("CaptureError", message);
            status.Failed(failure, message);
            return false;
        }

        sealed class GuardedBuffer : IDisposable
        {
            readonly IntPtr _allocation;
            readonly int _size;
            public IntPtr Pointer { get; }
            public GuardedBuffer(int size)
            {
                _size = size;
                _allocation = Marshal.AllocHGlobal(size + 2 * GuardSize);
                Pointer = IntPtr.Add(_allocation, GuardSize);
                var guard = new byte[GuardSize];
                for (int i = 0; i < guard.Length; i++) guard[i] = 0xA5;
                Marshal.Copy(guard, 0, _allocation, guard.Length);
                Marshal.Copy(guard, 0, IntPtr.Add(Pointer, size), guard.Length);
            }
            public bool GuardsIntact
            {
                get
                {
                    for (int i = 0; i < GuardSize; i++)
                        if (Marshal.ReadByte(_allocation, i) != 0xA5 || Marshal.ReadByte(Pointer, _size + i) != 0xA5) return false;
                    return true;
                }
            }
            public void Dispose() => Marshal.FreeHGlobal(_allocation);
        }
    }
}
