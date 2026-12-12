using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using PassDpi.App.Services;

namespace PassDpi.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (Program.SetupError is { } error)
            {
                desktop.MainWindow = MessageWindow.Create("PassDPI setup", error, ok: "OK", cancel: null);
            }
            else
            {
                var prefs = UiPrefs.Load();
                if (prefs.Language != null) Loc.I.SetLanguage(prefs.Language);
                ApplyTheme(prefs.Theme);
                desktop.MainWindow = new MainWindow(prefs, desktop.Args ?? []);
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    public static void ApplyTheme(string theme)
    {
        if (Current != null) Current.RequestedThemeVariant = theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
    }
}
