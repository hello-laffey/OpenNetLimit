using System.Globalization;

namespace OpenNetLimit.Core;

/// <summary>Localize dates, but always use a zero-padded 24-hour clock. Callers choose the time zone.</summary>
public static class ClockText
{
    public static string Minutes(DateTime time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);
    public static string Seconds(DateTime time) => time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    public static string WithDate(DateTime time, CultureInfo culture) =>
        string.Create(culture, $"{time:d} {time:HH':'mm}");
}
