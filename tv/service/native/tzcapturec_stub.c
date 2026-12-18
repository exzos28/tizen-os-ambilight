/* Stand-in for the TV's libtzcapturec.so, which an app may not open (EPERM on Tizen 6.0 and 8.0).
 *
 * libvideo-capture-impl-sec.so, behind secvideo_api_capture_video_main, lists libtzcapturec.so as
 * a dependency but calls TZCAPTURE_* only to capture protected video. When the system's copy is
 * refused, SecVideoPlane.Load loads this stub RTLD_GLOBAL first, so the dynamic linker resolves
 * that dependency to it and the ordinary capture works. Every function fails: protected video
 * stays uncapturable (the capture returns -4).
 *
 * The idea, and the finding that only the protected path uses these functions, come from
 * TizenAmbilight (MIT): github.com/RitwickVerma/TizenAmbilight, PR #17 and issue #2.
 * Built by build.sh into ../res/libtzcapturec.so, which is committed.
 */
int TZCAPTURE_Initialize(void) { return -1; }
int TZCAPTURE_Capture_screen(void) { return -1; }
int TZCAPTURE_Finalize(void) { return -1; }
