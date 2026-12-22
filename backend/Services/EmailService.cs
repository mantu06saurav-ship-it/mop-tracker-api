using System.Text;
using System.Text.Json;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using MopTracker.Api.Infrastructure;

namespace MopTracker.Api.Services;

/// <summary>SMTP sending and the HTML report builders. Amounts use Indian digit grouping
/// (₹1,23,456).</summary>
public sealed class EmailService(AppSettings settings, Db db, ILogger<EmailService> logger)
{
    public static string Esc(object? v) =>
        v is null ? "" : Py.Str(v).Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    public static string IndianNumberFormat(object? value)
    {
        var d = value switch
        {
            null => 0d,
            double x => x,
            float x => x,
            decimal x => (double)x,
            long x => x,
            int x => x,
            _ => 0d,
        };
        var n = Py.Round(d);
        var neg = n < 0;
        var s = Math.Abs(n).ToString();
        if (s.Length <= 3) return (neg ? "-" : "") + s;
        var last3 = s[^3..];
        var rest = s[..^3];
        var parts = new List<string>();
        while (rest.Length > 2)
        {
            parts.Insert(0, rest[^2..]);
            rest = rest[..^2];
        }
        if (rest.Length > 0) parts.Insert(0, rest);
        return (neg ? "-" : "") + string.Join(",", parts) + "," + last3;
    }

    public static string FmtInr(object? n) => $"₹{IndianNumberFormat(n)}";

