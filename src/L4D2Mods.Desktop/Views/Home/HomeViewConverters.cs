using System.Globalization;
using System.Windows.Data;

namespace L4D2Mods.Desktop.Views.Home;

/// <summary>
/// 将 <see cref="DateTimeOffset"/>（UTC）格式化为首页时间线本地紧凑时间（今日 HH:mm / 昨日 昨天 HH:mm / 更早 MM-dd HH:mm）。
/// </summary>
public sealed class ActivityTimestampConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values is not [DateTimeOffset utc, DateTime today, bool english] || today == default)
        {
            return string.Empty;
        }

        var local = utc.ToLocalTime();
        if (local.Date == today)
        {
            return local.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        if (local.Date == today.AddDays(-1))
        {
            return english ? $"Yesterday {local:HH:mm}" : $"昨天 {local:HH:mm}";
        }

        return local.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
