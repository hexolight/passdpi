using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PassDpi.App;

/// <summary>Small themed message / yes-no dialog. Result: true for the first button.</summary>
public static class MessageWindow
{
    public static Window Create(string title, string text, string ok, string? cancel)
    {
        var w = new Window
        {
            Title = title,
            Width = 380,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = cancel == null,
        };
        w.Bind(Window.BackgroundProperty, w.GetResourceObservable("Bg"));
        if (Application.Current?.TryFindResource("UiFont", out var font) == true && font is FontFamily f) w.FontFamily = f;

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var okButton = new Button { Content = ok, MinWidth = 90, IsDefault = true };
        okButton.Classes.Add(cancel == null ? "primary" : "danger");
        okButton.Click += (_, _) => w.Close(true);
        if (cancel != null)
        {
            var c = new Button { Content = cancel, MinWidth = 90, IsCancel = true };
            c.Click += (_, _) => w.Close(false);
            buttons.Children.Add(c);
        }
        buttons.Children.Add(okButton);

        var body = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13 };
        body.Bind(TextBlock.ForegroundProperty, w.GetResourceObservable("Text"));
        w.Content = new StackPanel { Margin = new Thickness(20), Spacing = 18, Children = { body, buttons } };
        if (cancel == null && w.Owner == null) w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return w;
    }
}
