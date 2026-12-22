using MopTracker.Api.Infrastructure;

namespace MopTracker.Api.Services;

public sealed class DashboardService(Db db, ILogger<DashboardService> logger)
{
    private const string LatestReportSql = """
        SELECT * FROM (
            SELECT *, ROW_NUMBER() OVER (PARTITION BY code ORDER BY scraped_at DESC) AS rn
            FROM dbo.mop_tracker
        ) t WHERE rn = 1
        ORDER BY scraped_at DESC
        """;

    /// <summary>Latest scrape ever, per code — not scoped to a single batch.</summary>
    public async Task<List<Row>> GetLatestReportRowsAsync()
    {
        var rows = await db.QueryRowsAsync(LatestReportSql);
        foreach (var r in rows) r.Remove("rn");
        return rows;
    }

    public static Dictionary<string, object> BuildSummary(IReadOnlyCollection<Row> rows)
    {
        var total = rows.Count;
        var below = rows.Count(r => r.Str("price_status") == "BELOW_MOP");
        var atMop = rows.Count(r => r.Str("price_status") == "AT_MOP");
        var above = rows.Count(r => r.Str("price_status") == "ABOVE_MOP");
        object compliance = total > 0 ? Py.Round((double)(atMop + above) / total * 1000) / 10.0 : 0;
        return new Dictionary<string, object>
        {
            ["total"] = total,
            ["below_mop"] = below,
            ["at_mop"] = atMop,
            ["above_mop"] = above,
            ["unknown"] = total - below - atMop - above,
            ["compliance_pct"] = compliance,
        };
    }

    public async Task<object> GetDashboardAsync()
    {
        try
        {
            var rows = await GetLatestReportRowsAsync();
            return new { summary = BuildSummary(rows), rows };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Dashboard query failed");
            return new
            {
                summary = new { total = 0, below_mop = 0, at_mop = 0, above_mop = 0, unknown = 0, compliance_pct = 0 },
                rows = Array.Empty<Row>(),
            };
        }
    }

    public async Task<List<Row>> GetBatchesAsync()
    {
        try
        {
            return await db.QueryRowsAsync("""
                SELECT batch_id, COUNT(*) AS total,
                       SUM(CASE WHEN price_status='BELOW_MOP' THEN 1 ELSE 0 END) AS below_mop,
                       MIN(scraped_at) AS scraped_at
                FROM dbo.mop_tracker GROUP BY batch_id ORDER BY MIN(scraped_at) DESC
                """);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Batches query failed");
            return [];
        }
    }

    public async Task<List<Row>> GetTrendsAsync()
    {
        try
        {
            var rows = await db.QueryRowsAsync("""
                SELECT batch_id, COUNT(*) AS total,
                       SUM(CASE WHEN price_status='BELOW_MOP' THEN 1 ELSE 0 END) AS below_mop,
                       SUM(CASE WHEN price_status='AT_MOP' THEN 1 ELSE 0 END) AS at_mop,
                       SUM(CASE WHEN price_status='ABOVE_MOP' THEN 1 ELSE 0 END) AS above_mop,
                       SUM(CASE WHEN price_status IS NULL OR price_status='UNKNOWN' THEN 1 ELSE 0 END) AS unknown,
                       MIN(scraped_at) AS scraped_at
                FROM dbo.mop_tracker GROUP BY batch_id ORDER BY MIN(scraped_at) ASC
                """);
            foreach (var r in rows)
            {
                var total = r.Num("total") is double t && t > 0 ? t : 1;
                r["compliance_pct"] = Py.Round(((r.Num("at_mop") ?? 0) + (r.Num("above_mop") ?? 0)) / total * 1000) / 10.0;
            }
            return rows.Count > 20 ? rows[^20..] : rows;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Trends query failed");
            return [];
        }
    }

    public async Task<List<Dictionary<string, object>>> GetPortalBreakdownAsync()
    {
        List<Row> rows;
        try { rows = await GetLatestReportRowsAsync(); }
        catch (Exception ex)
        {
            logger.LogError(ex, "Portal breakdown query failed");
            return [];
        }
        var buckets = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var r in rows)
        {
            var portal = string.IsNullOrEmpty(r.Str("portal")) ? "Unknown" : r.Str("portal")!;
            if (!buckets.TryGetValue(portal, out var b))
            {
                b = new Dictionary<string, object>
                {
                    ["portal"] = portal, ["total"] = 0, ["below_mop"] = 0, ["at_mop"] = 0, ["above_mop"] = 0, ["unknown"] = 0,
                };
                buckets[portal] = b;
                order.Add(portal);
            }
            b["total"] = (int)b["total"] + 1;
            var key = r.Str("price_status") switch
            {
                "BELOW_MOP" => "below_mop",
                "AT_MOP" => "at_mop",
                "ABOVE_MOP" => "above_mop",
                _ => "unknown",
            };
            b[key] = (int)b[key] + 1;
        }
        return order.Select(p => buckets[p]).ToList();
    }

    public async Task<object> GetComplianceDailyAsync(int days)
    {
        days = Math.Clamp(days, 1, 90);
        try
        {
            var rows = await db.QueryRowsAsync("""
                SELECT * FROM (
                    SELECT *, CAST(scraped_at AS DATE) AS snapshot_date_raw,
                           ROW_NUMBER() OVER (
                               PARTITION BY code, CAST(scraped_at AS DATE)
                               ORDER BY scraped_at DESC
                           ) AS rn
                    FROM dbo.mop_tracker
                    WHERE scraped_at >= DATEADD(DAY, -@days, CAST(GETDATE() AS DATE))
                ) t WHERE rn = 1
                ORDER BY snapshot_date_raw ASC
                """, new { days });
            foreach (var r in rows)
            {
                r.Remove("rn");
                var sd = r.Get("snapshot_date_raw");
                r.Remove("snapshot_date_raw");
                r["snapshot_date"] = sd is DateTime d ? d.ToString("yyyy-MM-dd") : sd is DateOnly o ? o.ToString("yyyy-MM-dd") : null;
            }
            return new { rows, days };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Compliance-daily query failed");
            return new { rows = Array.Empty<Row>(), days };
        }
    }
}
