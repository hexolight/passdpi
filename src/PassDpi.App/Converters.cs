using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;

namespace PassDpi.App;

/// <summary>
/// value.ToString() == parameter → true (tab pages, segmented choices). Back: a radio button that becomes
/// checked — by mouse, keyboard or screen reader — writes its parameter to the source.
/// </summary>
public sealed class EqConverter : IValueConverter
{
    public static readonly EqConverter Instance = new();

    public object Convert(object? value, Type t, object? p, CultureInfo c) =>
        string.Equals(value?.ToString(), p?.ToString(), StringComparison.Ordinal);

    public object? ConvertBack(object? value, Type t, object? p, CultureInfo c)
    {
        if (value is not true || p == null) return BindingOperations.DoNothing;
        if (t == typeof(int) && int.TryParse(p.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return i;
        return p.ToString();
    }
}
