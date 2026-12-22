using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;
using MopTracker.Api.Infrastructure;
using MopTracker.Api.Services;

namespace MopTracker.Api.Endpoints;

public sealed record UpdateUserRequest(
    string? firstName, string? lastName, string? phoneNumber, string? role, string? designation,
    string? department, long? reportingManagerId, bool? isActive);

public sealed record SellerMappingRequest(string? seller, string? portal, string? subType, string? verticalHead, string? kam);
public sealed record EmailToggleRequest(bool? emailActive);
public sealed record ScrapeScheduleRequest(bool? enabled, List<string>? times);

/// <summary>Users, seller mapping and the Auto-Scrape schedule.</summary>
public static partial class AdminEndpoints
{
    private const string ListColumns =
        "UserId, EmployeeCode, FirstName, LastName, Email, PhoneNumber, Role, Designation, " +
        "Department, ReportingManagerId, ProfileImageUrl, IsActive, LastLogin, CreatedAt";

    public static void Map(RouteGroupBuilder api)
    {
        // ------------------------------------------------------------------ users
        api.MapGet("/api/users", async (HttpContext ctx, Db db, AuthService auth) =>
        {
            await auth.RequireAdminAsync(ctx);
            var users = await db.QueryRowsAsync($"SELECT {ListColumns} FROM dbo.Users WHERE IsDeleted = 0 ORDER BY CreatedAt ASC");
            return Results.Json(new { users }, Json.Options);
        });

        api.MapPut("/api/users/{userId:long}", async (long userId, HttpContext ctx, UpdateUserRequest body, Db db, AuthService auth) =>
        {
            var admin = await auth.RequireAdminAsync(ctx);
            new Validator().Required("firstName", body.firstName).Required("role", body.role).Required("designation", body.designation).ThrowIfInvalid();
            if (!AuthService.UserRoles.Contains(body.role!)) throw new ApiException(400, "role must be one of ['Super Admin', 'Manager', 'Viewer']");
            if (body.reportingManagerId is not null && body.reportingManagerId == userId) throw new ApiException(400, "A user cannot report to themselves");

            await using var conn = await db.OpenAsync();
            if (body.role != "Super Admin")
            {
                var currentRole = await conn.ExecuteScalarAsync<string?>("SELECT Role FROM dbo.Users WHERE UserId = @id", new { id = userId });
                if (currentRole == "Super Admin")
                {
                    var remaining = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.Users WHERE Role = 'Super Admin' AND IsDeleted = 0");
                    if (remaining <= 1) throw new ApiException(400, "Cannot demote the last remaining Super Admin");
                }
            }

            int updated;
            try
            {
                updated = await conn.ExecuteAsync("""
                    UPDATE dbo.Users SET
                        FirstName = @first_name, LastName = @last_name, PhoneNumber = @phone,
                        Role = @role, Designation = @designation, Department = @department,
                        ReportingManagerId = @reporting_manager_id, IsActive = @is_active,
                        UpdatedAt = GETDATE(), UpdatedBy = @updated_by
                    WHERE UserId = @id AND IsDeleted = 0
                    """, new
                {
                    first_name = body.firstName,
                    last_name = body.lastName,
                    phone = body.phoneNumber,
                    role = body.role,
                    designation = body.designation,
                    department = body.department,
                    reporting_manager_id = body.reportingManagerId,
                    is_active = body.isActive ?? true,
                    updated_by = admin.Email,
                    id = userId,
                });
            }
            catch (SqlException ex) when (ex.Number == 547 && ex.Message.Contains("FOREIGN KEY"))
            {
                throw new ApiException(400, "Selected reporting manager does not exist");
            }
            if (updated == 0) throw new ApiException(404, "User not found");

            var user = (await Db.QueryRowsAsync(conn, $"SELECT {ListColumns} FROM dbo.Users WHERE UserId = @id", new { id = userId })).FirstOrDefault();
            return Results.Json(new { user }, Json.Options);
        });

        // ------------------------------------------------------------------ seller mapping
        var sm = api.MapGroup("/api/seller-mapping");

        sm.MapGet("", async (Db db) =>
        {
            var rows = await db.QueryRowsAsync(
                "SELECT id, seller, portal, sub_type, vertical_head, kam, email_active, created_at, updated_at " +
                "FROM dbo.seller_mapping ORDER BY vertical_head, kam, seller, portal");
            return Results.Json(new { rows }, Json.Options);
        });

        sm.MapPost("", async (HttpContext ctx, SellerMappingRequest body, Db db, AuthService auth) =>
        {
            await auth.RequireAdminAsync(ctx);
            ValidateMapping(body);
            try
            {
                var id = await db.ScalarAsync<int>("""
                    INSERT INTO dbo.seller_mapping (seller, portal, sub_type, vertical_head, kam)
                    OUTPUT INSERTED.id
                    VALUES (@seller, @portal, @sub_type, @vertical_head, @kam)
                    """, MappingParams(body));
                return Results.Json(new { id }, Json.Options, statusCode: 201);
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627 or 547)
            {
                throw new ApiException(409, "A mapping for this seller + portal already exists");
            }
        });

        sm.MapPut("/{id:int}", async (int id, HttpContext ctx, SellerMappingRequest body, Db db, AuthService auth) =>
        {
            await auth.RequireAdminAsync(ctx);
            ValidateMapping(body);
            var p = new DynamicParameters(MappingParams(body));
            p.Add("id", id);
            var n = await db.ExecuteAsync("""
                UPDATE dbo.seller_mapping SET
                    seller = @seller, portal = @portal, sub_type = @sub_type,
                    vertical_head = @vertical_head, kam = @kam, updated_at = GETDATE()
                WHERE id = @id
                """, p);
            if (n == 0) throw new ApiException(404, "Mapping not found");
            return Results.Json(new { ok = true }, Json.Options);
        });

        sm.MapDelete("/{id:int}", async (int id, HttpContext ctx, Db db, AuthService auth) =>
        {
            await auth.RequireAdminAsync(ctx);
            var n = await db.ExecuteAsync("DELETE FROM dbo.seller_mapping WHERE id = @id", new { id });
            if (n == 0) throw new ApiException(404, "Mapping not found");
            return Results.Json(new { ok = true }, Json.Options);
        });

        sm.MapPut("/{id:int}/email-toggle", async (int id, HttpContext ctx, EmailToggleRequest body, Db db, AuthService auth) =>
        {
            await auth.RequireAdminAsync(ctx);
            new Validator().Check(body.emailActive is not null, "emailActive", "Field required").ThrowIfInvalid();
            var n = await db.ExecuteAsync("UPDATE dbo.seller_mapping SET email_active = @active, updated_at = GETDATE() WHERE id = @id",
                new { active = body.emailActive, id });
            if (n == 0) throw new ApiException(404, "Mapping not found");
            return Results.Json(new { ok = true }, Json.Options);
        });

        // ------------------------------------------------------------------ scrape schedule
        // Only stored here: the Windows Task Scheduler scraper (scraper/mop_scraper/runner.py)
        // reads it on every check and writes the last_run_* columns back.
        var ss = api.MapGroup("/api/scrape-schedule");

        ss.MapGet("", async (HttpContext ctx, Db db, AuthService auth) =>
        {
            await auth.RequireUserAsync(ctx);
            return Results.Json(new { schedule = await GetScheduleAsync(db), timezone = "Asia/Kolkata" }, Json.Options);
        });

        ss.MapPut("", async (HttpContext ctx, ScrapeScheduleRequest body, Db db, AuthService auth) =>
        {
            var admin = await auth.RequireAdminAsync(ctx);
            new Validator().Check(body.enabled is not null, "enabled", "Field required").Check(body.times is not null, "times", "Field required").ThrowIfInvalid();
            var times = body.times!.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct().Order(StringComparer.Ordinal).ToList();
            if (times.Any(t => !TimeRe().IsMatch(t))) throw new ApiException(400, "Each time must use HH:MM 24-hour format");
            if (body.enabled == true && times.Count == 0) throw new ApiException(400, "Choose at least one daily run time or turn the schedule off");
            if (times.Count > 24) throw new ApiException(400, "A maximum of 24 daily run times is allowed");

            await db.ExecuteAsync("""
                UPDATE dbo.scrape_schedule_settings
                SET enabled = @enabled, times = @times, updated_by = @updated_by, updated_at = GETDATE()
                WHERE id = 1
                """, new { enabled = body.enabled, times = string.Join(",", times), updated_by = admin.Email });
            return Results.Json(new { schedule = await GetScheduleAsync(db), timezone = "Asia/Kolkata" }, Json.Options);
        });
    }

    private static void ValidateMapping(SellerMappingRequest body) =>
        new Validator().Required("seller", body.seller).Required("portal", body.portal)
            .Required("verticalHead", body.verticalHead).Required("kam", body.kam).ThrowIfInvalid();

    private static object MappingParams(SellerMappingRequest body) => new
    {
        seller = body.seller,
        portal = body.portal!.ToLowerInvariant(),
        sub_type = body.subType,
        vertical_head = body.verticalHead,
        kam = body.kam,
    };

    private static async Task<object> GetScheduleAsync(Db db)
    {
        var row = await db.QueryRowAsync("SELECT * FROM dbo.scrape_schedule_settings WHERE id = 1");
        if (row is null)
            return new { enabled = true, times = new[] { "00:00", "06:00", "12:00", "18:00" }, updated_by = (string?)null, updated_at = (DateTime?)null };
        row["enabled"] = row.Get("enabled") is true;
        row["times"] = (row.Str("times") ?? "").Split(',').Select(t => t.Trim()).Where(t => t.Length > 0).Distinct().Order(StringComparer.Ordinal).ToList();
        return row;
    }

    [GeneratedRegex("^(?:[01]\\d|2[0-3]):[0-5]\\d$")]
    private static partial Regex TimeRe();
}
