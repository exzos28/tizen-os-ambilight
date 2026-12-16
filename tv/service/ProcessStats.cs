using System;
using System.IO;

namespace Service
{
    // This process's resident memory and CPU time from /proc (Linux, the TV), for the
    // "Resources" log line: what running several captures at once costs. The GC heap alone
    // misses native libraries and the video plane's buffers.
    //
    // Tizen-independent, so it is unit-tested in CI.
    static class ProcessStats
    {
        public readonly struct Sample
        {
            public Sample(long rssKb, long cpuTicks, long atMs) { RssKb = rssKb; CpuTicks = cpuTicks; AtMs = atMs; }
            public long RssKb { get; }       // -1: unknown
            public long CpuTicks { get; }    // user + system, in clock ticks (USER_HZ, 100 on the TV); -1: unknown
            public long AtMs { get; }
        }

        public static Sample Read()
        {
            long rss = -1, cpu = -1;
            try { rss = ParseRssKb(File.ReadAllText("/proc/self/status")); } catch (Exception) { }
            try { cpu = ParseCpuTicks(File.ReadAllText("/proc/self/stat")); } catch (Exception) { }
            return new Sample(rss, cpu, Environment.TickCount64);
        }

        // CPU use between two samples in percent of one core, assuming 100 ticks per second;
        // -1 if either is unknown.
        public static double CpuPercent(Sample from, Sample to)
        {
            long ms = to.AtMs - from.AtMs;
            if (from.CpuTicks < 0 || to.CpuTicks < 0 || ms <= 0) return -1;
            return (to.CpuTicks - from.CpuTicks) * 10.0 * 100 / ms;   // 1 tick = 10 ms
        }

        // VmRSS from /proc/self/status, in kB; -1 if missing.
        public static long ParseRssKb(string status)
        {
            foreach (var line in status.Split('\n'))
            {
                if (!line.StartsWith("VmRSS:", StringComparison.Ordinal)) continue;
                var parts = line.Substring(6).Trim().Split(' ');
                return long.TryParse(parts[0], out long kb) ? kb : -1;
            }
            return -1;
        }

        // utime + stime from /proc/self/stat (fields 14 and 15; the command name in parentheses
        // may contain spaces, so count from the last ')'); -1 if unreadable.
        public static long ParseCpuTicks(string stat)
        {
            int close = stat.LastIndexOf(')');
            if (close < 0) return -1;
            var fields = stat.Substring(close + 1).Trim().Split(' ');
            // fields[0] is field 3 (state), so utime (14) is fields[11] and stime (15) fields[12].
            if (fields.Length < 13 || !long.TryParse(fields[11], out long utime) || !long.TryParse(fields[12], out long stime)) return -1;
            return utime + stime;
        }
    }
}
