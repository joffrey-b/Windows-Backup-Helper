using System.Globalization;

namespace WindowsBackupHelper.Core.Storage;

/// <summary>Formats a byte count as a human-readable size (KB/MB/GB/TB, binary/1024-based --
/// matching what Windows Explorer's own "Size" column shows).</summary>
public static class ByteSize
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

    public static string Format(double bytes, CultureInfo culture)
    {
        var size = bytes;
        var unitIndex = 0;
        while (size >= 1024 && unitIndex < Units.Length - 1)
        {
            size /= 1024;
            unitIndex++;
        }

        return $"{size.ToString(unitIndex == 0 ? "N0" : "N1", culture)} {Units[unitIndex]}";
    }
}
