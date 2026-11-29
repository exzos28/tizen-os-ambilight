using System;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Service
{
    // The lighting settings: what the ESP32 firmware used to keep on the controller (brightness,
    // color, mode, LED layout, color pipeline), now kept on the TV because a WLED controller only
    // displays what the TV sends. Saved as JSON in the app's data directory (Config.LightsFile).
    //
    // The JSON names and ranges are the ESP32 HTTP API's (protocol/schemas/esp32/config.schema.json),
    // so the launcher's screens work unchanged; ControllerApi serves them to the launcher.
    // Instances are immutable once published: changes make a copy (With), so the output thread
    // reads one consistent snapshot. Tizen-independent, so it is unit-tested in CI.
    sealed class LightSettings
    {
        public const int MaxPerSide = 255;
        public const int MaxLeds = 1500;

        public bool Power = true;
        public int Brightness = 100;                 // 0–255
        public float BrightnessBoost = 1.0f;         // 1–10, multiplies Brightness (TV only)
        public float Damping = 1.0f;                 // 1–5, stretches the smoothing (TV only)
        public int SmoothingStyle;                   // 0 = firmware, 1 = HyperHDR spring (TV only)
        public int DarkThreshold = 1;                // 0–30, LED off below this output level (TV only)
        public byte ColorR = 255, ColorG = 255, ColorB = 255;
        public int LedMode = 1;                      // 0 = plain (static color), 1 = dynamic
        public int LedTop = 10, LedRight = 6, LedBottom = 10, LedLeft = 6;
        public int StartCorner;                      // 0 = top-left … 3 = bottom-left
        public bool Clockwise = true;
        public float Gamma = 2.2f;                   // 0.5–3
        public float Saturation = 1.0f;              // 0–2
        public int SmoothingMs = 200;                // 0–1000
        public byte WbR = 255, WbG = 255, WbB = 255;
        // The WLED controller to drive: an IPv4 address, or "" to find one on the network.
        public string WledHost = "";
        // Only WLED's first segment is switched on and off, not the controller (TV only).
        public bool WledFirstSegment;

        public int NumLeds => Math.Min(MaxLeds, LedTop + LedRight + LedBottom + LedLeft);
        public string ColorHex => $"#{ColorR:x2}{ColorG:x2}{ColorB:x2}";

        public LightSettings Clone() => (LightSettings)MemberwiseClone();

        // ------------------------------------------------------------------ JSON

        // The config as the launcher reads it (Esp32Config). Fields that only exist on the ESP32
        // (Wi-Fi, OTA, power limit) get fixed values.
        public void WriteConfig(Utf8JsonWriter w, string name)
        {
            w.WriteStartObject();
            w.WriteString("wifi_ssid", "");
            w.WriteString("ota_host", name ?? "");
            w.WriteNumber("ip_octet", 0);
            w.WriteNumber("num_leds", Math.Max(1, NumLeds));
            w.WriteNumber("max_leds", MaxLeds);
            w.WriteNumber("brightness", Brightness);
            w.WriteNumber("brightness_boost", Math.Round(BrightnessBoost, 3));
            w.WriteNumber("damping", Math.Round(Damping, 3));
            w.WriteNumber("smoothing_style", SmoothingStyle);
            w.WriteNumber("dark_threshold", DarkThreshold);
            w.WriteString("color", ColorHex);
            w.WriteNumber("led_mode", LedMode);
            w.WriteNumber("led_top", LedTop);
            w.WriteNumber("led_right", LedRight);
            w.WriteNumber("led_bottom", LedBottom);
            w.WriteNumber("led_left", LedLeft);
            w.WriteNumber("start_corner", StartCorner);
            w.WriteBoolean("clockwise", Clockwise);
            w.WriteNumber("gamma", Math.Round(Gamma, 3));
            w.WriteNumber("saturation", Math.Round(Saturation, 3));
            w.WriteNumber("smoothing_ms", SmoothingMs);
            w.WriteNumber("wb_r", WbR);
            w.WriteNumber("wb_g", WbG);
            w.WriteNumber("wb_b", WbB);
            w.WriteNumber("power_limit_w", 0);
            w.WriteNumber("pixel_watts", 0.72);
            w.WriteBoolean("power", Power);
            w.WriteString("wled_host", WledHost);
            w.WriteBoolean("wled_first_segment", WledFirstSegment);
            w.WriteEndObject();
        }

        public string ToJson() => StatusJson.Build(w => WriteConfig(w, null));

        public void Save(string path)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, ToJson());
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        // The saved settings, or the defaults if there are none or they can't be read.
        public static LightSettings Load(string path, Action<string, string> log)
        {
            var s = new LightSettings();
            try
            {
                if (!File.Exists(path)) return s;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                string error = s.Apply(doc.RootElement, lenient: true);
                if (error != null) log?.Invoke("LightsWarning", error);
            }
            catch (Exception ex) { log?.Invoke("LightsLoadError", ex.Message); return new LightSettings(); }
            return s;
        }

        // ------------------------------------------------------------------ changes

        // Applies the fields present in a request body (a JSON object with ESP32 API names; values
        // as numbers, booleans or strings like a form). Returns null, or the first problem — then
        // nothing should be kept (call it on a Clone). lenient: unknown keys and bad values are
        // skipped instead (loading a saved file).
        public string Apply(JsonElement body, bool lenient = false)
        {
            if (body.ValueKind != JsonValueKind.Object) return "the body must be a JSON object";
            foreach (var p in body.EnumerateObject())
            {
                string error = ApplyOne(p.Name, p.Value);
                if (error != null && !lenient) return error;
            }
            return null;
        }

        private string ApplyOne(string key, JsonElement v)
        {
            switch (key)
            {
                case "power": { var e = Bool(v, key, out bool x); if (e == null) Power = x; return e; }
                case "brightness": { var e = Int(v, key, 0, 255, out int x); if (e == null) Brightness = x; return e; }
                case "color":
                {
                    string s = v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    if (s == null || s.Length != 7 || s[0] != '#'
                        || !int.TryParse(s.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb))
                        return "color must be #rrggbb";
                    ColorR = (byte)(rgb >> 16); ColorG = (byte)(rgb >> 8); ColorB = (byte)rgb;
                    return null;
                }
                case "led_mode": { var e = Int(v, key, 0, 1, out int x); if (e == null) LedMode = x; return e; }
                case "led_top": { var e = Int(v, key, 0, MaxPerSide, out int x); if (e == null) LedTop = x; return e; }
                case "led_right": { var e = Int(v, key, 0, MaxPerSide, out int x); if (e == null) LedRight = x; return e; }
                case "led_bottom": { var e = Int(v, key, 0, MaxPerSide, out int x); if (e == null) LedBottom = x; return e; }
                case "led_left": { var e = Int(v, key, 0, MaxPerSide, out int x); if (e == null) LedLeft = x; return e; }
                case "start_corner": { var e = Int(v, key, 0, 3, out int x); if (e == null) StartCorner = x; return e; }
                case "clockwise": { var e = Bool(v, key, out bool x); if (e == null) Clockwise = x; return e; }
                case "gamma": { var e = Float(v, key, 0.5f, 3f, out float x); if (e == null) Gamma = x; return e; }
                case "brightness_boost": { var e = Float(v, key, 1f, 10f, out float x); if (e == null) BrightnessBoost = x; return e; }
                case "dark_threshold": { var e = Int(v, key, 0, 30, out int x); if (e == null) DarkThreshold = x; return e; }
                case "smoothing_style": { var e = Int(v, key, 0, 1, out int x); if (e == null) SmoothingStyle = x; return e; }
                case "damping": { var e = Float(v, key, 1f, 5f, out float x); if (e == null) Damping = x; return e; }
                case "saturation": { var e = Float(v, key, 0f, 2f, out float x); if (e == null) Saturation = x; return e; }
                case "smoothing_ms": { var e = Int(v, key, 0, 1000, out int x); if (e == null) SmoothingMs = x; return e; }
                case "wb_r": { var e = Int(v, key, 0, 255, out int x); if (e == null) WbR = (byte)x; return e; }
                case "wb_g": { var e = Int(v, key, 0, 255, out int x); if (e == null) WbG = (byte)x; return e; }
                case "wb_b": { var e = Int(v, key, 0, 255, out int x); if (e == null) WbB = (byte)x; return e; }
                case "wled_first_segment": { var e = Bool(v, key, out bool x); if (e == null) WledFirstSegment = x; return e; }
                case "wled_host":
                {
                    string s = v.ValueKind == JsonValueKind.String ? v.GetString().Trim() : null;
                    if (s == null) return "wled_host must be a string";
                    if (s.Length > 0 && !IsIPv4(s)) return "wled_host must be an IPv4 address like 192.168.1.50, or empty to search";
                    WledHost = s;
                    return null;
                }
                // ESP32-only settings the launcher may send along: accepted and ignored.
                case "num_leds": case "max_leds": case "power_limit_w": case "pixel_watts":
                case "wifi_ssid": case "ota_host": case "ip_octet":
                    return null;
                default: return $"unknown setting \"{key}\"";
            }
        }

        public static bool IsIPv4(string s)
        {
            var parts = s.Split('.');
            if (parts.Length != 4) return false;
            foreach (var p in parts)
                if (p.Length == 0 || p.Length > 3 || !int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n > 255) return false;
            return true;
        }

        private static bool TryNumber(JsonElement v, out double d)
        {
            d = 0;
            if (v.ValueKind == JsonValueKind.Number) return v.TryGetDouble(out d);
            if (v.ValueKind == JsonValueKind.String)
                return double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d);
            return false;
        }

        private static string Int(JsonElement v, string key, int min, int max, out int value)
        {
            value = 0;
            if (!TryNumber(v, out double d) || d != Math.Floor(d) || d < min || d > max)
                return $"{key} must be a whole number from {min} to {max}";
            value = (int)d;
            return null;
        }

        private static string Float(JsonElement v, string key, float min, float max, out float value)
        {
            value = 0;
            if (!TryNumber(v, out double d) || double.IsNaN(d) || d < min || d > max)
                return string.Format(CultureInfo.InvariantCulture, "{0} must be a number from {1} to {2}", key, min, max);
            value = (float)d;
            return null;
        }

        private static string Bool(JsonElement v, string key, out bool value)
        {
            value = false;
            switch (v.ValueKind)
            {
                case JsonValueKind.True: value = true; return null;
                case JsonValueKind.False: return null;
                default:
                    if (TryNumber(v, out double d) && (d == 0 || d == 1)) { value = d == 1; return null; }
                    if (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out value)) return null;
                    return $"{key} must be true/false or 1/0";
            }
        }
    }
}
