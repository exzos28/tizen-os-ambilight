using System;
using System.Runtime.InteropServices;
using static System.FormattableString;

namespace Service
{
    // The screen through Samsung's older capture API, secvideo_api_capture_screen in
    // libsec-video-capture.so.0 (not the video plane's libvideo-capture). Its structure was mapped
    // and tested on an AU9000 (Tizen 6.0, ARM32) by its owner in #55; docs/RESEARCH.md has the
    // details. Nothing is known about other models, so ScreenSource runs it only when the TV has
    // neither the hardware capture nor the video plane, behind a CrashGuard.
    //
    // The request is 320×180; the frame comes back as packed NV12, full range, at most that size.
    // Header fields (ARM32): buffer capacities at 0 / 4, the returned size at 8 / 12, the Y / UV
    // buffer pointers at 16 / 20, the format at 24 (0 = 4:2:0, the only one seen; by HyperTizen's
    // notes 1 = 4:2:2, 2 = 4:4:4, 3 = no signal), a flag at 28 (only 0 seen; logged when it
    // changes). The firmware writes up to offset 60, so the header is 128 bytes, cleared before
    // every call. Every buffer has a guard band on both sides: a write into one means the structure
    // differs on this TV, and the capture is never called again (OutsideBuffers → Unusable).
    //
    // Codes (Capture): the library's own plus FormatBase + format and OutsideBuffers, read by
    // VideoPlaneCapture.ScreenMeaning. The library and the buffers live for the rest of the process.
    sealed unsafe class SecScreenCapture : IVideoPlaneSource
    {
        [DllImport("libdl.so.2")] static extern IntPtr dlopen(string filename, int flags);
        [DllImport("libdl.so.2")] static extern IntPtr dlerror();
        const int RTLD_NOW = 2;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int CaptureScreen(int width, int height, IntPtr info);

        public const string Library = "libsec-video-capture.so.0";
        public const string Function = "secvideo_api_capture_screen";
        public const int Width = 320, Height = 180;
        public const int FormatBase = VideoPlaneCapture.ScreenFormatBase, OutsideBuffers = VideoPlaneCapture.ScreenOutsideBuffers,
                         Odd = VideoPlaneCapture.ScreenOdd;

        const int HeaderBytes = 128, GuardBytes = 128;
        const int YCapacity = 1024 * 1024, UvCapacity = 2 * 1024 * 1024;
        const int OffYSize = 0, OffUvSize = 4, OffWidth = 8, OffHeight = 12, OffY = 16, OffUv = 20,
                  OffFormat = 24, OffFlag = 28;
        const byte Guard = 0xA5;

        private readonly CaptureScreen _call;
        private readonly Action<string, string> _log;
        private readonly GuardedBuffer _header = new GuardedBuffer(HeaderBytes);
        private readonly GuardedBuffer _y = new GuardedBuffer(YCapacity);
        private readonly GuardedBuffer _uv = new GuardedBuffer(UvCapacity);
        private int _lastFlag;
        private string _lastOdd;

        private SecScreenCapture(CaptureScreen call, Action<string, string> log)
        {
            _call = call;
            _log = log;
        }

        // Capture calls that returned, for CrashGuard.
        public long Calls { get; private set; }

        public string Label => "screen capture";
        public bool FullRange => true;
        public ReadOnlySpan<byte> Y => _y.Span;
        public ReadOnlySpan<byte> C => _uv.Span;

        public PlaneCode Meaning(int rc) => VideoPlaneCapture.ScreenMeaning(rc);

        public string UnusableReason(int rc) =>
            $"{Function} wrote outside its buffers: its structure differs on this TV, so it stays off";

