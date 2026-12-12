using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PassDpi.App.Services;
using PassDpi.App.ViewModels;

namespace PassDpi.App;

public partial class MainWindow : Window, IUiHost
{
    private readonly MainViewModel _vm;

    public MainWindow() : this(new UiPrefs(), []) { } // designer

    public MainWindow(UiPrefs prefs, string[] args)
    {
        InitializeComponent();
        _vm = new MainViewModel(prefs, this, ClientPlatform.Current);
        DataContext = _vm;
        Opened += async (_, _) =>
        {
            await _vm.InitializeAsync();
#if DEBUG
            await SnapshotIfAskedAsync(args);
#endif
        };
        // Closing the window ends the process entirely (no tray icon, nothing left in RAM).
        Closed += (_, _) => _vm.Dispose();
        // Keep the log scrolled to the newest line.
        LogBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty) LogBox.CaretIndex = LogBox.Text?.Length ?? 0;
        };
    }

    private void SiteChanged(object? sender, RoutedEventArgs e) => _vm.SitesDirty = true;

    // ------------------------------------------------------------------ IUiHost

    public async Task<bool> ConfirmAsync(string text) =>
        await MessageWindow.Create("PassDPI", text, Loc.I["Dlg.Yes"], Loc.I["Dlg.No"]).ShowDialog<bool>(this);

    public Task InfoAsync(string text) =>
        MessageWindow.Create("PassDPI", text, Loc.I["Dlg.Ok"], null).ShowDialog<bool>(this);

    public async Task<string?> PickFolderAsync(string title)
    {
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
    }

    public async Task CopyAsync(string text)
    {
        try { if (Clipboard is { } c) await c.SetTextAsync(text); } catch { }
    }

    public void ApplyTheme(string theme) => App.ApplyTheme(theme);

    public void Quit() => Close();

#if DEBUG
    /// <summary>Developer aid: --snapshot &lt;png&gt; [tab] [theme] [lang] renders the window to a PNG and exits.</summary>
    private async Task SnapshotIfAskedAsync(string[] args)
    {
        var i = Array.IndexOf(args, "--snapshot");
        if (i < 0 || i + 1 >= args.Length) return;
        if (i + 3 < args.Length) App.ApplyTheme(args[i + 3]);
        if (i + 4 < args.Length) Loc.I.SetLanguage(args[i + 4]);
        if (i + 2 < args.Length && int.TryParse(args[i + 2], out var tab)) _vm.SelectedTab = tab;
        await Task.Delay(2500);
        var scale = RenderScaling;
        var size = new Avalonia.PixelSize((int)(Bounds.Width * scale), (int)(Bounds.Height * scale));
        using var bmp = new Avalonia.Media.Imaging.RenderTargetBitmap(size, new Avalonia.Vector(96 * scale, 96 * scale));
        bmp.Render(this);
#pragma warning disable CS0618 // the default PNG encoder is all a debug snapshot needs
        using (var fs = File.Create(args[i + 1])) bmp.Save(fs);
#pragma warning restore CS0618
        Close();
    }
#endif
}
