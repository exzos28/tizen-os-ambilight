using System;
using System.IO;

namespace Service
{
    // Keeps native code that might take the process down from doing it on every start (the service
    // starts with the TV). Arm() counts an attempt in a file before a risky step, Disarm() takes it
    // back when the step ends normally (earlier attempts stay counted), and Clear() forgets them all
    // once the work has proved safe. If the process dies inside a step, its attempt stays: after
    // MaxStrikes of them in a row, for the same app version, Blocked() says why the work must not
    // run, until the next version. Violation() blocks at once (the native code wrote where it must
    // not). A file the service can't read or write, or an unknown app version, blocks nothing.
    // Arm and Disarm come in pairs on one thread.
    //
    // File: "<version> <attempts>" or "<version> violation".
    // Tizen-independent, so it is unit-tested in CI.
    sealed class CrashGuard
    {
        public const int MaxStrikes = 3;

        private readonly string _path;
        private readonly string _version;   // null: unknown, nothing is ever blocked
        private int _armedFrom = -1;        // the count before Arm, until Disarm

        public CrashGuard(string path, string version)
        {
            _path = path;
            _version = string.IsNullOrWhiteSpace(version) ? null : version.Trim().Replace(' ', '_');
        }

        // Why the work must not run in this app version, or null.
        public string Blocked()
        {
            if (_version == null) return null;   // a block could never lift
            var (strikes, violation) = Read();
            if (violation) return "it wrote outside its buffers";
            if (strikes >= MaxStrikes) return $"the service stopped during it {strikes} times in a row";
            return null;
        }

        public void Arm()
        {
            _armedFrom = Read().strikes;
            Write(_armedFrom + 1);
        }

        public void Disarm()
        {
            if (_armedFrom < 0) return;
            if (_armedFrom == 0) Clear();
            else Write(_armedFrom);
            _armedFrom = -1;
        }

        public void Violation() => Write("violation");

        public void Clear()
        {
            _armedFrom = -1;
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

        private void Write(int strikes) => Write(strikes.ToString(System.Globalization.CultureInfo.InvariantCulture));

        private void Write(string state)
        {
            try { File.WriteAllText(_path, $"{_version ?? "unknown"} {state}"); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }
    }
}
