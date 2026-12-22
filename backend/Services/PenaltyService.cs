using System.Text.RegularExpressions;
using MopTracker.Api.Infrastructure;

namespace MopTracker.Api.Services;

/// <summary>"MOP Breached Summary" penalty report — one row per (portal, seller) group of
/// below-MOP listings, with a ₹250 Vertical-Head and ₹250 KAM penalty per breached article
/// (a breach needs the shortfall to exceed the ₹15 tolerance).</summary>
public static partial class PenaltyService
{
    public static string NormalizeSellerKey(string? seller) =>
        string.IsNullOrEmpty(seller) ? "" : NonAlnum().Replace(seller, "").ToUpperInvariant();

    public static string ComputeVerticalFromSeller(string? seller)
    {
        var key = NormalizeSellerKey(seller);
        return key.Contains("LIBERTYSHOESLTD") || key.Contains("LIBERTYSHOESLIMITED") ? "MP" : "OR";
    }

    public static string? MatchPenaltyPortalKey(string? portal)
    {
        if (string.IsNullOrEmpty(portal)) return null;
        var p = portal.ToLowerInvariant();
        foreach (var (key, _) in Constants.PenaltyPortalCols)
            if (p.Contains(key)) return key;
        return null;
    }

    public static Row? FindSellerMapping(IReadOnlyList<Row> mappingRows, string? seller, string? portalKey)
    {
        if (portalKey is null) return null;
        if (ComputeVerticalFromSeller(seller) == "MP")
            return mappingRows.FirstOrDefault(m =>
                (m.Str("portal") ?? "").ToLowerInvariant() == portalKey && (m.Str("sub_type") ?? "").ToUpperInvariant() == "MP");
        var sellerKey = NormalizeSellerKey(seller);
        return mappingRows.FirstOrDefault(m =>
            (m.Str("portal") ?? "").ToLowerInvariant() == portalKey && NormalizeSellerKey(m.Str("seller")) == sellerKey);
    }

    private sealed class Group
    {
        public string? PortalKey;
        public string Seller = "";
        public double MopSum;
        public double PortalSum;
        public readonly HashSet<string> BreachArticles = new(StringComparer.Ordinal);
        public int BreachRowCount;
    }

    public static List<Dictionary<string, object?>> BuildPenaltyReportRows(IEnumerable<Row> belowRows, IReadOnlyList<Row> mappingRows)
    {
        var groups = new Dictionary<(string?, string), Group>();
        var order = new List<(string?, string)>();

        foreach (var row in belowRows)
        {
            var portalKey = MatchPenaltyPortalKey(row.Str("portal"));
            var seller = string.IsNullOrEmpty(row.Str("seller")) ? "Unknown Seller" : row.Str("seller")!;
            var key = (portalKey, seller);
            if (!groups.TryGetValue(key, out var g))
            {
                g = new Group { PortalKey = portalKey, Seller = seller };
                groups[key] = g;
                order.Add(key);
            }
            var mop = row.Num("mop") ?? 0;
            var price = row.Num("price_scraped") ?? 0;
            g.MopSum += mop;
            g.PortalSum += price;
            if (mop - price > Constants.PenaltyGapTolerance)
            {
                var article = row.Str("article");
                if (!string.IsNullOrEmpty(article)) g.BreachArticles.Add(article);
                else g.BreachRowCount++;
            }
        }

        const int rate = Constants.PenaltyVhRate + Constants.PenaltyKamRate;
        var labels = Constants.PenaltyPortalCols.ToDictionary(c => c.Key, c => c.Label);
        var rows = new List<Dictionary<string, object?>>();
        foreach (var key in order)
        {
            var g = groups[key];
            var mapping = FindSellerMapping(mappingRows, g.Seller, g.PortalKey);
            var mopValue = Py.Round(g.MopSum);
            var portalValue = Py.Round(g.PortalSum);
            var variance = portalValue - mopValue;
            var variancePct = mopValue != 0 ? Py.Round((double)variance / mopValue * 100) : 0;
            var breached = g.BreachArticles.Count > 0 ? g.BreachArticles.Count : g.BreachRowCount;
            rows.Add(new Dictionary<string, object?>
            {
                ["portalLabel"] = g.PortalKey is not null && labels.TryGetValue(g.PortalKey, out var label) ? label : Py.Title(g.PortalKey ?? "Unknown"),
                ["verticalHead"] = mapping is not null ? mapping.Get("vertical_head") : "Unmapped",
                ["kam"] = mapping is not null ? mapping.Get("kam") : "—",
                ["seller"] = g.Seller,
                ["mopValue"] = mopValue,
                ["portalValue"] = portalValue,
                ["variance"] = variance,
                ["variancePct"] = variancePct,
                ["breachedCount"] = breached,
                ["penaltyRate"] = rate,
                ["penaltyAmount"] = breached * rate,
                ["vhPenaltyAmount"] = breached * Constants.PenaltyVhRate,
                ["kamPenaltyAmount"] = breached * Constants.PenaltyKamRate,
            });
        }

        return rows
            .OrderBy(r => r["verticalHead"]?.ToString() ?? "", StringComparer.Ordinal)
            .ThenBy(r => r["kam"]?.ToString() ?? "", StringComparer.Ordinal)
            .ThenBy(r => r["seller"]?.ToString() ?? "", StringComparer.Ordinal)
            .ToList();
    }

    [GeneratedRegex("[^A-Za-z0-9]")]
    private static partial Regex NonAlnum();
}
