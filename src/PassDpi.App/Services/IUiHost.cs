namespace PassDpi.App.Services;

/// <summary>Window-level things the view model asks of the view (dialogs, clipboard, theme, quitting).</summary>
public interface IUiHost
{
    Task<bool> ConfirmAsync(string text);
    Task InfoAsync(string text);
    Task<string?> PickFolderAsync(string title);
    Task CopyAsync(string text);
    void ApplyTheme(string theme);
    void Quit();
}
