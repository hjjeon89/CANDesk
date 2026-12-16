using System.IO;

namespace CANDesk.Hal;

/// <summary>
/// Lightweight, bounded diagnostic log for isolating hardware TX/RX bursts and Vector driver
/// events at runtime. Never throws and caps file size to avoid disk growth.
/// </summary>
public static class BusDiagnosticsLog
{
    private const long MaxFileBytes = 256 * 1024;
    private static readonly object Gate = new();
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CANDesk",
        "tx_rx_diag.log");

    public static string FilePath => LogPath;

    public static void Write(string category, string message)
    {
        try
        {
            var line = $"{DateTime.Now:HH:mm:ss.fff} [{category}] {message}{Environment.NewLine}";
            lock (Gate)
            {
                var dir = Path.GetDirectoryName(LogPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxFileBytes)
                {
                    File.WriteAllText(LogPath, line);
                }
                else
                {
                    File.AppendAllText(LogPath, line);
                }
            }
        }
        catch
        {
            // Diagnostics must never disrupt CAN I/O or UI flow.
        }
    }
}
