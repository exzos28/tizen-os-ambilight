using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace Service
{
    // The TV's video plane through Samsung's software capture, secvideo_api_capture_video_main in
    // libvideo-capture: the call Samsung's own Hue Sync support (Tizen.TV.System.ContentAnalysis,
    // SwCaptureControl) makes, with the same request (960×540) and buffers (518400 bytes each).
    // Runs next to the hardware capture (CaptureSources, VideoPlaneSource). docs/RESEARCH.md has the
    // background; the libtzcapturec stub idea comes from TizenAmbilight (MIT,
    // github.com/RitwickVerma/TizenAmbilight, PR #17 and issue #2).
    //
    // Loading (Load), each step logged:
    //   1. libtzcapturec.so: the capture implementation lists it as a dependency, and an app may not
    //      open the system's copy (EPERM on Tizen 6.0 and 8.0). It is only used for protected video,
    //      so if the system's copy is refused, our stub (res/libtzcapturec.so, every function fails)
    //      is loaded RTLD_GLOBAL in its place. Protected video stays uncapturable (code -4).
    //   2. libvideo-capture-impl-sec: preloaded RTLD_GLOBAL from where the firmware keeps it
    //      (/prd/usr/lib on Tizen 8, /usr/lib with a .0.1.0 suffix on 2021 TVs). Not fatal: some
    //      firmware loads it by itself.
    //   3. libvideo-capture and the function. Their failures are the Library / Symbols failures.
    //
    // The library writes into buffers we own. They live for the rest of the process (the library
    // may keep the pointers), and the libraries stay loaded.
    sealed unsafe class SecVideoPlane : IVideoPlaneSource
    {
        [DllImport("libdl.so.2")] static extern IntPtr dlopen(string filename, int flags);
        [DllImport("libdl.so.2")] static extern IntPtr dlerror();
        const int RTLD_LAZY = 1, RTLD_NOW = 2, RTLD_GLOBAL = 0x100;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int CaptureVideoMain(int reqWidth, int reqHeight, IntPtr param);

        const string StubName = "libtzcapturec.so";
        const string Function = "secvideo_api_capture_video_main";
        static readonly string[] ImplPaths = {
            "/prd/usr/lib/libvideo-capture-impl-sec.so",
            "/usr/lib/libvideo-capture-impl-sec.so.0.1.0",
            "/usr/lib/libvideo-capture-impl-sec.so",
            "libvideo-capture-impl-sec.so.0.1.0",
            "libvideo-capture-impl-sec.so",
        };
        static readonly string[] LibraryPaths = {
            "libvideo-capture.so.0.1.0",
            "libvideo-capture.so",
            "/usr/lib/libvideo-capture.so.0.1.0",
        };

        // secvideo_capture_param, as Samsung's binding declares it. Only the fields Samsung's code
        // sets are written; the rest stays zero. Offsets for a 32-bit process; the tail after
        // ret_c_pitch (a 64-bit timestamp, flip, rotation, cache flags) is not used, and the
        // buffer is large enough whatever its alignment.
        const int ParamBytes = 256;
        const int OffYSize = 0x00, OffCSize = 0x04, OffRetWidth = 0x08, OffRetHeight = 0x0c,
                  OffYAddr = 0x10, OffCAddr = 0x14, OffYPitch = 0x2c, OffCPitch = 0x30;
        const int PlaneBytes = Nv12EdgeSampler.MaxW * Nv12EdgeSampler.MaxH;   // 518400, both planes, like Samsung

        private readonly CaptureVideoMain _call;
        private readonly IntPtr _param, _y, _c;

        private SecVideoPlane(CaptureVideoMain call)
        {
            _call = call;
            _param = Marshal.AllocHGlobal(ParamBytes);
            _y = Marshal.AllocHGlobal(PlaneBytes);
            _c = Marshal.AllocHGlobal(PlaneBytes);
            new Span<byte>((void*)_param, ParamBytes).Clear();
            new Span<byte>((void*)_y, PlaneBytes).Clear();
            new Span<byte>((void*)_c, PlaneBytes).Clear();
            Marshal.WriteInt32(_param, OffYSize, PlaneBytes);
            Marshal.WriteInt32(_param, OffCSize, PlaneBytes);
            Marshal.WriteInt32(_param, OffYAddr, _y.ToInt32());
            Marshal.WriteInt32(_param, OffCAddr, _c.ToInt32());
        }

        public string Label => "video capture";
        public PlaneCode Meaning(int rc) => VideoPlaneCapture.VideoMainMeaning(rc);
        public string UnusableReason(int rc) => VideoPlaneCapture.VideoMainUnusable;
        public bool FullRange => false;
        public ReadOnlySpan<byte> Y => new ReadOnlySpan<byte>((void*)_y, PlaneBytes);
        public ReadOnlySpan<byte> C => new ReadOnlySpan<byte>((void*)_c, PlaneBytes);

        public int Capture(out int retW, out int retH, out int retYPitch, out int retCPitch)
        {
            int rc = _call(Nv12EdgeSampler.MaxW, Nv12EdgeSampler.MaxH, _param);
            retW = Marshal.ReadInt32(_param, OffRetWidth);
            retH = Marshal.ReadInt32(_param, OffRetHeight);
            retYPitch = Marshal.ReadInt32(_param, OffYPitch);
            retCPitch = Marshal.ReadInt32(_param, OffCPitch);
            return rc;
        }

        // Loads the libraries (see the class comment). On failure returns null with the failure
        // kind and a message that ends with the load steps, for the status and a TV report.
        public static SecVideoPlane Load(string stubDir, Action<string, string> log, out CaptureFailure failure, out string error)
        {
            failure = CaptureFailure.None;
            error = null;
            var steps = new List<string>();

            if (IntPtr.Size != 4)
            {
                failure = CaptureFailure.Library;
                error = $"video capture: {IntPtr.Size * 8}-bit process, the capture structure is only known for 32-bit";
                return null;
            }

            // 1. libtzcapturec: the system's, else our stub.
            if (Open(StubName, RTLD_LAZY | RTLD_GLOBAL, out string sysErr) != IntPtr.Zero)
                steps.Add("tzcapturec: system");
            else if (Open(Path.Combine(stubDir, StubName), RTLD_NOW | RTLD_GLOBAL, out string stubErr) != IntPtr.Zero)
                steps.Add($"tzcapturec: stub (system: {sysErr})");
            else
                steps.Add($"tzcapturec: none (system: {sysErr}; stub: {stubErr})");

            // 2. The implementation, if the firmware has it where we know.
            string impl = null;
            var implErrors = new List<string>();
            foreach (var path in ImplPaths)
            {
                if (Open(path, RTLD_NOW | RTLD_GLOBAL, out string err) != IntPtr.Zero) { impl = path; break; }
                implErrors.Add(err);   // dlerror names the file
            }
            // Only the interesting failures: a missing file at one of the guessed paths is expected.
            implErrors.RemoveAll(e => e.Contains("No such file"));
            steps.Add(impl != null ? $"impl: {impl}"
                : implErrors.Count == 0 ? "impl: not at a known path" : "impl: " + string.Join("; ", implErrors));

            // 3. The library and the function.
            IntPtr lib = IntPtr.Zero;
            var libErrors = new List<string>();
            foreach (var path in LibraryPaths)
            {
                lib = Open(path, RTLD_NOW, out string err);
                if (lib != IntPtr.Zero) { steps.Add($"library: {path}"); break; }
                if (!libErrors.Contains(err)) libErrors.Add(err);   // dlerror names the file
            }

            string Steps() => string.Join(" | ", steps);
            if (lib == IntPtr.Zero)
            {
                bool eperm = libErrors.Exists(e => e.Contains("Operation not permitted"));
                failure = CaptureFailure.Library;
                error = "libvideo-capture: " + string.Join("; ", libErrors)
                      + (eperm ? " (the TV refuses it to this app: install with a Partner certificate)" : "")
                      + " | " + Steps() + " | files: " + CaptureFiles();
                log("VideoPlaneLoad", error);
                return null;
            }
            if (!NativeLibrary.TryGetExport(lib, Function, out IntPtr fn))
            {
                failure = CaptureFailure.Symbols;
                error = $"missing symbol: {Function} | {Steps()}";
                log("VideoPlaneLoad", error);
                return null;
            }

            log("VideoPlaneLoad", Steps());
            return new SecVideoPlane(Marshal.GetDelegateForFunctionPointer<CaptureVideoMain>(fn));
        }

        private static IntPtr Open(string path, int flags, out string error)
        {
            dlerror();   // clear an error left by the runtime binding libdl
            IntPtr h = dlopen(path, flags);
            error = h == IntPtr.Zero ? Marshal.PtrToStringAnsi(dlerror()) ?? "no error text" : null;
            return h;
        }

        // The capture libraries this TV has, for a report when loading fails.
        private static string CaptureFiles()
        {
            var found = new List<string>();
            foreach (var dir in new[] { "/usr/lib", "/prd/usr/lib" })
            {
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (var f in Directory.GetFiles(dir))
                    {
                        string name = Path.GetFileName(f);
                        if (name.Contains("video-capture") || name.Contains("tzcapture")) found.Add(f);
                    }
                }
                catch (Exception ex) { found.Add($"{dir}: {ex.GetType().Name}"); }
            }
            return found.Count == 0 ? "none" : string.Join(", ", found);
        }
    }
}
