using System;
using System.Text.Json;

namespace Service
{
    // What ControllerApi acts on (implemented by App).
    interface IControllerTarget
    {
        LightSettings Lights { get; }
        // Saves the settings for the next start and applies them. Throws if they can't be saved.
        void SetLights(LightSettings next);
        void Identify();
        void Preview(LightSettings layout);
        void WriteControllerStatus(Utf8JsonWriter w);
        void WriteControllerMetrics(Utf8JsonWriter w);
        string ControllerName { get; }
    }

    // The lighting settings over the status message port, in the shape of the ESP32 HTTP API,
    // so the launcher's screens drive the TV-side settings exactly like they drove an ESP32:
    //
    //   request: { "request": "controller", "op": "<op>", "body"?: "<JSON object>", "id"?: "<id>" }
    //   reply:   { "controller": "{\"ok\": bool, \"error\": string|null, \"data\": …}", "id"?: "<id>" }
    //
    //   op                   body                              data
    //   status               –                                 Esp32Status (of the WLED controller)
    //   config               –                                 Esp32Config (+ wled_host)
    //   metrics              –                                 Esp32Metrics
    //   save-leds            SaveLedsRequest (+ wled_host)     {"message"}
    //   save-mode            SaveModeRequest                   {"message"}
    //   save-power           SavePowerRequest                  {"message"}
    //   save-calibration     CalibrationRequest                {"message"}   saves, then previews
    //   preview-calibration  CalibrationRequest                {"message"}   preview only
    //   identify             –                                 {"message"}
    //
    // Tizen-independent, so it is unit-tested in CI.
    static class ControllerApi
    {
        private static readonly string[] CalibrationKeys = { "led_top", "led_right", "led_bottom", "led_left", "start_corner", "clockwise" };

        public static string Handle(string op, string body, IControllerTarget target)
        {
            try
            {
                switch (op)
                {
                    case "status": return Reply(null, target.WriteControllerStatus);
                    case "config": return Reply(null, w => target.Lights.WriteConfig(w, target.ControllerName));
                    case "metrics": return Reply(null, target.WriteControllerMetrics);
                    case "identify": target.Identify(); return Message("Identifying");
                    case "save-leds": return Save(body, target, null, "LED settings saved");
                    case "save-mode": return Save(body, target, new[] { "led_mode" }, "Mode saved");
                    case "save-power": return Save(body, target, new[] { "power" }, "Power saved");
                    case "save-calibration":
                    {
                        string r = Save(body, target, CalibrationKeys, "Calibration saved");
                        if (target.Lights != null) target.Preview(target.Lights);
                        return r;
                    }
                    case "preview-calibration":
                    {
                        var (next, error) = Changed(body, target.Lights, CalibrationKeys);
                        if (error != null) return Error(error);
                        target.Preview(next);
                        return Message("Preview shown");
                    }
                    case null: case "": return Error("missing op");
                    default: return Error($"unknown op \"{op}\"");
                }
            }
            catch (Exception ex) { return Error($"{op} failed: {ex.Message}"); }
        }

        private static string Save(string body, IControllerTarget target, string[] only, string message)
        {
            var (next, error) = Changed(body, target.Lights, only);
            if (error != null) return Error(error);
            target.SetLights(next);
            return Message(message);
        }

        // A copy of current with the body applied; only: the keys allowed (null = any setting).
        private static (LightSettings, string) Changed(string body, LightSettings current, string[] only)
        {
            if (string.IsNullOrEmpty(body)) return (null, "missing body");
            JsonDocument doc;
            try { doc = JsonDocument.Parse(body); }
            catch (JsonException ex) { return (null, $"body is not JSON: {ex.Message}"); }
            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, "body must be a JSON object");
                if (only != null)
                    foreach (var p in doc.RootElement.EnumerateObject())
                        if (Array.IndexOf(only, p.Name) < 0) return (null, $"\"{p.Name}\" can't be set here");
                var next = current.Clone();
                string error = next.Apply(doc.RootElement);
                return error != null ? (null, error) : (next, null);
            }
        }

        private static string Message(string message) => Reply(null, w =>
        {
            w.WriteStartObject();
            w.WriteString("message", message);
            w.WriteEndObject();
        });

        public static string Error(string error) => Reply(error, null);

        private static string Reply(string error, Action<Utf8JsonWriter> data) => StatusJson.Build(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", error == null);
            w.WriteString("error", error);
            w.WritePropertyName("data");
            if (data != null) data(w); else w.WriteNullValue();
            w.WriteEndObject();
        });
    }
}
