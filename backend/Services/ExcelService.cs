using System.Globalization;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using MopTracker.Api.Infrastructure;

namespace MopTracker.Api.Services;

/// <summary>Excel upload/download helpers. Uploads: the first sheet's first row is the header;
/// headers are cleaned ("code_type", "Code-Type" → "CODE TYPE") and blank cells read as "".
/// Cell values keep their type (whole numbers as integers, dates as DateTime, text as text).</summary>
public static partial class ExcelService
{
    public static string CleanHeader(object? raw)
    {
        var s = Py.Str(raw).Trim();
        s = TrailingColon().Replace(s, "");
        s = Separators().Replace(s, " ");
        return s.Trim().ToUpperInvariant();
    }

    public static List<Dictionary<string, object>> ReadExcel(Stream content)
    {
        using var workbook = new XLWorkbook(content);
        var sheet = workbook.Worksheets.First();
        var range = sheet.RangeUsed();
        var rows = new List<Dictionary<string, object>>();
        if (range is null) return rows;

        var firstRow = range.FirstRow().RowNumber();
        var lastRow = range.LastRow().RowNumber();
        var firstCol = range.FirstColumn().ColumnNumber();
        var lastCol = range.LastColumn().ColumnNumber();

        // Header names, de-duplicated the way pandas does ("SKU", "SKU.1", ...).
        var headers = new List<string>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var c = firstCol; c <= lastCol; c++)
        {
            var value = CellValue(sheet.Cell(firstRow, c));
            var name = value is string s && s.Length == 0 ? $"Unnamed: {c - firstCol}" : Py.Str(value);
            if (seen.TryGetValue(name, out var n))
            {
                seen[name] = n + 1;
                name = $"{name}.{n + 1}";
            }
            else seen[name] = 0;
            headers.Add(CleanHeader(name));
        }

