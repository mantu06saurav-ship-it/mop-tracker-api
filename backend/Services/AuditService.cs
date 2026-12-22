using System.Text.RegularExpressions;
using MopTracker.Api.Infrastructure;

namespace MopTracker.Api.Services;

/// <summary>Cross-checks each MOP-tracked listing's scraped data against SAP ZFG master data:
/// title-format compliance, MRP match, rating/review presence, in-stock frontend sync.</summary>
public sealed partial class AuditService(Db db, DashboardService dashboard)
{
    /// <summary>latest_zfg.sku is zero-padded to 15 chars; mop_data.sku_code is the bare
    /// 10-digit code — join on the last 10 characters.</summary>
    public static string? BaseSkuFromZfg(string? sku) =>
        string.IsNullOrEmpty(sku) ? null : sku.Length <= 10 ? sku : sku[^10..];

    private static string Lower(object? v) => Py.Str(v).ToLowerInvariant();

    private static bool DeptMatchesTitle(object? deptt, string titleLower)
    {
        if (IsFalsy(deptt)) return true;
        var d = Lower(deptt);
        if (titleLower.Contains(d)) return true;
        return d == "kids" && (titleLower.Contains("boys") || titleLower.Contains("girls"));
    }

    private static bool IsFalsy(object? v) => v is null || (v is string s && s.Length == 0);

    public static string BuildTargetTitle(Row? zfg)
    {
        if (zfg is null) return "No ZFG data";
        object?[] parts = ["Liberty", zfg.Get("brand"), zfg.Get("artical"), zfg.Get("color_ptn"), zfg.Get("class"), zfg.Get("deptt")];
        return string.Join(" ", parts.Where(p => !IsFalsy(p)).Select(Py.Str));
    }

    public static (string, string) TitleMatchCheck(Row? zfg, string? actualTitle)
    {
        if (zfg is null || string.IsNullOrEmpty(actualTitle)) return ("NOT_OK", "Missing ZFG or scraped title data");
        var titleLower = actualTitle.ToLowerInvariant();
        var missing = new List<string>();
        if (!titleLower.Contains("liberty")) missing.Add("Liberty");
        foreach (var (label, column) in new[] { ("Brand", "brand"), ("Article", "artical"), ("Color/PTN", "color_ptn"), ("Class", "class") })
        {
            var value = zfg.Get(column);
            if (!IsFalsy(value) && !titleLower.Contains(Lower(value))) missing.Add(label);
        }
        if (!DeptMatchesTitle(zfg.Get("deptt"), titleLower)) missing.Add("Deptt");
        return missing.Count > 0 ? ("NOT_OK", $"Missing/mismatched: {string.Join(", ", missing)}") : ("OK", "All components matched");
    }

    public static (string, string) MrpRemark(double? target, double? actual)
    {
        if (target is null || actual is null) return ("NOT_OK", "Missing MRP data");
        if (Py.Round(target.Value) == Py.Round(actual.Value)) return ("OK", "Matches");
        return ("NOT_OK", $"Target {Py.Str(target.Value)} vs Actual {Py.Str(actual.Value)}");
    }

    public static (string, string) SyncRemark(Row? tracker)
    {
        var status = tracker?.Str("inventory_status");
        if (!string.IsNullOrEmpty(status) && InStock().IsMatch(status)) return ("OK", "In sync");
        return ("NOT_OK", "Not in sync / no scrape");
    }

