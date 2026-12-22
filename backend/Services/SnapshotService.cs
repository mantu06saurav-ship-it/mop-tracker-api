using MopTracker.Api.Infrastructure;

namespace MopTracker.Api.Services;

/// <summary>Mutex shared by the per-minute scheduler tick and POST /api/email-settings/send-now,
/// so the daily snapshot is never sent twice at once.</summary>
public static class EmailState
{
    private static int _sending;
    public static bool TryAcquire() => Interlocked.CompareExchange(ref _sending, 1, 0) == 0;
    public static void Release() => Interlocked.Exchange(ref _sending, 0);
    public static bool IsSending => Volatile.Read(ref _sending) == 1;
}

/// <summary>Assembles and sends the daily combined MOP + Audit snapshot email.</summary>
public sealed class SnapshotService(Db db, DashboardService dashboard, AuditService audit, EmailService email)
{
    private async Task<Dictionary<string, string?>> GetZfgArticleMapAsync()
    {
        var rows = await db.QueryRowsAsync("SELECT sku, artical FROM dbo.latest_zfg");
        var map = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var r in rows)
            if (!string.IsNullOrEmpty(r.Str("sku"))) map[r.Str("sku")!] = r.Str("artical");
        return map;
    }

    public Task<List<Row>> GetSellerMappingRowsAsync() => db.QueryRowsAsync("SELECT * FROM dbo.seller_mapping");

    /// <summary>Drops rows whose matched seller mapping has email_active = false; unmapped
    /// sellers stay in.</summary>
    public static List<Row> FilterRowsByEmailActive(IEnumerable<Row> rows, IReadOnlyList<Row> mappingRows) =>
        rows.Where(r =>
        {
            var mapping = PenaltyService.FindSellerMapping(mappingRows, r.Str("seller"), PenaltyService.MatchPenaltyPortalKey(r.Str("portal")));
            return mapping is null || mapping.Get("email_active") is not (false or 0);
        }).ToList();

    public async Task<Dictionary<string, object?>> DeliverDailySnapshotEmailAsync(IReadOnlyList<string> to, IReadOnlyList<string> cc)
    {
        var allRows = await dashboard.GetLatestReportRowsAsync();
        var auditBlocks = await audit.BuildAuditBlocksAsync();
        var articleMap = await GetZfgArticleMapAsync();
        var mappingRows = await GetSellerMappingRowsAsync();

        var belowRows = FilterRowsByEmailActive(allRows, mappingRows)
            .Where(r => r.Str("price_status") == "BELOW_MOP")
            .Select(r => new Row(r))
            .ToList();
        foreach (var r in belowRows)
        {
            var sku = (r.Get("sku") is { } s ? Py.Str(s) : "").Trim();
            r["article"] = sku.Length > 0 ? articleMap.GetValueOrDefault(sku.PadLeft(15, '0')) : null;
        }

        var mopSummary = DashboardService.BuildSummary(allRows);
        var auditSummary = AuditService.SummarizeAuditBlocks(auditBlocks);
        var penaltyRows = PenaltyService.BuildPenaltyReportRows(belowRows, mappingRows);
        var html = EmailService.BuildDailySnapshotHtml(
            mopSummary, belowRows, penaltyRows, auditSummary,
            AuditService.BuildAuditPortalSummary(auditBlocks),
            AuditService.BuildAuditFieldSummary(auditBlocks),
            AuditService.BuildAuditTopSkus(auditBlocks));

        IDictionary<string, object?>[] empty = [new Dictionary<string, object?>()];
        var auditReportRows = AuditService.BuildAuditReportRows(auditBlocks);
        var xlsx = ExcelService.BuildXlsx(
            ("Below MOP", belowRows.Count > 0 ? belowRows : empty),
            ("Audit Report", auditReportRows.Count > 0 ? auditReportRows : empty),
            ("Penalty Report", penaltyRows.Count > 0 ? penaltyRows : empty));

        var subject = $"MOP Tracker — Daily Snapshot ({belowRows.Count} Below MOP, {auditSummary["notOkFields"]} Audit Mismatches)";
        var receipt = await email.SendEmailAsync(to, subject, html, cc, [($"mop_audit_snapshot_{Ist.FileStamp}.xlsx", xlsx)]);
        await email.SaveEmailDeliveryAsync(receipt);
        return receipt;
    }

    public static string EmailScheduleStatus(Row settingsRow, string today, bool busy)
    {
        if (busy) return "A snapshot email is currently being sent.";
        if (settingsRow.Str("mode") != "auto") return "Manual mode — use 'Send Now' to deliver a snapshot.";
        if (settingsRow.Get("enabled") is not true) return "Automatic sending is disabled.";
        if (string.IsNullOrWhiteSpace(settingsRow.Str("to_emails"))) return "No recipients configured.";
        if (settingsRow.Str("last_sent_date") == today) return $"Already sent today at {Py.Str(settingsRow.Get("last_sent_at"))}.";
        return $"Pending — scheduled to send at {Py.Str(settingsRow.Get("send_time"))}.";
    }

    public static List<string> SplitEmails(string? value) =>
        (value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
}

/// <summary>Per-minute check that sends the daily snapshot email once send_time (IST) has passed
/// for the day. (Scraping is the separate scraper/ app run by Windows Task Scheduler.)</summary>
public sealed class EmailScheduler(IServiceProvider services, ILogger<EmailScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try { await TickAsync(); }
            catch (Exception ex) { logger.LogError(ex, "Daily snapshot email check failed"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task TickAsync()
    {
        if (EmailState.IsSending) return;
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Db>();
        var row = await db.QueryRowAsync("SELECT * FROM dbo.email_settings WHERE id = 1");
        if (row is null || row.Str("mode") != "auto" || row.Get("enabled") is not true) return;

        var now = Ist.Now;
        var today = now.ToString("yyyy-MM-dd");
        if (row.Str("last_sent_date") == today) return;
        // ">=" (not "==") so a missed tick still sends.
        if (string.CompareOrdinal(now.ToString("HH:mm"), row.Str("send_time") ?? "09:00") < 0) return;

        if (!EmailState.TryAcquire()) return;
        try
        {
            var to = SnapshotService.SplitEmails(row.Str("to_emails"));
            if (to.Count == 0) return;
            var cc = SnapshotService.SplitEmails(row.Str("cc_emails"));
            var snapshot = scope.ServiceProvider.GetRequiredService<SnapshotService>();
            await snapshot.DeliverDailySnapshotEmailAsync(to, cc);
            await db.ExecuteAsync("UPDATE dbo.email_settings SET last_sent_date = @d, last_sent_at = GETDATE() WHERE id = 1", new { d = today });
            logger.LogInformation("Daily snapshot email sent.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Daily snapshot email failed");
        }
        finally
        {
            EmailState.Release();
        }
    }
}