        for (var r = firstRow + 1; r <= lastRow; r++)
        {
            var row = new Dictionary<string, object>(StringComparer.Ordinal);
            for (var c = firstCol; c <= lastCol; c++)
                row[headers[c - firstCol]] = CellValue(sheet.Cell(r, c));
            rows.Add(row);
        }
        return rows;
    }

    private static object CellValue(IXLCell cell)
    {
        var v = cell.CachedValue;
        if (v.IsBlank) return "";
        if (v.IsBoolean) return v.GetBoolean();
        if (v.IsDateTime) return v.GetDateTime();
        if (v.IsTimeSpan) return v.GetTimeSpan().ToString();
        if (v.IsNumber)
        {
            var d = v.GetNumber();
            if (d == Math.Floor(d) && Math.Abs(d) < 9e15) return (long)d;
            return d;
        }
        if (v.IsText) return v.GetText();
        if (v.IsError) return v.GetError().ToString();
        return v.ToString(CultureInfo.InvariantCulture);
    }

    public static bool HasAnyAlias(ICollection<string> columns, IEnumerable<string> aliases) => aliases.Any(columns.Contains);

    public static object GetValue(Dictionary<string, object> row, IEnumerable<string> aliases)
    {
        foreach (var alias in aliases)
            if (row.TryGetValue(alias, out var value)) return value ?? "";
        return "";
    }

    /// <summary>str(value).strip() as the Python backend did.</summary>
    public static string GetText(Dictionary<string, object> row, IEnumerable<string> aliases) => Py.Str(GetValue(row, aliases)).Trim();

    public static byte[] BuildXlsx(IEnumerable<(string Name, IReadOnlyList<IDictionary<string, object?>> Rows)> sheets)
    {
        using var workbook = new XLWorkbook();
        foreach (var (name, rows) in sheets)
        {
            var sheet = workbook.Worksheets.Add(name.Length > 31 ? name[..31] : name);
            var columns = new List<string>();
            var known = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
                foreach (var key in row.Keys)
                    if (known.Add(key)) columns.Add(key);

            for (var c = 0; c < columns.Count; c++)
            {
                var cell = sheet.Cell(1, c + 1);
                cell.Value = columns[c];
                cell.Style.Font.Bold = true;
                cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            }
            for (var r = 0; r < rows.Count; r++)
            {
                for (var c = 0; c < columns.Count; c++)
                {
                    rows[r].TryGetValue(columns[c], out var value);
                    SetCell(sheet.Cell(r + 2, c + 1), value);
                }
            }
        }
        if (!workbook.Worksheets.Any()) workbook.Worksheets.Add("Sheet1");
        using var ms = new MemoryStream();
        workbook.SaveAs(ms);
        return ms.ToArray();
    }

    private static void SetCell(IXLCell cell, object? value)
    {
        switch (value)
        {
            case null: break;
            case "": break; // an empty string is a blank cell, as pandas/openpyxl wrote it
            case string s: cell.Value = s.Length > 32767 ? s[..32767] : s; break;
            case bool b: cell.Value = b; break;
            case DateTime dt:
                cell.Value = dt;
                cell.Style.NumberFormat.Format = "yyyy-mm-dd hh:mm:ss";
                break;
            case double d: cell.Value = d; break;
            case float f: cell.Value = f; break;
            case decimal m: cell.Value = m; break;
            case int i: cell.Value = i; break;
            case long l: cell.Value = l; break;
            case short sh: cell.Value = sh; break;
            case byte by: cell.Value = by; break;
            default: cell.Value = Py.Str(value); break;
        }
    }

    public static byte[] BuildXlsx(params (string Name, IEnumerable<IDictionary<string, object?>> Rows)[] sheets) =>
        BuildXlsx(sheets.Select(s => (s.Name, (IReadOnlyList<IDictionary<string, object?>>)s.Rows.ToList())));

    private static readonly string[] DateFormats = ["dd-MM-yyyy HH:mm", "dd-MM-yyyy", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd"];

    /// <summary>Cell coercion for the inventory_data / latest_zfg uploads.</summary>
    public static object? ParseFieldValue(object? raw, ParseKind kind)
    {
        if (raw is null || (raw is string rs && rs.Trim().Length == 0)) return null;

        switch (kind)
        {
            case ParseKind.Str:
            {
                var s = Py.Str(raw).Trim();
                return s.Length == 0 ? null : s;
            }
            case ParseKind.Float:
            case ParseKind.Int:
            {
                var s = Py.Str(raw).Trim().Replace(",", "");
                if (s.Length == 0) return null;
                if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return null;
                if (double.IsNaN(value) || double.IsInfinity(value)) return null;
                return kind == ParseKind.Int ? Py.Round(value) : value;
            }
            case ParseKind.Bit:
            {
                var s = Py.Str(raw).Trim().ToLowerInvariant();
                if (s is "1" or "true" or "yes" or "y") return true;
                if (s is "0" or "false" or "no" or "n") return false;
                return null;
            }
            case ParseKind.Date:
            {
                if (raw is DateTime dt) return dt;
                var s = Py.Str(raw).Trim();
                if (DateTime.TryParseExact(s, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) return parsed;
                if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed)) return parsed;
                return null;
            }
            default:
                return raw;
        }
    }

    [GeneratedRegex(@":\s*$")]
    private static partial Regex TrailingColon();

    [GeneratedRegex(@"[\s_-]+")]
    private static partial Regex Separators();
}

public static partial class Parsing
{
    /// <summary>Strips ₹ / commas / whitespace and parses a number, or null if not parseable.
    /// Matches the scraper's mop_scraper.utils.parse_price.</summary>
    public static double? ParsePrice(object? value)
    {
        switch (value)
        {
            case null: return null;
            case double d: return d;
            case float f: return f;
            case long l: return l;
            case int i: return i;
            case decimal m: return (double)m;
            case bool b: return b ? 1 : 0;
        }
        var s = Py.Str(value).Trim();
        if (s.Length == 0) return null;
        s = s.Replace("₹", "").Replace(",", "").Trim();
        s = NonNumeric().Replace(s, "");
        if (s.Length == 0 || s == ".") return null;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ? result : null;
    }

    [GeneratedRegex(@"[^\d.]")]
    private static partial Regex NonNumeric();
}
