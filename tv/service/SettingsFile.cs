using System.IO;
using System.Text;

namespace Service
{
    // The settings files the launcher's commands save in the app's data directory
    // (set-outputs: OutputConfig, set-capture: CaptureSettings).
    static class SettingsFile
    {
        // Writes json to path through a temp file: its data is flushed to the disk (fsync)
        // before it is renamed over path, and on Linux the rename replaces path atomically. So
        // after a power cut path holds either the previous settings or the new ones, never half
        // a file (if the rename itself didn't reach the disk, the previous settings come back at
        // the next start).
        public static void WriteAtomic(string path, string json)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes, 0, bytes.Length);
                file.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, true);
        }
    }
}
