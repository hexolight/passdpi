using Avalonia;
using PassDpi.Setup;

namespace PassDpi.App;

public static class Program
{
    /// <summary>Set when the elevated install/uninstall helper failed; the app then only shows this message.</summary>
    internal static string? SetupError { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        // Elevated helper modes (launched by the UI with administrator rights). No window unless something failed.
        if (args.Contains("--install") || args.Contains("--uninstall"))
        {
            var code = RunSetup(args);
            if (code == 0) return 0;
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            return code;
        }
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();

    private static int RunSetup(string[] args)
    {
        if (!Installer.IsSupported)
        {
            SetupError = "This operating system isn't supported yet.";
            return 1;
        }
        var log = new ListLog();
        try
        {
            if (args.Contains("--uninstall"))
            {
                Installer.Uninstall(log);
                return 0;
            }
            var owner = ArgValue(args, "--owner") ?? ArgValue(args, "--owner-sid") ?? throw new ArgumentException("--owner missing");
            var folder = ArgValue(args, "--engine-folder");
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            Installer.InstallAsync(owner, folder, log, cts.Token).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex)
        {
            var details = string.Join(Environment.NewLine, log.Lines.TakeLast(12));
            SetupError = $"{ex.Message}{Environment.NewLine}{Environment.NewLine}{details}";
            // Linux: pkexec runs us without access to the user's display, so the app that started us shows it.
            if (!OperatingSystem.IsWindows()) { Console.Error.WriteLine(SetupError); Environment.Exit(1); }
            return 1;
        }
    }

    private static string? ArgValue(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