        public int Capture(out int retW, out int retH, out int retYPitch, out int retCPitch)
        {
            IntPtr h = _header.Pointer;
            _header.Span.Clear();
            Marshal.WriteInt32(h, OffYSize, YCapacity);
            Marshal.WriteInt32(h, OffUvSize, UvCapacity);
            Marshal.WriteInt32(h, OffY, _y.Pointer.ToInt32());
            Marshal.WriteInt32(h, OffUv, _uv.Pointer.ToInt32());

            int ret = _call(Width, Height, h);
            Calls++;

            retW = Marshal.ReadInt32(h, OffWidth);
            retH = Marshal.ReadInt32(h, OffHeight);
            retYPitch = retW;   // packed planes
            retCPitch = retW;
            if (!_header.GuardsIntact || !_y.GuardsIntact || !_uv.GuardsIntact) return OutsideBuffers;

            int flag = Marshal.ReadInt32(h, OffFlag);
            if (flag != _lastFlag)
            {
                _log("ScreenFlag", Invariant($"{_lastFlag} -> {flag} (ret {ret})"));
                _lastFlag = flag;
            }
            int format = Marshal.ReadInt32(h, OffFormat);
            if (ret != 0) return ret < FormatBase ? ret : OddValue("ret", ret);
            if (format < 0 || format > 3) return OddValue("format", format);
            return format == 0 ? 0 : FormatBase + format;
        }

        // A value our own codes can't carry: an error, logged when it changes.
        private int OddValue(string field, int value)
        {
            string odd = Invariant($"{field} {value}");
            if (odd != _lastOdd) _log("ScreenOdd", odd);
            _lastOdd = odd;
            return Odd;
        }

        // Loads the library. On failure returns null with the failure kind and a message.
        public static SecScreenCapture Load(Action<string, string> log, out CaptureFailure failure, out string error)
        {
            failure = CaptureFailure.None;
            error = null;
            if (IntPtr.Size != 4 || RuntimeInformation.ProcessArchitecture != Architecture.Arm)
            {
                failure = CaptureFailure.Library;
                error = $"screen capture: the structure is only known for 32-bit ARM, this process is {RuntimeInformation.ProcessArchitecture}";
                return null;
            }
            dlerror();   // clear an error left by the runtime binding libdl
            IntPtr lib = dlopen(Library, RTLD_NOW);
            if (lib == IntPtr.Zero)
            {
                failure = CaptureFailure.Library;
                error = $"{Library}: {Marshal.PtrToStringAnsi(dlerror()) ?? "no error text"}";
                log("ScreenLoad", error);
                return null;
            }
            if (!NativeLibrary.TryGetExport(lib, Function, out IntPtr fn))
            {
                failure = CaptureFailure.Symbols;
                error = $"missing symbol: {Function} in {Library}";
                log("ScreenLoad", error);
                return null;
            }
            log("ScreenLoad", Invariant($"{Library}, request {Width}x{Height}"));
            return new SecScreenCapture(Marshal.GetDelegateForFunctionPointer<CaptureScreen>(fn), log);
        }

        // Native memory with a guard band before and after it; never freed (the library may keep
        // the pointers).
        private sealed class GuardedBuffer
        {
            private readonly IntPtr _allocation;
            private readonly int _size;

            public GuardedBuffer(int size)
            {
                _size = size;
                _allocation = Marshal.AllocHGlobal(size + 2 * GuardBytes);
                Pointer = IntPtr.Add(_allocation, GuardBytes);
                new Span<byte>((void*)_allocation, GuardBytes).Fill(Guard);
                Span.Clear();
                new Span<byte>((void*)IntPtr.Add(Pointer, size), GuardBytes).Fill(Guard);
            }

            public IntPtr Pointer { get; }
            public Span<byte> Span => new Span<byte>((void*)Pointer, _size);

            public bool GuardsIntact => Intact((byte*)_allocation) && Intact((byte*)Pointer + _size);

            private static bool Intact(byte* band)
            {
                for (int i = 0; i < GuardBytes; i++)
                    if (band[i] != Guard) return false;
                return true;
            }
        }
    }
}
