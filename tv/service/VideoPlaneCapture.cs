using System;
using System.Threading;
using static System.FormattableString;

namespace Service
{
    // What a capture call's code means. Each library has its own codes, so each source says.
    enum PlaneCode
    {
        Frame,      // a picture in Y / C
        NoPicture,  // nothing to capture right now (a menu, no signal): normal, the strip goes dark
        Protected,  // protected video, which the TV keeps from apps: dark, too
        Unusable,   // this capture can't work in this process: the run fails for good (Library)
        Error,      // anything else: MaxErrors in a row fail the run, and CaptureLoop retries
    }

    // One software capture of the picture as NV12 (SecVideoPlane, SecScreenCapture on a TV, a fake
    // in the tests).
    interface IVideoPlaneSource
    {
        // For messages: "video capture", "screen capture".
        string Label { get; }
        // Captures a frame into Y / C. Returns the library's code and the geometry fields it filled
        // in; on an error they are whatever it left there.
        int Capture(out int retW, out int retH, out int retYPitch, out int retCPitch);
        PlaneCode Meaning(int rc);
        // Why a code that means Unusable ends this capture, for the status.
        string UnusableReason(int rc);
        // Full-range NV12 (0–255) rather than video range (16–235).
        bool FullRange { get; }
        ReadOnlySpan<byte> Y { get; }
        ReadOnlySpan<byte> C { get; }
    }

    // Takes the pictures of a software capture (HyperHdrFeed: the full frame for HyperHDR, #74).
    // Wanted is read before every frame, so nothing is downsampled while nobody wants it.
    interface IPictureSink
    {
        bool Wanted { get; }
        void Offer(PictureFrame picture);
    }

    // The loop of the software captures (the video plane, secvideo_api_capture_video_main; the
    // screen, secvideo_api_capture_screen): samples the same edge spots as the hardware capture
    // (Capture.Run). CaptureSources runs it next to Capture.Run (VideoPlaneSource, ScreenSource), on
    // its own CaptureLoop thread, with the same contract: true on a clean stop (token cancelled),
    // false on failure, every frame to onFrame and status. Its "no picture" frames (black, one
    // failed read) don't count as a picture for FrameArbiter.
    //
    // What each code means comes from the source (PlaneCode). A Frame whose size can't be read
    // (Nv12EdgeSampler.TryResolve; a 0×0 size after a known one is fine) is an Error. Without a
    // picture (NoPicture, Protected) the strip goes dark after BlankAfterMs; the status then reports
    // lastBadRet NoPicture (-1) or Protected (-4), whatever the library's code, which is logged. An
    // error whose code is -1 or -4 (the screen capture's -1) is reported as -1001 / -1004, so the
    // launcher doesn't take it for "no picture".
    //
    // With a picture sink that wants them, every frame also becomes a PictureFrame
    // (Nv12Downsampler), from the same capture call.
    //
    // The video plane's codes (SecVideoPlane): 0 a frame; -1 no picture right now (a menu, the TV's
    // own UI, short gaps during playback); -4 protected video; -95 the implementation library isn't
    // loaded (SecVideoPlane.Load explains why); else an error.
    //
    // Tizen-independent, so it is unit-tested in CI.
    static class VideoPlaneCapture
    {
        public const int NoPicture = -1, Protected = -4, NotImplemented = -95;

        // The video plane's codes (secvideo_api_capture_video_main), see above, plus
        // VideoOutsideBuffers (SecVideoPlane: it wrote into a guard band, unusable).
        public const int VideoOutsideBuffers = 2000;
        public static PlaneCode VideoMainMeaning(int rc) => rc switch
        {
            0 => PlaneCode.Frame,
            NoPicture => PlaneCode.NoPicture,
            Protected => PlaneCode.Protected,
            NotImplemented => PlaneCode.Unusable,
            VideoOutsideBuffers => PlaneCode.Unusable,
            _ => PlaneCode.Error,
        };
        public const string VideoMainUnusable = "video capture is not available on this TV (secvideo_api_capture_video_main returned -95)";

        // The screen capture's codes (secvideo_api_capture_screen, SecScreenCapture): the library's
        // own (0 a frame; -4 protected video; anything else an error, -1 included: a wrong
        // parameter or the capture lock, not "no picture"), plus ScreenFormatBase + the format of
        // a frame that isn't 4:2:0 (3 = no signal: no picture; 1, 2 = 4:2:2, 4:4:4: an error),
        // ScreenOutsideBuffers (it wrote into a guard band: unusable) and ScreenOdd (a return code
        // of 1000 or more, or a format outside 0–3: an error).
        public const int ScreenFormatBase = 1000, ScreenOutsideBuffers = 2000, ScreenOdd = 3000;
        public static PlaneCode ScreenMeaning(int rc) => rc switch
        {
            0 => PlaneCode.Frame,
            Protected => PlaneCode.Protected,
            ScreenFormatBase + 3 => PlaneCode.NoPicture,
            ScreenOutsideBuffers => PlaneCode.Unusable,
            _ => PlaneCode.Error,
        };

        public sealed class Timing
        {
            public int FrameMs = 80;       // ~12 fps, faster than the hardware capture's ~7
            public int IdleMs = 300;       // poll while there is no picture
            public int BlankAfterMs = 700; // without a frame for this long the strip goes dark
            public int MaxErrors = 50;     // errors in a row that end the run
        }