    public static Dictionary<string, object?> MakeAuditBlock(string? sku, Row? zfg, Row listing, Row? tracker)
    {
        var actualTitle = tracker?.Str("title");
        var (titleRemark, titleNote) = TitleMatchCheck(zfg, actualTitle);

        var targetMrp = zfg?.Num("mrp");
        var actualMrp = tracker?.Num("mrp");
        var (mrpRemark, mrpNote) = MrpRemark(targetMrp, actualMrp);
        object? actualMrpDisplay = actualMrp;
        if (tracker?.Get("scraped_at") is DateTime scrapedAt && actualMrp is not null)
        {
            // scraped_at is the database server's GETDATE() (IST), so compare against IST.
            var days = (int)Math.Floor((Ist.Now - scrapedAt).TotalDays);
            actualMrpDisplay = $"{Py.Str(actualMrp.Value)} (Days Since Last MRP Update: {days} days ago)";
        }
        var (syncRemark, syncNote) = SyncRemark(tracker);

        var rows = new List<Dictionary<string, object?>>
        {
            new() { ["field"] = "Title", ["target"] = BuildTargetTitle(zfg), ["actual"] = actualTitle, ["remark"] = titleRemark, ["note"] = titleNote },
            new() { ["field"] = "MRP", ["target"] = targetMrp, ["actual"] = actualMrpDisplay, ["remark"] = mrpRemark, ["note"] = mrpNote },
            new() { ["field"] = "Rating", ["target"] = "--", ["actual"] = tracker is not null ? tracker.Get("rating") : "--", ["remark"] = tracker is not null ? "OK" : "--", ["note"] = "" },
            new() { ["field"] = "Review", ["target"] = "--", ["actual"] = tracker is not null ? tracker.Get("reviews") : "--", ["remark"] = tracker is not null ? "OK" : "--", ["note"] = "" },
            new() { ["field"] = "Frontend Sync", ["target"] = "In Stock", ["actual"] = tracker is not null ? tracker.Get("inventory_status") : "--", ["remark"] = syncRemark, ["note"] = syncNote },
        };

        return new Dictionary<string, object?>
        {
            ["sku"] = sku,
            ["artical"] = zfg?.Get("artical"),
            ["brand"] = listing.Get("brand"),
            ["portal"] = listing.Get("portal"),
            ["code"] = listing.Get("code"),
            ["code_type"] = listing.Get("code_type"),
            ["dist_mat"] = zfg?.Get("dist_mat"),
            ["sap_indicator"] = zfg?.Get("sap_indicator"),
            ["size_level"] = zfg?.Get("size_level"),
            ["has_zfg"] = zfg is not null,
            ["has_scrape"] = tracker is not null,
            ["rows"] = rows,
        };
    }

    public async Task<List<Dictionary<string, object?>>> BuildAuditBlocksAsync()
    {
        List<Row> mopDataRows, zfgRows;
        await using (var conn = await db.OpenAsync())
        {
            mopDataRows = await Db.QueryRowsAsync(conn, "SELECT * FROM dbo.mop_data");
            zfgRows = await Db.QueryRowsAsync(conn, "SELECT * FROM dbo.latest_zfg");
        }
        var trackerRows = await dashboard.GetLatestReportRowsAsync();

        var zfgBySku = new Dictionary<string, Row>(StringComparer.Ordinal);
        foreach (var z in zfgRows)
        {
            var key = BaseSkuFromZfg(z.Str("sku"));
            if (key is not null) zfgBySku[key] = z;
        }

        var trackerByCode = new Dictionary<string, Row>(StringComparer.Ordinal);
        Row? trackerNullCode = null;
        foreach (var t in trackerRows)
        {
            var code = t.Str("code");
            if (code is null) trackerNullCode = t;
            else trackerByCode[code] = t;
        }

        // Group listings by sku_code, keeping first-seen order (a null sku_code is its own group).
        var groups = new List<(string? Sku, List<Row> Listings)>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        int? nullIndex = null;
        foreach (var m in mopDataRows)
        {
            var sku = m.Str("sku_code");
            if (sku is null)
            {
                nullIndex ??= AddGroup(groups, null);
                groups[nullIndex.Value].Listings.Add(m);
            }
            else
            {
                if (!index.TryGetValue(sku, out var i)) index[sku] = i = AddGroup(groups, sku);
                groups[i].Listings.Add(m);
            }
        }

        var blocks = new List<Dictionary<string, object?>>();
        foreach (var (sku, listings) in groups)
        {
            var zfg = sku is not null && zfgBySku.TryGetValue(sku, out var z) ? z : null;
            foreach (var listing in listings)
            {
                var code = listing.Str("code");
                var tracker = code is null ? trackerNullCode : trackerByCode.GetValueOrDefault(code);
                blocks.Add(MakeAuditBlock(sku, zfg, listing, tracker));
            }
        }
        return blocks;
    }

    private static int AddGroup(List<(string?, List<Row>)> groups, string? sku)
    {
        groups.Add((sku, []));
        return groups.Count - 1;
    }

    private static IEnumerable<Dictionary<string, object?>> BlockRows(Dictionary<string, object?> b) =>
        (List<Dictionary<string, object?>>)b["rows"]!;

    private static bool IsNotOk(Dictionary<string, object?> r) => (string?)r["remark"] == "NOT_OK";

