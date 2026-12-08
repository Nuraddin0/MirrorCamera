using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using MirrorCamera.Core.Models;

namespace MirrorCamera.App.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool flag = value is true;
        if (parameter is string s && s.Equals("Invert", StringComparison.OrdinalIgnoreCase))
        {
            flag = !flag;
        }
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool visible = value is Visibility.Visible;
        if (parameter is string s && s.Equals("Invert", StringComparison.OrdinalIgnoreCase))
        {
            visible = !visible;
        }
        return visible;
    }
}

public sealed class EnumEqualsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is null || parameter is null)
        {
            return false;
        }

        if (parameter is string paramStr && value.GetType().IsEnum)
        {
            return string.Equals(value.ToString(), paramStr, StringComparison.OrdinalIgnoreCase);
        }

        return Equals(value, parameter);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not true || parameter is null)
        {
            return Binding.DoNothing;
        }

        if (parameter is string paramStr && targetType.IsEnum)
        {
            return Enum.Parse(targetType, paramStr, ignoreCase: true);
        }

        return parameter;
    }
}

public sealed class HexToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush FallbackBrush = new(Color.FromRgb(0x1E, 0x29, 0x3B));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string hex && !string.IsNullOrWhiteSpace(hex))
        {
            try
            {
                string normalized = hex.StartsWith('#') ? hex : "#" + hex;
                if (ColorConverter.ConvertFromString(normalized) is Color c)
                {
                    var brush = new SolidColorBrush(c);
                    brush.Freeze();
                    return brush;
                }
            }
            catch
            {
                // Ignore malformed partial hex while user types
            }
        }
        return FallbackBrush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>
/// Maps dBFS (-60..0) to normalized 0.0..1.0 scale for VU level bars.
/// </summary>
public sealed class DbToScaleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        double db = value switch
        {
            double d => d,
            float f => f,
            _ => -60.0
        };

        if (double.IsNaN(db) || double.IsInfinity(db))
        {
            return 0.0;
        }

        double clamped = Math.Clamp((db + 60.0) / 60.0, 0.0, 1.0);
        if (parameter is string maxWidthStr && double.TryParse(maxWidthStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double maxWidth))
        {
            return clamped * maxWidth;
        }

        return clamped;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class DiagnosticSeverityToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush PassBrush = BrushHelper.CreateFrozen(0x10, 0xB9, 0x81);
    private static readonly SolidColorBrush WarnBrush = BrushHelper.CreateFrozen(0xF5, 0x9E, 0x0B);
    private static readonly SolidColorBrush FailBrush = BrushHelper.CreateFrozen(0xEF, 0x44, 0x44);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value switch
        {
            DiagnosticCheckSeverity.Pass => PassBrush,
            DiagnosticCheckSeverity.Warning => WarnBrush,
            DiagnosticCheckSeverity.Fail => FailBrush,
            _ => WarnBrush
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

internal static class BrushHelper
{
    public static SolidColorBrush CreateFrozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