    /// <summary>Sends one email. Returns a delivery receipt
    /// {status: accepted|partial|failed, accepted, rejected, attemptedAt} (or error on failure).</summary>
    public async Task<Dictionary<string, object?>> SendEmailAsync(
        IReadOnlyList<string> to, string subject, string html,
        IReadOnlyList<string>? cc = null, IReadOnlyList<(string FileName, byte[] Content)>? attachments = null)
    {
        var attemptedAt = Ist.Iso;
        var smtp = settings.Smtp;
        try
        {
            var message = new MimeMessage();
            message.From.Add(new MailboxAddress(smtp.FromName, smtp.User));
            foreach (var t in to) message.To.Add(MailboxAddress.Parse(t));
            foreach (var c in cc ?? []) message.Cc.Add(MailboxAddress.Parse(c));
            message.Subject = subject;
            var body = new BodyBuilder { HtmlBody = html };
            foreach (var (name, content) in attachments ?? [])
                body.Attachments.Add(name, content, ContentType.Parse("application/octet-stream"));
            message.Body = body.ToMessageBody();

            var all = to.Concat(cc ?? []).ToList();
            using var client = new SmtpClient();
            client.Timeout = 120_000;
            var socketOptions = smtp.Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
            await client.ConnectAsync(smtp.Host, smtp.Port, socketOptions);
            await client.AuthenticateAsync(smtp.User, smtp.Password);
            var request = new RecordingSendRequest(message);
            try
            {
                await client.SendAsync(request, CancellationToken.None);
            }
            catch (SmtpCommandException) when (request.Rejected.Count >= all.Count)
            {
                throw new InvalidOperationException("SMTP rejected all recipients");
            }
            await client.DisconnectAsync(true);

            var rejected = request.Rejected.ToList();
            var accepted = all.Where(a => !rejected.Contains(a, StringComparer.OrdinalIgnoreCase)).ToList();
            if (accepted.Count == 0) throw new InvalidOperationException("SMTP rejected all recipients");
            return new Dictionary<string, object?>
            {
                ["status"] = rejected.Count > 0 ? "partial" : "accepted",
                ["accepted"] = accepted,
                ["rejected"] = rejected,
                ["attemptedAt"] = attemptedAt,
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Email send failed");
            return new Dictionary<string, object?> { ["status"] = "failed", ["error"] = ex.Message, ["attemptedAt"] = attemptedAt };
        }
    }

    /// <summary>Records rejected recipients instead of aborting the whole send.</summary>
    private sealed class RecordingSendRequest(MimeMessage message) : SmtpSendRequest(message)
    {
        public List<string> Rejected { get; } = [];

        public override void OnRecipientNotAccepted(MailboxAddress recipient, SmtpResponse response) =>
            Rejected.Add(recipient.Address);
    }

    public Task SaveEmailDeliveryAsync(Dictionary<string, object?> receipt) =>
        db.ExecuteAsync("UPDATE dbo.email_settings SET last_delivery = @receipt WHERE id = 1",
            new { receipt = JsonSerializer.Serialize(receipt, Json.Options) });

    // ------------------------------------------------------------------ Below-MOP ad-hoc report

    private const string Td = "<td style='padding:6px;border:1px solid #ddd;'>";

    public static string BuildBelowMopHtml(IEnumerable<Row> rows)
    {
        var body = new StringBuilder();
        foreach (var r in rows)
        {
            body.Append("<tr>")
                .Append(Td).Append(Esc(r.Get("portal"))).Append("</td>")
                .Append(Td).Append(Esc(r.Get("code"))).Append("</td>")
                .Append(Td).Append(Esc(r.Get("sku"))).Append("</td>")
                .Append(Td).Append(Esc(r.Get("mop"))).Append("</td>")
                .Append(Td).Append(Esc(r.Get("price_scraped"))).Append("</td>")
                .Append(Td).Append(Esc(r.Get("title"))).Append("</td>")
                .Append(Td).Append(Esc(r.Get("seller"))).Append("</td>")
                .Append(Td).Append("<a href='").Append(Esc(r.Get("product_url"))).Append("'>").Append(Esc(r.Get("product_url"))).Append("</a></td>")
                .Append("</tr>");
        }
        var headers = string.Concat(new[] { "Portal", "Code", "SKU", "MOP", "Scraped Price", "Title", "Seller", "Product URL" }
            .Select(h => $"<th style='padding:6px;border:1px solid #ddd;background:#1d4ed8;color:#fff;'>{h}</th>"));
        return "<div style='font-family:Arial,sans-serif;font-size:13px;color:#1f2937;'>"
               + "<h2 style='color:#1d4ed8;'>MOP Tracker — Below MOP Report</h2>"
               + $"<table style='border-collapse:collapse;width:100%;'><thead><tr>{headers}</tr></thead>"
               + $"<tbody>{body}</tbody></table>"
               + $"<p style='color:#6b7280;margin-top:12px;'>Generated at {Ist.Display(Ist.Now)}</p>"
               + "</div>";
    }

    // ------------------------------------------------------------------ Daily combined snapshot

    private static string StatCard(string label, object? value, string color) =>
        $"<td style='padding:12px;border-top:3px solid {color};background:#f9fafb;text-align:center;'>"
        + $"<div style='font-size:20px;font-weight:bold;color:#111827;'>{Esc(value)}</div>"
        + $"<div style='font-size:11px;color:#6b7280;margin-top:4px;'>{Esc(label)}</div></td>";

    private static string Th(string h, string bg = "#0f172a") =>
        $"<th style='padding:6px;border:1px solid #ddd;background:{bg};color:#fff;'>{h}</th>";

    public static string BuildPenaltyTableHtml(List<Dictionary<string, object?>> rows)
    {
        if (rows.Count == 0)
            return "<p style='color:#16a34a;font-weight:bold;'>🎉 No penalty-eligible below-MOP breaches today.</p>";

        var headers = string.Concat(new[]
        {
            "Portal", "Vertical Head", "KAM", "Seller", "MOP Value", "Portal Value", "Var.", "Var%",
            "Breached", "Penalty Rate", "Penalty Amt", "VH Penalty", "KAM Penalty",
        }.Select(h => Th(h)));

        string[] totalKeys = ["mopValue", "portalValue", "variance", "breachedCount", "penaltyAmount", "vhPenaltyAmount", "kamPenaltyAmount"];
        var totals = totalKeys.ToDictionary(k => k, _ => 0L);
        var body = new StringBuilder();
        foreach (var r in rows)
        {
            foreach (var k in totalKeys) totals[k] += Convert.ToInt64(r[k] ?? 0);
            body.Append("<tr>")
                .Append(Td).Append(Esc(r["portalLabel"])).Append("</td>")
                .Append(Td).Append(Esc(r["verticalHead"])).Append("</td>")
                .Append(Td).Append(Esc(r["kam"])).Append("</td>")
                .Append(Td).Append(Esc(r["seller"])).Append("</td>")
                .Append(Td).Append(FmtInr(r["mopValue"])).Append("</td>")
                .Append(Td).Append(FmtInr(r["portalValue"])).Append("</td>")
                .Append(Td).Append(FmtInr(r["variance"])).Append("</td>")
                .Append(Td).Append(r["variancePct"]).Append("%</td>")
                .Append(Td).Append(r["breachedCount"]).Append("</td>")
                .Append(Td).Append(FmtInr(r["penaltyRate"])).Append("</td>")
                .Append(Td).Append(FmtInr(r["penaltyAmount"])).Append("</td>")
                .Append(Td).Append(FmtInr(r["vhPenaltyAmount"])).Append("</td>")
                .Append(Td).Append(FmtInr(r["kamPenaltyAmount"])).Append("</td>")
                .Append("</tr>");
        }

        var grand = "<tr style='font-weight:bold;background:#f3f4f6;'>"
                    + "<td colspan='4' style='padding:6px;border:1px solid #ddd;'>Grand Total</td>"
                    + $"{Td}{FmtInr(totals["mopValue"])}</td>"
                    + $"{Td}{FmtInr(totals["portalValue"])}</td>"
                    + $"{Td}{FmtInr(totals["variance"])}</td>"
                    + $"{Td}—</td>"
                    + $"{Td}{totals["breachedCount"]}</td>"
                    + $"{Td}—</td>"
                    + $"{Td}{FmtInr(totals["penaltyAmount"])}</td>"
                    + $"{Td}{FmtInr(totals["vhPenaltyAmount"])}</td>"
                    + $"{Td}{FmtInr(totals["kamPenaltyAmount"])}</td>"
                    + "</tr>";

        return "<table style='border-collapse:collapse;width:100%;font-size:12px;'>"
               + $"<thead><tr>{headers}</tr></thead><tbody>{body}{grand}</tbody></table>";
    }

    public static string BuildDailySnapshotHtml(
        Dictionary<string, object> mopSummary,
        List<Row> belowRows,
        List<Dictionary<string, object?>> penaltyRows,
        Dictionary<string, object> auditSummary,
        List<Dictionary<string, object>> portalSummaryRows,
        List<Dictionary<string, object>> fieldSummaryRows,
        List<Dictionary<string, object?>> topSkuRows)
    {
        var now = Ist.Now;
        var generated = now.ToString("dddd, dd MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture);

        string belowSection;
        if (belowRows.Count > 0)
        {
            var preview = new StringBuilder();
            foreach (var r in belowRows.Take(15))
            {
                preview.Append("<tr>")
                    .Append(Td).Append(Esc(r.Get("portal"))).Append("</td>")
                    .Append(Td).Append(Esc(r.Get("code"))).Append("</td>")
                    .Append(Td).Append(Esc(r.Get("sku"))).Append("</td>")
                    .Append(Td).Append(Esc(r.Get("article"))).Append("</td>")
                    .Append(Td).Append(FmtInr(r.Get("mop"))).Append("</td>")
                    .Append(Td).Append(FmtInr(r.Get("price_scraped"))).Append("</td>")
                    .Append(Td).Append(Esc(r.Get("seller"))).Append("</td>")
                    .Append("</tr>");
            }
            var more = belowRows.Count > 15 ? $"<p style='color:#6b7280;'>+{belowRows.Count - 15} more — see attached Excel.</p>" : "";
            belowSection = "<table style='border-collapse:collapse;width:100%;font-size:12px;'><thead><tr>"
                           + string.Concat(new[] { "Portal", "Code", "SKU", "Article", "MOP", "Scraped Price", "Seller" }.Select(h => Th(h, "#1d4ed8")))
                           + $"</tr></thead><tbody>{preview}</tbody></table>{more}";
        }
        else
        {
            belowSection = "<p style='color:#16a34a;font-weight:bold;'>🎉 No SKUs are currently priced below MOP.</p>";
        }

        var portalBody = string.Concat(portalSummaryRows.Select(r =>
            $"<tr>{Td}{Esc(r["portal"])}</td>{Td}{r["audited"]}</td>{Td}{r["fails"]}</td>{Td}{r["pass"]}</td>{Td}{r["passPct"]}%</td></tr>"));
        var fieldBody = string.Concat(fieldSummaryRows.Select(r =>
            $"<tr>{Td}{Esc(r["field"])}</td>{Td}{r["fails"]}</td>{Td}{r["pct"]}%</td></tr>"));
        var topBody = string.Concat(topSkuRows.Select(r =>
            $"<tr>{Td}{Esc(r["sku"])}</td>{Td}{Esc(r["artical"])}</td>{Td}{r["fails"]}</td></tr>"));

        var compliance = mopSummary["compliance_pct"] is double d ? Py.Str(d) : Py.Str(mopSummary["compliance_pct"]);

        return $"""
            <div style="font-family:Arial,sans-serif;color:#1f2937;max-width:900px;">
              <div style="background:linear-gradient(90deg,#1d4ed8,#0d9488);color:#fff;padding:24px;border-radius:8px 8px 0 0;">
                <div style="font-size:14px;opacity:0.9;">Liberty Shoes · MOP Tracker &amp; Listing Audit</div>
                <div style="font-size:22px;font-weight:bold;margin-top:4px;">Daily MOP &amp; Audit Snapshot</div>
                <div style="font-size:13px;margin-top:6px;opacity:0.85;">{generated}</div>
              </div>

              <h3 style="color:#1d4ed8;margin-top:20px;">MOP Compliance — Today's Snapshot</h3>
              <table style="width:100%;border-collapse:collapse;"><tr>
                {StatCard("Total SKUs", mopSummary["total"], "#1d4ed8")}
                {StatCard("Below MOP", mopSummary["below_mop"], "#dc2626")}
                {StatCard("At MOP", mopSummary["at_mop"], "#d97706")}
                {StatCard("Above MOP", mopSummary["above_mop"], "#16a34a")}
                {StatCard("Compliance %", compliance + "%", "#1d4ed8")}
              </tr></table>

              <h3 style="color:#1d4ed8;margin-top:20px;">Below-MOP Sellers (preview)</h3>
              {belowSection}

              <h3 style="color:#1d4ed8;margin-top:20px;">MOP Breached Summary — Daily Report</h3>
              <p style="font-size:12px;color:#6b7280;">
                Penalty of ₹250 (Vertical Head) + ₹250 (KAM) is applied per breached article where the
                shortfall vs MOP exceeds the ₹15 tolerance.
              </p>
              {BuildPenaltyTableHtml(penaltyRows)}

              <h3 style="color:#1d4ed8;margin-top:20px;">Audit Report — Today's Snapshot</h3>
              <table style="width:100%;border-collapse:collapse;"><tr>
                {StatCard("Total Blocks", auditSummary["totalBlocks"], "#1d4ed8")}
                {StatCard("Not OK Fields", auditSummary["notOkFields"], "#dc2626")}
                {StatCard("SKUs Fully OK", auditSummary["fullOkSkus"], "#16a34a")}
                {StatCard("Missing ZFG", auditSummary["missingZfg"], "#d97706")}
              </tr></table>

              <h4 style="margin-top:16px;">Portal Wise Summary</h4>
              <table style="border-collapse:collapse;width:100%;font-size:12px;">
                <thead><tr>{string.Concat(new[] { "Portal", "Audited", "Fails", "Pass", "Pass %" }.Select(h => Th(h)))}</tr></thead>
                <tbody>{portalBody}</tbody>
              </table>

              <table style="width:100%;margin-top:16px;"><tr>
                <td style="vertical-align:top;width:50%;padding-right:8px;">
                  <h4>Field Wise Failure Breakdown</h4>
                  <table style="border-collapse:collapse;width:100%;font-size:12px;">
                    <thead><tr>{string.Concat(new[] { "Field", "Fails", "Fail %" }.Select(h => Th(h)))}</tr></thead>
                    <tbody>{fieldBody}</tbody>
                  </table>
                </td>
                <td style="vertical-align:top;width:50%;padding-left:8px;">
                  <h4>Top Problem SKUs</h4>
                  <table style="border-collapse:collapse;width:100%;font-size:12px;">
                    <thead><tr>{string.Concat(new[] { "SKU", "Article", "Fails" }.Select(h => Th(h)))}</tr></thead>
                    <tbody>{topBody}</tbody>
                  </table>
                </td>
              </tr></table>

              <p style="color:#6b7280;font-size:12px;margin-top:20px;">
                Full data is attached as Excel (sheets: Below MOP, Penalty Report, Audit Report).<br/>
                Generated at {Ist.Display(now)}
              </p>
            </div>
            """;
    }
}
