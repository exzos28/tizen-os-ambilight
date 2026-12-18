using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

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

        // CPU ticks of this process's threads by name (/proc/self/task/<tid>/stat; threads of the
        // same name summed: the thread pool's workers, for one). Empty if /proc can't be read.
        public static Dictionary<string, long> ReadThreads()
        {
            var ticks = new Dictionary<string, long>();
            try
            {
                foreach (var task in Directory.GetDirectories("/proc/self/task"))
                {
                    string stat;
                    try { stat = File.ReadAllText(Path.Combine(task, "stat")); }
                    catch (Exception) { continue; }   // the thread ended
                    string name = ParseThreadName(stat);
                    long t = ParseCpuTicks(stat);
                    if (name == null || t < 0) continue;
                    ticks[name] = ticks.TryGetValue(name, out long sum) ? sum + t : t;
                }
            }
            catch (Exception) { }
            return ticks;
        }

        // The busiest threads between two ReadThreads, "name 12.3%" (of one core) busiest first,
        // ";"-separated: the count busiest at 1% or more. A thread that ended in between counts
        // as 0, one that started as all of its time.
        public static string BusiestThreads(Dictionary<string, long> from, Dictionary<string, long> to, long ms, int count = 5)
        {
            if (ms <= 0 || to.Count == 0) return "";
            return string.Join("; ", to
                .Select(t => (name: t.Key, percent: Math.Max(0, t.Value - (from.TryGetValue(t.Key, out long was) ? was : 0)) * 10.0 * 100 / ms))
                .Where(t => t.percent >= 1)
                .OrderByDescending(t => t.percent)
                .Take(count)
                .Select(t => t.name + " " + t.percent.ToString("0.0", CultureInfo.InvariantCulture) + "%"));
        }

        // The thread name in a /proc/<pid>/task/<tid>/stat line (between the first "(" and the
        // last ")": it may contain both); null if there is none.
        public static string ParseThreadName(string stat)
        {
            int open = stat.IndexOf('('), close = stat.LastIndexOf(')');
            return open < 0 || close <= open ? null : stat.Substring(open + 1, close - open - 1);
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
