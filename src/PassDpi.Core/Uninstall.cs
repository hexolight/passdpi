namespace PassDpi.Core;

/// <summary>
/// Removal steps that are the same on every platform. Operating-system and engine specific steps live in
/// <see cref="Platform.IHostPlatform"/> and the engine. Only touches PassDPI's fixed paths.
/// </summary>
public static class Uninstall
{
    public static void DeleteDataDir(ILog log)
    {
        TryDeleteDir(AppPaths.DataDir, log);
    }

    public static void TryDeleteDir(string dir, ILog log)
    {
        for (var i = 0; i < 5; i++)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (i == 4) log.Warn($"Could not delete {dir}: {ex.Message}");
                Thread.Sleep(300);
            }
        }
    }
}
