namespace Service
{
    static class Config
    {
        public const int HttpPort = 9000;
        public const int UdpPort = 9001;
        public const int DiscoveryPort = 9003;
        public const string DiscoveryMagic = "AMBILIGHT_DISCOVER";
        public const int DiscoveryTimeoutMs = 2000;
        // While no host is known: quick attempts (one per DiscoveryTimeoutMs), then one
        // per DiscoveryRetryDelayMs. Once hosts are known: re-probe every DiscoveryRefreshMs
        // to pick up new controllers and IP changes. Discovery runs in the background and
        // never blocks capture.
        public const int DiscoveryMaxRetries = 30;
        public const int DiscoveryRetryDelayMs = 10_000;
        public const int DiscoveryRefreshMs = 30_000;

        // Output settings (ESP32 on/off, HyperHDR target) — see OutputConfig.cs.
        // Bundled into the package from tv/service/res/: the settings until the launcher
        // saves its own with the set-outputs command (SavedOutputsFile, merged over this file:
        // it wins for the keys set-outputs sets; the rest, like the image size, stays from here).
        public const string OutputConfigFile = "ambilight.json";
        // Written by set-outputs into the app's data directory (DirectoryInfo.Data).
        public const string SavedOutputsFile = "outputs.json";

        // Edge sample points: h per top/bottom, v per left/right
        public const int TargetCaptureW = 4;
        public const int TargetCaptureH = 3;

        // How far in from the screen edge the sample points sit, in HW pixels (3840 × 2160 on
        // 4K). Top and bottom sit deeper: the black bars of a 2.39:1 film are ~277 px high on
        // a 4K picture, so 330 px still measures the picture. Left and right: 250 px.
        public const int EdgeInsetSidePx = 250;
        public const int EdgeInsetTopBottomPx = 330;

        // Default delay (ms) between set_position and get_pixel: the hardware reports 20 ms,
        // and less returns garbage. The launcher can change it per TV (set-capture,
        // CaptureSettings.cs); saved in SavedCaptureFile.
        public const int CaptureDelayMs = 20;

        // Models whose default is longer, by a regex on the model code (system info model_name,
        // e.g. QE65S90CATXXU): the first match wins.
        //   S90C (2023): at 20 ms single points jump by 70+ on a still picture (4 of 14 points),
        //   at 35 ms all stay within ±0.3 (#33). Costs frame rate: about 6.9 → 4.0 fps.
        public static readonly (string Pattern, int DelayMs)[] ModelCaptureDelays =
        {
            (@"^[A-Z]{2}\d{2,3}S90C", 35),
        };

        // Written by set-capture into the app's data directory (DirectoryInfo.Data).
        public const string SavedCaptureFile = "capture.json";

        // The software captures' CrashGuards, in the app's data directory.
        public const string ScreenCaptureGuardFile = "screen-capture.guard";
        public const string VideoPlaneGuardFile = "video-plane.guard";
    }
}
