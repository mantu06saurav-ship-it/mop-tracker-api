using System.Globalization;

namespace MopTracker.Api.Infrastructure;

/// <summary>Formatting and rounding helpers that reproduce what the Python backend produced, so
/// report text, email HTML and Excel files read the same as before.</summary>
public static class Py
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Python's str(): floats keep a ".0" when whole (746.0), None is "None".</summary>
    public static string Str(object? value) => value switch
    {
        null => "None",
        string s => s,
        bool b => b ? "True" : "False",
        double d => FloatStr(d),
        float f => FloatStr(f),
        decimal m => FloatStr((double)m),
        DateTime dt => dt.ToString(dt.Ticks % TimeSpan.TicksPerSecond == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.ffffff", Inv),
        IFormattable f => f.ToString(null, Inv),
        _ => value.ToString() ?? "",
    };

    private static string FloatStr(double d)
    {
        if (double.IsNaN(d)) return "nan";
        if (double.IsInfinity(d)) return d > 0 ? "inf" : "-inf";
        if (d == Math.Floor(d) && Math.Abs(d) < 1e16) return d.ToString("0", Inv) + ".0";
        return d.ToString("R", Inv);
    }

    /// <summary>Python's round(x): to the nearest integer, ties to even.</summary>
    public static long Round(double x) => (long)Math.Round(x, MidpointRounding.ToEven);

    /// <summary>Python's str.title() for simple words.</summary>
    public static string Title(string s) =>
        string.Join(" ", s.Split(' ').Select(w => w.Length == 0 ? w : char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant()));
}

/// <summary>Dates for display, file names and the daily email schedule use India Standard Time,
/// whatever time zone the hosting server runs in.</summary>
public static class Ist
{
    private static readonly TimeZoneInfo Zone = FindZone();

    private static TimeZoneInfo FindZone()
    {
        foreach (var id in new[] { "Asia/Kolkata", "India Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone("IST", TimeSpan.FromHours(5.5), "IST", "IST");
    }

    public static DateTime Now => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Zone);
    public static string Today => Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static string FileStamp => Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
    public static string Display(DateTime dt) => dt.ToString("dd MMM yyyy, hh:mm tt", CultureInfo.InvariantCulture);
    public static string Iso => Now.ToString("yyyy-MM-ddTHH:mm:ss.ffffff", CultureInfo.InvariantCulture);
}
