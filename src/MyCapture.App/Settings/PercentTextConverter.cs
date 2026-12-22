using System.Globalization;
using System.Windows.Data;

namespace MyCapture.App.Settings;

/// <summary>
/// Lets a slider edit the same text as the number box beside it. While that text is not a number, the
/// slider stays where it is.
/// </summary>
public sealed class PercentTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        double.TryParse(value as string, NumberStyles.Float, CultureInfo.InvariantCulture, out double percent) && double.IsFinite(percent)
            ? percent
            : Binding.DoNothing;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double percent ? Math.Round(percent).ToString(CultureInfo.InvariantCulture) : Binding.DoNothing;
}
