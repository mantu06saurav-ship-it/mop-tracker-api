using System.Text.RegularExpressions;
using MopTracker.Api.Infrastructure;
using MopTracker.Api.Services;

namespace MopTracker.Api.Endpoints;

public sealed record EmailSettingsRequest(string? mode, List<string>? toEmails, List<string>? ccEmails, string? sendTime, bool? enabled);
public sealed record SendBelowMopReportRequest(string? to);

/// <summary>Dashboard, reports, audit, public catalog and email.</summary>
public static partial class ReportEndpoints
{
    private const string XlsxType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private static readonly (string Key, string Label)[] ReportColumnMap =
    [
        ("id", "ID"), ("batch_id", "Batch ID"), ("portal", "Portal"), ("code_type", "Code Type"), ("code", "Code"),
        ("sku", "SKU"), ("mop", "MOP"), ("title", "Title"), ("price_scraped", "Scraped Price"), ("mrp", "MRP"),
        ("rating", "Rating"), ("reviews", "Reviews"), ("seller", "Seller"), ("product_url", "Product URL"),
        ("inventory_status", "Inventory Status"), ("scrap_status", "Scrape Status"), ("price_status", "Price Status"),
        ("scraped_at", "Scraped At"),
    ];

    private static readonly string[] PublicFields =
        ["portal", "title", "price_scraped", "mrp", "rating", "reviews", "seller", "product_url", "image_url", "inventory_status"];

