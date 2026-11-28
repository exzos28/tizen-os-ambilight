using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using static System.FormattableString;

namespace Service
{
    // Where the capture delay in effect comes from (status captureSettings.source).
    enum CaptureDelaySource { Default, Model, Saved }

    // Capture settings the launcher can change with set-capture: the delay between setting a
    // block's position and reading it (Capture.Run reads DelayMs before every frame).
    //
    //   - this TV's default: Config.ModelCaptureDelays for the model, otherwise Config.CaptureDelayMs;
    //   - a saved delay (set-capture, SavedCaptureFile in the app's data directory) replaces it
    //     until set-capture sends delayMs: null.
    //
    // Strict like set-outputs (protocol/schemas/service/capture.schema.json): the command
    // rejects anything invalid; a saved file that can't be used is ignored with a warning and
    // the default applies. Immutable: set-capture makes a new one. Tizen-independent, so it is
    // unit-tested in CI.
    sealed class CaptureSettings
    {
        public const int MinDelayMs = 20;
        public const int MaxDelayMs = 100;

        // TV model from system info (model_name), null if unknown.
        public string Model { get; }
        // The delay without a saved one, and whether it is the model's (Config.ModelCaptureDelays).
        public int DefaultDelayMs { get; }
        public bool ModelDefault { get; }
        // set-capture's delay, null = none saved.
        public int? SavedDelayMs { get; }
        public List<string> Warnings { get; } = new List<string>();

        public int DelayMs => SavedDelayMs ?? DefaultDelayMs;
        public CaptureDelaySource Source =>
            SavedDelayMs != null ? CaptureDelaySource.Saved : ModelDefault ? CaptureDelaySource.Model : CaptureDelaySource.Default;

        private CaptureSettings(string model, int? savedDelayMs)
        {
            Model = model;
            DefaultDelayMs = DefaultFor(model, out bool modelDefault);
            ModelDefault = modelDefault;
            SavedDelayMs = savedDelayMs;
        }

        // The defaults for this model, nothing saved.
        public static CaptureSettings ForModel(string model) => new CaptureSettings(model, null);

        // The same model with set-capture's delay (null: back to the default).
        public CaptureSettings WithDelay(int? delayMs) => new CaptureSettings(Model, delayMs);

        // Config.ModelCaptureDelays' delay for the first pattern the model matches, otherwise
        // Config.CaptureDelayMs.
        public static int DefaultFor(string model, out bool fromModel)
        {
            if (!string.IsNullOrEmpty(model))
            {
                foreach (var (pattern, delayMs) in Config.ModelCaptureDelays)
                {
                    if (Regex.IsMatch(model, pattern, RegexOptions.CultureInvariant))
                    {
                        fromModel = true;
                        return delayMs;
                    }
                }
            }
            fromModel = false;
            return Config.CaptureDelayMs;
        }

        // The "capture" value of set-capture, and the saved file: {"delayMs": MinDelayMs..MaxDelayMs | null}.
        // Returns null and the delay (null = this TV's default), or the errors, "; "-separated.
        public static string Parse(string json, out int? delayMs)
        {
            delayMs = null;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(json ?? ""); }
            catch (JsonException ex) { return $"not valid JSON: {ex.Message}"; }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return "must be a JSON object with \"delayMs\"";
                var errors = new List<string>();
                foreach (var p in root.EnumerateObject())
                    if (p.Name != "delayMs") errors.Add($"unknown key {p.Name}");
                if (!root.TryGetProperty("delayMs", out var v)) errors.Add("delayMs is missing");
                else if (v.ValueKind == JsonValueKind.Null) { }
                else if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) && n >= MinDelayMs && n <= MaxDelayMs) delayMs = n;
                else errors.Add(Invariant($"delayMs must be null or an integer {MinDelayMs}..{MaxDelayMs}"));
                if (errors.Count > 0)
                {
                    delayMs = null;
                    return string.Join("; ", errors);
                }
            }
            return null;
        }

        // The settings to start with: the model's defaults, with the delay of savedPath (written
        // by Save) if that file exists and is valid. One that can't be read or is invalid is
        // ignored, with a warning.
        public static CaptureSettings Load(string model, string savedPath)
        {
            if (!File.Exists(savedPath)) return ForModel(model);
            string problem;
            try
            {
                string error = Parse(File.ReadAllText(savedPath), out int? delayMs);
                if (error == null) return new CaptureSettings(model, delayMs);
                problem = $"saved capture settings {savedPath} are invalid ({error})";
            }
            catch (Exception ex)
            {
                problem = $"saved capture settings {savedPath} could not be read ({ex.Message})";
            }
            var settings = ForModel(model);
            settings.Warnings.Add(Invariant($"{problem} — using this TV's default delay of {settings.DefaultDelayMs} ms"));
            return settings;
        }

        // Saves the delay for Load (SettingsFile.WriteAtomic: never half a file).
        public void Save(string path) => SettingsFile.WriteAtomic(path, StatusJson.Build(w =>
        {
            w.WriteStartObject();
            if (SavedDelayMs is int d) w.WriteNumber("delayMs", d);
            else w.WriteNull("delayMs");
            w.WriteEndObject();
        }));

        // The status "captureSettings" section.
        public void WriteJson(Utf8JsonWriter w)
        {
            w.WriteStartObject();
            w.WriteNumber("delayMs", DelayMs);
            w.WriteString("source", Source.ToString().ToLowerInvariant());
            w.WriteNumber("defaultDelayMs", DefaultDelayMs);
            w.WriteString("model", Model);
            w.WriteEndObject();
        }
    }
}
