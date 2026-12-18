using System;
using System.IO;

namespace Service
{
    // Keeps native code that might take the process down from doing it on every start (the service
    // starts with the TV). Arm() counts an attempt in a file before the risky work; Clear() removes
    // the file once the work has proved safe. If the process dies in between, the attempt stays
    // counted: after MaxStrikes of them in a row, for the same app version, Blocked() says why the
    // work must not run, until the next version. Violation() blocks at once (the native code wrote
    // where it must not). A file the service can't read or write blocks nothing.
    //
    // File: "<version> <attempts>" or "<version> violation".
    // Tizen-independent, so it is unit-tested in CI.
    sealed class CrashGuard
    {
        public const int MaxStrikes = 2;

        private readonly string _path;
        private readonly string _version;

        public CrashGuard(string path, string version)
        {
            _path = path;
            _version = string.IsNullOrWhiteSpace(version) ? "unknown" : version.Trim().Replace(' ', '_');
        }

        // Why the work must not run in this app version, or null.
        public string Blocked()
        {
            var (strikes, violation) = Read();
            if (violation) return "it wrote outside its buffers";
            if (strikes >= MaxStrikes) return $"the service stopped during it {strikes} times in a row";
            return null;
        }

        public void Arm() => Write((Read().strikes + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));

        public void Violation() => Write("violation");

        public void Clear()
        {
            try { File.Delete(_path); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }

        private (int strikes, bool violation) Read()
        {
            try
            {
                if (!File.Exists(_path)) return (0, false);
                string[] parts = File.ReadAllText(_path).Trim().Split(' ');
                if (parts.Length != 2 || parts[0] != _version) return (0, false);   // another version: try again
                if (parts[1] == "violation") return (0, true);
                return (int.TryParse(parts[1], out int n) && n > 0 ? n : 0, false);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return (0, false); }
        }

        private void Write(string state)
        {
            try { File.WriteAllText(_path, $"{_version} {state}"); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }
    }
}
