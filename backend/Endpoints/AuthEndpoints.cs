using Dapper;
using Microsoft.Data.SqlClient;
using MopTracker.Api.Infrastructure;
using MopTracker.Api.Services;

namespace MopTracker.Api.Endpoints;

public sealed record RegisterRequest(
    string? employeeCode, string? firstName, string? lastName, string? email, string? phoneNumber,
    string? password, string? role, string? designation, string? department, long? reportingManagerId);

public sealed record LoginRequest(string? email, string? password);
public sealed record ChangePasswordRequest(string? currentPassword, string? newPassword);

public static class AuthEndpoints
{
    private const string UserColumns =
        "UserId, EmployeeCode, FirstName, LastName, Email, PhoneNumber, Role, Designation, " +
        "Department, ReportingManagerId, ProfileImageUrl, IsEmailVerified, IsActive, IsDeleted, " +
        "LastLogin, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy";

    public static async Task<Row?> FetchPublicUserAsync(SqlConnection conn, long userId) =>
        (await Db.QueryRowsAsync(conn, $"SELECT {UserColumns} FROM dbo.Users WHERE UserId = @id", new { id = userId })).FirstOrDefault();

    public static void Map(RouteGroupBuilder api)
    {
        var g = api.MapGroup("/api/auth");

        g.MapPost("/register", async (HttpContext ctx, RegisterRequest body, Db db, AuthService auth) =>
        {
            new Validator()
                .Required("employeeCode", body.employeeCode)
                .Required("firstName", body.firstName)
                .Email("email", body.email)
                .MinLength("password", body.password, 8)
                .Required("designation", body.designation)
                .ThrowIfInvalid();

            await using var conn = await db.OpenAsync();
            var isBootstrap = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.Users") == 0;

            string? createdBy = null;
            if (!isBootstrap)
            {
                // Every registration after the first user needs a Super Admin bearer token.
                var token = AuthService.BearerToken(ctx) ?? throw new ApiException(401, "Missing bearer token");
                var current = await auth.DecodeAsync(token, distinguishExpired: false);
                if (!AuthService.AdminRoles.Contains(current.Role)) throw new ApiException(403, "Super Admin role required");
                createdBy = current.Email;
            }

            var role = isBootstrap ? "Super Admin" : body.role;
            if (!isBootstrap && (role is null || !AuthService.UserRoles.Contains(role)))
                throw new ApiException(400, "role must be one of ['Super Admin', 'Manager', 'Viewer']");

            long newId;
            try
            {
                newId = await conn.ExecuteScalarAsync<long>("""
                    INSERT INTO dbo.Users
                        (EmployeeCode, FirstName, LastName, Email, PhoneNumber, PasswordHash,
                         Role, Designation, Department, ReportingManagerId, CreatedBy)
                    OUTPUT INSERTED.UserId
                    VALUES
                        (@employee_code, @first_name, @last_name, @email, @phone, @password_hash,
                         @role, @designation, @department, @reporting_manager_id, @created_by)
                    """, new
                {
                    employee_code = body.employeeCode,
                    first_name = body.firstName,
                    last_name = body.lastName,
                    email = EmailAddress.Normalize(body.email!),
                    phone = body.phoneNumber,
                    password_hash = AuthService.HashPassword(body.password!),
                    role,
                    designation = body.designation,
                    department = body.department,
                    reporting_manager_id = body.reportingManagerId,
                    created_by = createdBy,
                });
            }
            catch (SqlException ex) when (ex.Number is 547 or 2601 or 2627)
            {
                if (ex.Message.Contains("FOREIGN KEY")) throw new ApiException(400, "Selected reporting manager does not exist");
                throw new ApiException(409, "Employee code or email already exists");
            }

            return Results.Json(new { user = await FetchPublicUserAsync(conn, newId) }, Json.Options, statusCode: 201);
        });

        g.MapPost("/login", async (LoginRequest body, Db db, AuthService auth) =>
        {
            new Validator().Email("email", body.email).Required("password", body.password).ThrowIfInvalid();

            await using var conn = await db.OpenAsync();
            var row = (await Db.QueryRowsAsync(conn, "SELECT * FROM dbo.Users WHERE Email = @email AND IsDeleted = 0",
                new { email = EmailAddress.Normalize(body.email!) })).FirstOrDefault();
            if (row is null || !AuthService.VerifyPassword(body.password!, row.Str("PasswordHash")))
                throw new ApiException(401, "Invalid email or password");
            if (row.Get("IsActive") is not true) throw new ApiException(403, "Account is deactivated");

            var userId = Convert.ToInt64(row.Get("UserId"));
            await conn.ExecuteAsync("UPDATE dbo.Users SET LastLogin = GETDATE() WHERE UserId = @id", new { id = userId });
            var token = auth.CreateToken(userId, row.Str("Email")!, row.Str("Role")!);
            return Results.Json(new { token, user = await FetchPublicUserAsync(conn, userId) }, Json.Options);
        });

        g.MapGet("/me", async (HttpContext ctx, Db db, AuthService auth) =>
        {
            var user = await auth.RequireUserAsync(ctx);
            await using var conn = await db.OpenAsync();
            var publicUser = await FetchPublicUserAsync(conn, user.UserId) ?? throw new ApiException(404, "User not found");
            return Results.Json(new { user = publicUser }, Json.Options);
        });

        g.MapPut("/password", async (HttpContext ctx, ChangePasswordRequest body, Db db, AuthService auth) =>
        {
            var user = await auth.RequireUserAsync(ctx);
            new Validator().Required("currentPassword", body.currentPassword).MinLength("newPassword", body.newPassword, 8).ThrowIfInvalid();

            await using var conn = await db.OpenAsync();
            var hash = await conn.ExecuteScalarAsync<string?>("SELECT PasswordHash FROM dbo.Users WHERE UserId = @id", new { id = user.UserId });
            if (!AuthService.VerifyPassword(body.currentPassword!, hash)) throw new ApiException(401, "Current password is incorrect");
            await conn.ExecuteAsync("UPDATE dbo.Users SET PasswordHash = @hash, UpdatedAt = GETDATE() WHERE UserId = @id",
                new { hash = AuthService.HashPassword(body.newPassword!), id = user.UserId });
            return Results.Json(new { ok = true }, Json.Options);
        });

        g.MapPost("/avatar", async (HttpContext ctx, Db db, AuthService auth, UploadsFolder uploads) =>
        {
            var user = await auth.RequireUserAsync(ctx);
            var file = await FormFiles.RequireFileAsync(ctx.Request);
            if (!Constants.AvatarMimeExt.TryGetValue(file.ContentType, out var ext)) throw new ApiException(400, "Unsupported image type");
            if (file.Length > Constants.AvatarMaxBytes) throw new ApiException(400, "Avatar must be 3MB or smaller");

            var fileName = $"user-{user.UserId}-{Guid.NewGuid():N}.{ext}";
            await using (var dest = File.Create(Path.Combine(uploads.AvatarsPath, fileName)))
                await file.CopyToAsync(dest);

            await using var conn = await db.OpenAsync();
            var old = await conn.ExecuteScalarAsync<string?>("SELECT ProfileImageUrl FROM dbo.Users WHERE UserId = @id", new { id = user.UserId });
            await conn.ExecuteAsync("UPDATE dbo.Users SET ProfileImageUrl = @url, UpdatedAt = GETDATE() WHERE UserId = @id",
                new { url = $"/uploads/avatars/{fileName}", id = user.UserId });
            var publicUser = await FetchPublicUserAsync(conn, user.UserId);

            if (!string.IsNullOrEmpty(old) && old.Contains("/uploads/avatars/"))
            {
                var oldPath = Path.Combine(uploads.AvatarsPath, Path.GetFileName(old));
                try { File.Delete(oldPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            return Results.Json(new { user = publicUser }, Json.Options);
        });
    }
}

/// <summary>Where uploaded avatars are stored; served at {api}/uploads/avatars/.</summary>
public sealed class UploadsFolder
{
    public UploadsFolder(AppSettings settings, IWebHostEnvironment env)
    {
        RootPath = Path.IsPathRooted(settings.UploadsPath) ? settings.UploadsPath : Path.Combine(env.ContentRootPath, settings.UploadsPath);
        AvatarsPath = Path.Combine(RootPath, "avatars");
        Directory.CreateDirectory(AvatarsPath);
    }

    public string RootPath { get; }
    public string AvatarsPath { get; }
}

public static class FormFiles
{
    public static async Task<IFormFile> RequireFileAsync(HttpRequest request)
    {
        if (!request.HasFormContentType) throw new ValidationException([("file", "Field required")]);
        var form = await request.ReadFormAsync();
        return form.Files.GetFile("file") ?? throw new ValidationException([("file", "Field required")]);
    }
}
