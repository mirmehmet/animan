using System.Globalization;
using System.Windows.Data;
using AniMan.Core.Common;
using AniMan.Localization;

namespace AniMan.Converters;

[ValueConversion(typeof(DateTime?), typeof(string))]
public class DaysRemainingConverter : IValueConverter, IMultiValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        FormatRemaining(value as DateTime?, protectedUntilUtc: null);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var deletedAt = values.Length > 0 ? values[0] as DateTime? : null;
        var protectedUntil = values.Length > 1 ? values[1] as DateTime? : null;
        return FormatRemaining(deletedAt, protectedUntil);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static string FormatRemaining(DateTime? deletedAt, DateTime? protectedUntilUtc)
    {
        if (deletedAt is null) return "?";
        var remaining = TrashPolicy.DaysLeft(deletedAt.Value, DateTime.UtcNow, protectedUntilUtc);
        var fmt = LocalizationManager.Get(remaining == 1 ? "Settings_TrashOneDayLeft" : "Settings_TrashDaysLeft");
        return string.Format(LocalizationManager.Culture, fmt, remaining);
    }
}
