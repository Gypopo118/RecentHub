using System.IO;

namespace RecentHub.Services;

public static class Log
{
    private static readonly object Gate = new();

    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RecentHub");

    public static void Write(Exception ex) => Write(ex.ToString());

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Dir);
                var path = Path.Combine(Dir, "recenthub.log");
                try
                {
                    var info = new FileInfo(path);
                    if (info.Exists && info.Length > 512 * 1024)
                        File.Move(path, path + ".old", true);
                }
                catch { }

                File.AppendAllText(path,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message.Trim()}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never take the app down.
        }
    }
}