    public static Dictionary<string, object> SummarizeAuditBlocks(List<Dictionary<string, object?>> blocks)
    {
        var okBySku = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var b in blocks)
        {
            var sku = (string?)b["sku"] ?? "\0null";
            var hasNotOk = BlockRows(b).Any(IsNotOk);
            okBySku[sku] = okBySku.GetValueOrDefault(sku, true) && !hasNotOk;
        }
        return new Dictionary<string, object>
        {
            ["totalBlocks"] = blocks.Count,
            ["notOkFields"] = blocks.Sum(b => BlockRows(b).Count(IsNotOk)),
            ["fullOkSkus"] = okBySku.Values.Count(ok => ok),
            ["missingZfg"] = blocks.Count(b => !(bool)b["has_zfg"]!),
        };
    }

    public static List<Dictionary<string, object>> BuildAuditPortalSummary(List<Dictionary<string, object?>> blocks)
    {
        var buckets = new Dictionary<string, (int Audited, int Fails)>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var b in blocks)
        {
            var portal = b["portal"] is string p && p.Length > 0 ? p : "Unknown";
            if (!buckets.ContainsKey(portal)) { buckets[portal] = (0, 0); order.Add(portal); }
            var (audited, fails) = buckets[portal];
            buckets[portal] = (audited + 1, fails + (BlockRows(b).Any(IsNotOk) ? 1 : 0));
        }
        return order
            .Select(p =>
            {
                var (audited, fails) = buckets[p];
                var pass = audited - fails;
                return new Dictionary<string, object>
                {
                    ["portal"] = p, ["audited"] = audited, ["fails"] = fails, ["pass"] = pass,
                    ["passPct"] = audited > 0 ? Py.Round((double)pass / audited * 100) : 0,
                };
            })
            .OrderByDescending(x => (int)x["audited"])
            .ToList();
    }

    public static List<Dictionary<string, object>> BuildAuditFieldSummary(List<Dictionary<string, object?>> blocks)
    {
        var total = blocks.Count == 0 ? 1 : blocks.Count;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var r in blocks.SelectMany(BlockRows).Where(IsNotOk))
        {
            var field = (string)r["field"]!;
            if (!counts.ContainsKey(field)) { counts[field] = 0; order.Add(field); }
            counts[field]++;
        }
        return order
            .Select(f => new Dictionary<string, object> { ["field"] = f, ["fails"] = counts[f], ["pct"] = Py.Round((double)counts[f] / total * 100) })
            .OrderByDescending(x => (int)x["fails"])
            .ToList();
    }

    public static List<Dictionary<string, object?>> BuildAuditTopSkus(List<Dictionary<string, object?>> blocks, int limit = 10)
    {
        var bySku = new Dictionary<string, (string? Sku, object? Artical, int Fails, SortedSet<string> Portals)>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var b in blocks)
        {
            var fails = BlockRows(b).Count(IsNotOk);
            if (fails <= 0) continue;
            var sku = (string?)b["sku"];
            var key = sku ?? "\0null";
            if (!bySku.TryGetValue(key, out var e))
            {
                e = (sku, b["artical"], 0, new SortedSet<string>(StringComparer.Ordinal));
                order.Add(key);
            }
            e.Fails += fails;
            if (b["portal"] is string p && p.Length > 0) e.Portals.Add(p);
            bySku[key] = e;
        }
        return order
            .Select(k => bySku[k])
            .Select(e => new Dictionary<string, object?> { ["sku"] = e.Sku, ["artical"] = e.Artical, ["fails"] = e.Fails, ["portals"] = string.Join(", ", e.Portals) })
            .OrderByDescending(x => (int)x["fails"]!)
            .Take(limit)
            .ToList();
    }

    public static List<IDictionary<string, object?>> BuildAuditReportRows(List<Dictionary<string, object?>> blocks)
    {
        var rows = new List<IDictionary<string, object?>>();
        foreach (var b in blocks)
            foreach (var r in BlockRows(b))
                rows.Add(new Dictionary<string, object?>
                {
                    ["SKU"] = b["sku"],
                    ["Article"] = b["artical"],
                    ["Brand"] = b["brand"],
                    ["Portal"] = b["portal"],
                    ["Code Type"] = b["code_type"],
                    ["Code"] = b["code"],
                    ["Dist_Mat"] = b["dist_mat"],
                    ["SAP Indicator"] = b["sap_indicator"],
                    ["Size Level"] = b["size_level"],
                    ["Field"] = r["field"],
                    ["Target"] = r["target"],
                    ["Actual"] = r["actual"],
                    ["Remark"] = r["remark"],
                    ["Note"] = r["note"],
                });
        return rows;
    }

    [GeneratedRegex("in stock", RegexOptions.IgnoreCase)]
    private static partial Regex InStock();
}
