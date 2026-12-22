using System.Globalization;
using System.Windows.Data;
using WindowsBackupHelper.Core.Storage;

namespace WindowsBackupHelper.App.Views;

/// <summary>Shows a byte count as a human-readable size, since a raw one is hard to read at
/// multi-gigabyte scale. ConverterParameter is appended as is ("/s" for a speed).</summary>
public sealed class ByteSizeConverter : IValueConverter
{
    public static readonly ByteSizeConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        long bytes => ByteSize.Format(bytes, culture) + parameter,
        double bytes => ByteSize.Format(bytes, culture) + parameter,
        _ => "",
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