    /// <summary>Same Content-Disposition format the frontend parses (filename="...").</summary>
    private sealed class XlsxResult(byte[] content, string fileName) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            context.Response.ContentType = XlsxType;
            context.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
            context.Response.ContentLength = content.Length;
            await context.Response.Body.WriteAsync(content);
        }
    }

    private static IResult Xlsx(byte[] content, string fileName) => new XlsxResult(content, fileName);

    private static Dictionary<string, object?> Metric(string metric, object? value) => new() { ["Metric"] = metric, ["Value"] = value };

    public static void Map(RouteGroupBuilder api)
    {
        // ------------------------------------------------------------------ dashboard / reports
        api.MapGet("/dashboard", async (DashboardService d) => Results.Json(await d.GetDashboardAsync(), Json.Options));
        api.MapGet("/batches", async (DashboardService d) => Results.Json(await d.GetBatchesAsync(), Json.Options));
        api.MapGet("/api/trends", async (DashboardService d) => Results.Json(new { batches = await d.GetTrendsAsync() }, Json.Options));
        api.MapGet("/api/portal-breakdown", async (DashboardService d) => Results.Json(await d.GetPortalBreakdownAsync(), Json.Options));

        api.MapGet("/api/compliance-daily", async (HttpRequest req, DashboardService d) =>
        {
            var days = QueryInt(req, "days", 14, 1, 90);
            return Results.Json(await d.GetComplianceDailyAsync(days), Json.Options);
        });

        api.MapGet("/report/download", async (DashboardService d) =>
        {
            var rows = await d.GetLatestReportRowsAsync();
            var s = DashboardService.BuildSummary(rows);
            var summaryRows = new IDictionary<string, object?>[]
            {
                Metric("Total SKUs", s["total"]),
                Metric("Below MOP", s["below_mop"]),
                Metric("At MOP", s["at_mop"]),
                Metric("Above MOP", s["above_mop"]),
                Metric("Unknown", s["unknown"]),
                Metric("Compliance %", s["compliance_pct"]),
                Metric("Generated At", Ist.Display(Ist.Now)),
            };
            var reportRows = rows.Select(r =>
            {
                IDictionary<string, object?> renamed = new Dictionary<string, object?>();
                foreach (var (key, label) in ReportColumnMap)
                    if (r.ContainsKey(key)) renamed[label] = r[key];
                return renamed;
            }).ToList();
            var xlsx = ExcelService.BuildXlsx(("Summary", summaryRows), ("Report", reportRows));
            return Xlsx(xlsx, $"mop_tracker_report_{Ist.FileStamp}.xlsx");
        });

        // ------------------------------------------------------------------ audit
        api.MapGet("/api/audit-report", async (AuditService audit) =>
            Results.Json(new { blocks = await audit.BuildAuditBlocksAsync(), generated_at = Ist.Iso }, Json.Options));

        api.MapGet("/api/audit-report/download", async (AuditService audit) =>
        {
            var blocks = await audit.BuildAuditBlocksAsync();
            var summary = AuditService.SummarizeAuditBlocks(blocks);
            var summaryRows = new IDictionary<string, object?>[]
            {
                Metric("Total Listings", blocks.Count),
                Metric("Total SKUs", blocks.Select(b => b["sku"] as string ?? "\0null").Distinct().Count()),
                Metric("Missing ZFG Data", summary["missingZfg"]),
                Metric("Field Checks (NOT_OK)", summary["notOkFields"]),
                Metric("Generated At", Ist.Display(Ist.Now)),
            };
            var xlsx = ExcelService.BuildXlsx(("Summary", summaryRows), ("Audit Report", AuditService.BuildAuditReportRows(blocks)));
            return Xlsx(xlsx, $"audit_report_{Ist.FileStamp}.xlsx");
        });

        // ------------------------------------------------------------------ public catalog
        api.MapGet("/api/products/public", async (HttpRequest req, DashboardService d) =>
        {
            var limit = QueryInt(req, "limit", 20, 1, 2000);
            var page = QueryInt(req, "page", 1, 1, int.MaxValue);
            var rows = (await d.GetLatestReportRowsAsync())
                .Where(r => r.Str("scrap_status") == "SUCCESS" && !string.IsNullOrEmpty(r.Str("title")) && r.Get("price_scraped") is not null)
                .ToList();
            var totalPages = Math.Max(1, (rows.Count + limit - 1) / limit);
            page = Math.Min(page, totalPages);
            var products = rows.Skip((page - 1) * limit).Take(limit)
                .Select(r => PublicFields.ToDictionary(f => f, f => r.Get(f)))
                .ToList();
            return Results.Json(new { count = rows.Count, page, limit, total_pages = totalPages, products }, Json.Options);
        });

        // ------------------------------------------------------------------ email
        api.MapGet("/api/email-settings", async (HttpContext ctx, Db db, AuthService auth) =>
        {
            await auth.RequireAdminAsync(ctx);
            var row = await db.QueryRowAsync("SELECT * FROM dbo.email_settings WHERE id = 1") ?? new Row();
            return Results.Json(new
            {
                settings = row,
                schedule_status = SnapshotService.EmailScheduleStatus(row, Ist.Today, EmailState.IsSending),
                timezone = "Asia/Kolkata",
            }, Json.Options);
        });

        api.MapPut("/api/email-settings", async (HttpContext ctx, EmailSettingsRequest body, Db db, AuthService auth) =>
        {
            var admin = await auth.RequireAdminAsync(ctx);
            new Validator().Required("mode", body.mode).Required("sendTime", body.sendTime)
                .Check(body.enabled is not null, "enabled", "Field required").ThrowIfInvalid();
            var to = body.toEmails ?? [];
            var cc = body.ccEmails ?? [];
            if (body.mode is not ("auto" or "manual")) throw new ApiException(400, "mode must be 'auto' or 'manual'");
            if (!SendTimeRe().IsMatch(body.sendTime!)) throw new ApiException(400, "sendTime must be in HH:MM 24h format");
            if (body.mode == "auto" && body.enabled == true && to.Count == 0)
                throw new ApiException(400, "At least one recipient is required to enable automatic sending");

            await db.ExecuteAsync("""
                UPDATE dbo.email_settings SET
                    mode = @mode, to_emails = @to_emails, cc_emails = @cc_emails,
                    send_time = @send_time, enabled = @enabled, updated_by = @updated_by, updated_at = GETDATE()
                WHERE id = 1
                """, new
            {
                mode = body.mode,
                to_emails = string.Join(", ", to),
                cc_emails = string.Join(", ", cc),
                send_time = body.sendTime,
                enabled = body.enabled,
                updated_by = admin.Email,
            });
            return Results.Json(new { settings = await db.QueryRowAsync("SELECT * FROM dbo.email_settings WHERE id = 1") }, Json.Options);
        });

        api.MapPost("/api/email-settings/send-now", async (HttpContext ctx, Db db, AuthService auth, SnapshotService snapshot) =>
        {
            await auth.RequireAdminAsync(ctx);
            if (!EmailState.TryAcquire()) throw new ApiException(409, "A snapshot email is already being sent");
            try
            {
                var row = await db.QueryRowAsync("SELECT * FROM dbo.email_settings WHERE id = 1") ?? new Row();
                var to = SnapshotService.SplitEmails(row.Str("to_emails"));
                var cc = SnapshotService.SplitEmails(row.Str("cc_emails"));
                if (to.Count == 0) throw new ApiException(400, "No recipients configured");

                var receipt = await snapshot.DeliverDailySnapshotEmailAsync(to, cc);
                await db.ExecuteAsync("UPDATE dbo.email_settings SET last_sent_date = @d, last_sent_at = GETDATE() WHERE id = 1", new { d = Ist.Today });
                return Results.Json(new { sent = receipt["status"] is "accepted" or "partial", receipt }, Json.Options);
            }
            finally
            {
                EmailState.Release();
            }
        });

        api.MapPost("/send-below-mop-report", async (SendBelowMopReportRequest body, DashboardService d, EmailService email) =>
        {
            new Validator().Email("to", body.to).ThrowIfInvalid();
            var to = EmailAddress.Normalize(body.to!);
            var rows = (await d.GetLatestReportRowsAsync()).Where(r => r.Str("price_status") == "BELOW_MOP").ToList();
            var html = EmailService.BuildBelowMopHtml(rows);
            var attachments = new List<(string, byte[])>();
            if (rows.Count > 0) attachments.Add(($"below_mop_{Ist.FileStamp}.xlsx", ExcelService.BuildXlsx(("Below MOP", rows))));

            var receipt = await email.SendEmailAsync([to], $"MOP Tracker — {rows.Count} SKU(s) Below MOP", html, attachments: attachments);
            await email.SaveEmailDeliveryAsync(receipt);
            return Results.Json(new { sent = receipt["status"] is "accepted" or "partial", to, below_mop_count = rows.Count }, Json.Options);
        });
    }

    /// <summary>An integer query parameter with bounds; out of range or malformed → 422, like FastAPI.</summary>
    private static int QueryInt(HttpRequest req, string name, int fallback, int min, int max)
    {
        var raw = req.Query[name].ToString();
        if (string.IsNullOrEmpty(raw)) return fallback;
        if (!int.TryParse(raw, out var value))
            throw new ValidationException([(name, "Input should be a valid integer, unable to parse string as an integer")]);
        if (value < min) throw new ValidationException([(name, $"Input should be greater than or equal to {min}")]);
        if (value > max) throw new ValidationException([(name, $"Input should be less than or equal to {max}")]);
        return value;
    }

    [GeneratedRegex("^([01]\\d|2[0-3]):[0-5]\\d$")]
    private static partial Regex SendTimeRe();
}