        public static bool Run(IVideoPlaneSource source, int h, int v, Action<EdgeFrame> onFrame,
            Action<string, string> log, CaptureStatus status, CancellationToken token, Timing timing = null,
            IPictureSink pictures = null)
        {
            timing ??= new Timing();
            int lastW = 0, lastH = 0;
            int errors = 0, lastRc = 0;
            var colors = new byte[2 * (h + v) * 3];
            var black = new EdgeFrame(h, v, new byte[colors.Length]);
            EdgeFrame frame = null;
            long lastPictureTicks = Environment.TickCount64;
            long lastFrameStart = -1; // start of the previous call, when it gave a picture
            bool loggedFirst = false;
            long pictureCount = 0, pictureMs = 0;   // the first 100 pictures' downsampling time, logged once

            while (!token.IsCancellationRequested)
            {
                long start = Environment.TickCount64;
                int rc = source.Capture(out int retW, out int retH, out int yPitch, out int cPitch);
                int callMs = (int)(Environment.TickCount64 - start);

                if (rc != lastRc)
                {
                    log("VideoPlaneRc", Invariant($"{lastRc} -> {rc} ({retW}x{retH} pitch {yPitch}/{cPitch}, {callMs} ms)"));
                    lastRc = rc;
                }

                var meaning = source.Meaning(rc);
                if (meaning == PlaneCode.Frame
                    && Nv12EdgeSampler.TryResolve(retW, retH, yPitch, cPitch, source.Y.Length, source.C.Length, ref lastW, ref lastH, out var g)
                    && Nv12EdgeSampler.Sample(source.Y, source.C, g, h, v, colors, source.FullRange))
                {
                    errors = 0;
                    lastPictureTicks = Environment.TickCount64;
                    if (!loggedFirst)
                    {
                        log("VideoPlaneFrame", Invariant($"{g.W}x{g.H} pitch {g.YPitch}/{g.CPitch}, {callMs} ms"));
                        loggedFirst = true;
                    }
                    // A frame handed out is never changed (outputs and the status may keep it).
                    if (frame == null || !colors.AsSpan().SequenceEqual(frame.Rgb))
                        frame = new EdgeFrame(h, v, (byte[])colors.Clone());
                    // frameMs is the frame period (the launcher shows fps from it), not the call's
                    // 4–8 ms: the loop waits out FrameMs between calls.
                    int periodMs = lastFrameStart >= 0 ? (int)(start - lastFrameStart) : Math.Max(callMs, timing.FrameMs);
                    lastFrameStart = start;
                    status.Frame(frame, periodMs, 1, 0, 0);
                    onFrame(frame);
                    if (pictures != null && pictures.Wanted) OfferPicture(source, g, pictures, log, ref pictureCount, ref pictureMs);
                    // The frame period counts the sampling and downsampling too.
                    Wait(token, timing.FrameMs - (int)(Environment.TickCount64 - start));
                    continue;
                }

                if (meaning == PlaneCode.Unusable)
                {
                    status.Failed(CaptureFailure.Library, source.UnusableReason(rc));
                    return false;
                }

                lastFrameStart = -1; // a gap isn't a frame period
                bool noPicture = meaning == PlaneCode.NoPicture || meaning == PlaneCode.Protected;
                if (noPicture)
                {
                    errors = 0;
                }
                else if (++errors >= timing.MaxErrors)
                {
                    // A Frame here: one whose size or pitch can't be read (retW × retH, pitches).
                    status.Failed(CaptureFailure.Hardware, meaning == PlaneCode.Frame
                        ? Invariant($"{source.Label} returns frames it can't read: {retW}x{retH}, pitch {yPitch}/{cPitch}")
                        : Invariant($"{source.Label} failed {errors} times in a row (last code {rc})"));
                    return false;
                }

                if (Environment.TickCount64 - lastPictureTicks >= timing.BlankAfterMs)
                {
                    int statusRc = meaning == PlaneCode.NoPicture ? NoPicture
                        : meaning == PlaneCode.Protected ? Protected
                        : rc == NoPicture || rc == Protected ? rc - 1000 : rc;
                    status.Frame(black, callMs, 1, 1, statusRc);
                    onFrame(black);
                    frame = black;
                }
                Wait(token, timing.IdleMs - callMs);
            }
            return true;
        }

        private static void OfferPicture(IVideoPlaneSource source, PlaneGeometry g, IPictureSink pictures,
            Action<string, string> log, ref long count, ref long totalMs)
        {
            long start = Environment.TickCount64;
            var picture = Nv12Downsampler.Downsample(source.Y, source.C, g, source.FullRange);
            if (picture == null) return;
            long ms = Environment.TickCount64 - start;
            pictures.Offer(picture);
            if (count < 100)
            {
                totalMs += ms;
                if (++count == 1) log("PictureFirst", Invariant($"{picture.Width}x{picture.Height} from {g.W}x{g.H}, {ms} ms (with JIT)"));
                else if (count == 100) log("PictureTime", Invariant($"{picture.Width}x{picture.Height} from {g.W}x{g.H}, {totalMs / 100.0:0.0} ms on average over 100"));
            }
        }

        private static void Wait(CancellationToken token, int ms)
        {
            if (ms > 0) token.WaitHandle.WaitOne(ms);
        }
    }
}
