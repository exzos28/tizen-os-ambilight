using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Service
{
    // The TV-side lighting: LED layout and color pipeline (LedPipeline), settings
    // (LightSettings), the launcher's controller API (ControllerApi), WLED discovery parsing and
    // a live WledOutput streaming DDP to a listener on this machine.
    static class WledTests
    {
        private sealed class FakeController : IControllerTarget
        {
            public LightSettings Lights { get; set; } = new LightSettings();
            public int Saves;
            public LightSettings Previewed;
            public void SetLights(LightSettings next) { Lights = next; Saves++; }
            public void Identify() { }
            public void Preview(LightSettings layout) => Previewed = layout;
            public void WriteControllerStatus(Utf8JsonWriter w) { w.WriteStartObject(); w.WriteBoolean("connected", true); w.WriteEndObject(); }
            public void WriteControllerMetrics(Utf8JsonWriter w) { w.WriteStartObject(); w.WriteNumber("config_rev", 1); w.WriteEndObject(); }
            public string ControllerName => "WLED-Test";
        }

        private static JsonElement Ok(Action<bool, string> check, string reply, string what)
        {
            var root = JsonDocument.Parse(reply).RootElement;
            check(root.GetProperty("ok").GetBoolean(), $"{what}: ok ({reply})");
            return root.GetProperty("data");
        }

        private static bool Failed(string reply) => !JsonDocument.Parse(reply).RootElement.GetProperty("ok").GetBoolean();

        public static void Run(Action<bool, string> check)
        {
            // Layout: clockwise from top-left visits top, right, bottom, left in natural order.
            var order = new List<(int, int, int)>();
            LedPipeline.ForEach(0, true, new[] { 2, 1, 2, 1 }, (i, side, k) => order.Add((i, side, k)));
            check(order.Count == 6 && order[0] == (0, 0, 0) && order[2] == (2, 1, 0) && order[5] == (5, 3, 0), "layout: clockwise from top-left");
            order.Clear();
            // Counter-clockwise from bottom-left: bottom (reversed), right, top (reversed), left.
            LedPipeline.ForEach(3, false, new[] { 2, 1, 2, 1 }, (i, side, k) => order.Add((i, side, k)));
            check(order[0] == (0, 2, 1) && order[1] == (1, 2, 0) && order[2] == (2, 1, 0) && order[3] == (3, 0, 1), "layout: counter-clockwise from bottom-left");

            var ip = LedPipeline.InterpPosition(9, 10, 4);
            check(ip.lo == 3 && ip.hi == 3 && ip.frac == 0, "interpolation: last LED sits on the last sample");
            check(LedPipeline.InterpPosition(0, 1, 4) == (1, 2, 127), "interpolation: one LED takes the middle");
            var grey = LedPipeline.Saturate(new LedPipeline.Rgb(200, 100, 50), 0);
            check(grey.R == grey.G && grey.G == grey.B, "saturation 0 gives grey");
            var lut = new LedPipeline.OutputLut(2.2f, 255, 255, 255);
            check(lut.R[0] == 0 && lut.R[255] == 255 && lut.R[128] < 64, "gamma 2.2 LUT");
            var st = new LedPipeline.LedState();
            LedPipeline.Step(ref st, new LedPipeline.Rgb(255, 10, 0), LedPipeline.ComputeAlphas(20, 0));
            check(LedPipeline.Shown(st).Equals(new LedPipeline.Rgb(255, 10, 0)), "smoothing 0 jumps to the target");
            st = new LedPipeline.LedState();
            LedPipeline.Step(ref st, new LedPipeline.Rgb(255, 0, 0), LedPipeline.ComputeAlphas(20, 400));
            check(LedPipeline.Shown(st).R > 0 && LedPipeline.Shown(st).R < 40, "smoothing 400 ms moves a little per 20 ms step");

            // Dampening stretches the smoothing: 400 ms at 2× moves less per step than at 1×.
            var d1 = new LedPipeline.LedState(); var d2 = new LedPipeline.LedState();
            LedPipeline.Step(ref d1, new LedPipeline.Rgb(255, 0, 0), LedPipeline.ComputeAlphas(20, 400));
            LedPipeline.Step(ref d2, new LedPipeline.Rgb(255, 0, 0), LedPipeline.ComputeAlphas(20, 400, 2f));
            check(LedPipeline.Shown(d2).R > 0 && LedPipeline.Shown(d2).R < LedPipeline.Shown(d1).R, "dampening 2× slows the smoothing");
            // HyperHDR spring: 0 → 255 reaches about half in ~150 ms, 90 % in ~400 ms, no overshoot.
            {
                var sp = new LedPipeline.LedState();
                var al = LedPipeline.ComputeAlphas(50, 200);
                int t50 = -1, t90 = -1, peak = 0;
                for (int ms = 50; ms <= 2000; ms += 50)
                {
                    LedPipeline.SpringFrame(ref sp, new LedPipeline.Rgb(255, 255, 255));
                    LedPipeline.SpringStep(ref sp, 50, al);
                    int r = LedPipeline.Shown(sp).R; peak = Math.Max(peak, r);
                    if (t50 < 0 && r >= 128) t50 = ms;
                    if (t90 < 0 && r >= 230) t90 = ms;
                }
                check(t50 >= 100 && t50 <= 250, $"spring reaches half in ~150 ms (got {t50})");
                check(t90 >= 300 && t90 <= 600, $"spring reaches 90 % in ~400 ms (got {t90})");
                check(peak == 255 && LedPipeline.Shown(sp).R == 255, "spring settles on the target without overshoot");
                var slow = new LedPipeline.LedState();
                for (int i = 0; i < 4; i++) { LedPipeline.SpringFrame(ref slow, new LedPipeline.Rgb(255, 0, 0)); LedPipeline.SpringStep(ref slow, 50, al, 2.5f); }
                var fastS = new LedPipeline.LedState();
                for (int i = 0; i < 4; i++) { LedPipeline.SpringFrame(ref fastS, new LedPipeline.Rgb(255, 0, 0)); LedPipeline.SpringStep(ref fastS, 50, al); }
                check(slow.R < fastS.R, "dampening slows the spring");
                var ss = new LightSettings();
                check(ss.Apply(JsonDocument.Parse("{\"smoothing_style\":1}").RootElement) == null && ss.SmoothingStyle == 1, "smoothing_style parses");
                check(ss.Apply(JsonDocument.Parse("{\"smoothing_style\":2}").RootElement) != null, "smoothing_style rejects 2");
            }
            var fastPath = LedPipeline.ComputeAlphas(20, 200, 3f);
            check(fastPath.Fast < LedPipeline.ComputeAlphas(20, 200).Fast, "dampening also slows the scene-cut path");

            // Dark cut-off on the final level: off below the threshold, on again at threshold + 2.
            check(!LedPipeline.NextLitAt(true, 0, 1) && LedPipeline.NextLitAt(true, 1, 1), "cut-off 1: only 0 goes dark");
            check(!LedPipeline.NextLitAt(false, 2, 1) && LedPipeline.NextLitAt(false, 3, 1), "cut-off 1: lights again at 3");
            check(LedPipeline.NextLitAt(false, 0, 0), "cut-off 0 never cuts");

            // Gamma, brightness and boost are rounded once: a dark color boosted 10× keeps fine
            // steps (input 20, 25, 30 → distinct small values), not 0/10/20.
            var lut22 = new LedPipeline.OutputLut(2.2f, 255, 255, 255);
            var f20 = WledOutput.Final(lut22, new LedPipeline.Rgb(20, 20, 20), 255, 10f).R;
            var f25 = WledOutput.Final(lut22, new LedPipeline.Rgb(25, 25, 25), 255, 10f).R;
            var f30 = WledOutput.Final(lut22, new LedPipeline.Rgb(30, 30, 30), 255, 10f).R;
            check(f20 > 0 && f20 < f25 && f25 < f30 && f30 % 10 != 0, $"boost keeps fine steps ({f20}, {f25}, {f30})");
            check(WledOutput.Final(lut22, new LedPipeline.Rgb(255, 255, 255), 255, 1f).Equals(new LedPipeline.Rgb(255, 255, 255)), "full white stays 255");

            // Brightness boost: multiplies, and a color that would clip keeps its hue.
            check(WledOutput.Scale(new LedPipeline.Rgb(20, 10, 0), 255, 4f).Equals(new LedPipeline.Rgb(80, 40, 0)), "boost 4× multiplies a dim color");
            check(WledOutput.Scale(new LedPipeline.Rgb(200, 100, 0), 255, 10f).Equals(new LedPipeline.Rgb(255, 128, 0)), "boost that would clip keeps the hue");
            check(WledOutput.Scale(new LedPipeline.Rgb(200, 100, 50), 128).Equals(new LedPipeline.Rgb(100, 50, 25)), "brightness 50% without boost");
            var boosted = new LightSettings();
            using (var bd = JsonDocument.Parse("{\"brightness_boost\":10}")) check(boosted.Apply(bd.RootElement) == null && boosted.BrightnessBoost == 10f, "brightness_boost 10 is accepted");
            using (var bd = JsonDocument.Parse("{\"brightness_boost\":11}")) check(new LightSettings().Apply(bd.RootElement) != null, "brightness_boost above 10 is rejected");


            // DDP header.
            var pkt = new byte[20];
            int size = WledOutput.BuildDdp(pkt, 3, 1440, new byte[] { 1, 2, 3 }, 0, 3, true);
            check(size == 13 && pkt[0] == 0x41 && pkt[1] == 3 && pkt[3] == 1 && pkt[6] == 0x05 && pkt[7] == 0xA0 && pkt[9] == 3 && pkt[12] == 3,
                "DDP header: push flag, sequence, offset and length big-endian");

            // WLED /json/info.
            var info = WledFinder.ParseInfo("10.0.0.245", "{\"ver\":\"0.16.0\",\"name\":\"Strip\",\"brand\":\"WLED\",\"leds\":{\"count\":64},\"wifi\":{\"rssi\":-60}}");
            check(info != null && info.Version == "0.16.0" && info.Name == "Strip" && info.LedCount == 64 && info.Rssi == -60, "WLED info parses");
            check(WledFinder.ParseInfo("x", "{\"brand\":\"other\"}") == null && WledFinder.ParseInfo("x", "<html>") == null, "non-WLED answers are ignored");
            check(WledOutput.PowerBody(false, false) == "{\"on\":false}" && WledOutput.PowerBody(false, true) == "{\"seg\":[{\"id\":0,\"on\":false}]}"
                && WledOutput.PowerBody(true, true) == "{\"on\":true,\"seg\":[{\"id\":0,\"on\":true}]}", "power bodies: whole strip or first segment");

            // Settings: apply, reject, round-trip.
            var ls = new LightSettings();
            using (var d = JsonDocument.Parse("{\"brightness\":\"200\",\"clockwise\":0,\"color\":\"#FF8000\",\"led_top\":30}"))
                check(ls.Apply(d.RootElement) == null && ls.Brightness == 200 && !ls.Clockwise && ls.ColorG == 0x80 && ls.LedTop == 30, "settings apply form-like values");
            using (var d = JsonDocument.Parse("{\"brightness\":300}"))
                check(ls.Apply(d.RootElement) != null && ls.Brightness == 200, "out-of-range brightness is rejected and the old value kept");
            using (var d = JsonDocument.Parse("{\"wled_host\":\"not-an-ip\"}"))
                check(ls.Apply(d.RootElement) != null, "wled_host must be IPv4");
            using (var d = JsonDocument.Parse("{\"wled_first_segment\":true}"))
                check(ls.Apply(d.RootElement) == null && ls.WledFirstSegment, "wled_first_segment applies");
            string tmp = Path.Combine(Path.GetTempPath(), $"lights-{Guid.NewGuid():N}.json");
            ls.Save(tmp);
            var back = LightSettings.Load(tmp, null);
            File.Delete(tmp);
            check(back.Brightness == 200 && back.LedTop == 30 && !back.Clockwise && back.ColorHex == "#ff8000" && back.WledFirstSegment, "settings save and load");

            // Controller API.
            var fake = new FakeController();
            var cfg = Ok(check, ControllerApi.Handle("config", null, fake), "config");
            check(cfg.GetProperty("num_leds").GetInt32() == 32 && cfg.GetProperty("ota_host").GetString() == "WLED-Test", "config has the ESP32 shape");
            Ok(check, ControllerApi.Handle("save-leds", "{\"brightness\":42,\"smoothing_ms\":80,\"saturation\":1.15}", fake), "save-leds");
            check(fake.Lights.Brightness == 42 && fake.Lights.SmoothingMs == 80 && fake.Saves == 1, "save-leds applies and saves");
            check(Failed(ControllerApi.Handle("save-mode", "{\"brightness\":1}", fake)) && fake.Saves == 1, "save-mode accepts only led_mode");
            Ok(check, ControllerApi.Handle("preview-calibration", "{\"led_top\":5,\"start_corner\":2}", fake), "preview-calibration");
            check(fake.Previewed != null && fake.Previewed.LedTop == 5 && fake.Lights.LedTop == 10 && fake.Saves == 1, "preview does not save");
            Ok(check, ControllerApi.Handle("save-calibration", "{\"led_top\":5,\"led_left\":4}", fake), "save-calibration");
            check(fake.Lights.LedTop == 5 && fake.Lights.LedLeft == 4 && fake.Saves == 2, "save-calibration saves");
            Ok(check, ControllerApi.Handle("save-power", "{\"power\":0}", fake), "save-power");
            check(!fake.Lights.Power, "save-power turns the lighting off");
            check(Failed(ControllerApi.Handle("nope", null, fake)) && Failed(ControllerApi.Handle("save-leds", "[]", fake)), "unknown op and bad body fail");

            // Output: plain white at full brightness reaches a DDP listener on this machine.
            using var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, WledOutput.DdpPort));
            listener.Client.ReceiveTimeout = 3000;
            using var finder = new WledFinder((e, d) => { });
            var layout = "{\"led_top\":2,\"led_right\":1,\"led_bottom\":2,\"led_left\":1,\"brightness\":255,\"wled_host\":\"127.0.0.1\"}";
            var plain = new LightSettings();
            using (var d = JsonDocument.Parse(layout)) plain.Apply(d.RootElement);
            plain.LedMode = 0;
            finder.Start(plain.WledHost);
            using var output = new WledOutput(finder, plain, (e, d) => { });
            output.Start();
            byte[] got = null;
            try { var from = new IPEndPoint(IPAddress.Any, 0); got = listener.Receive(ref from); }
            catch (SocketException) { }
            check(got != null && got.Length == 10 + 18 && got[0] == 0x41 && got[10] == 255 && got[27] == 255, "plain mode sends white to WLED over DDP");

            // Dynamic: a red frame turns the strip red (smoothing 0).
            var dyn = plain.Clone();
            dyn.LedMode = 1;
            dyn.SmoothingMs = 0;
            output.SetSettings(dyn);
            var red = new byte[2 * (4 + 3) * 3];
            for (int i = 0; i < red.Length; i += 3) red[i] = 255;
            bool sawRed = false;
            var until = DateTime.UtcNow.AddSeconds(3);
            while (!sawRed && DateTime.UtcNow < until)
            {
                output.Offer(new EdgeFrame(4, 3, red));
                try
                {
                    var from = new IPEndPoint(IPAddress.Any, 0);
                    var p = listener.Receive(ref from);
                    sawRed = p.Length == 28 && p[10] == 255 && p[11] == 0 && p[12] == 0 && p[25] == 255;
                }
                catch (SocketException) { break; }
            }
            check(sawRed, "dynamic mode maps a red frame to red LEDs");
        }
    }
}
