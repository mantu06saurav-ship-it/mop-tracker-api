using Microsoft.Data.SqlClient;

namespace MopTracker.Api.Infrastructure;

/// <summary>
/// All settings, read from appsettings.json, then appsettings.{Environment}.json (the real values
/// on the server: appsettings.Production.json, never committed), then environment variables
/// (e.g. Database__Password).
/// </summary>
public sealed class AppSettings
{
    public JwtSettings Jwt { get; set; } = new();
    public DatabaseSettings Database { get; set; } = new();
    public SmtpSettings Smtp { get; set; } = new();

    /// <summary>Comma-separated origins allowed to call the API from another site (local dev).
    /// Not needed in production: the frontend is served by this same app.</summary>
    public string CorsOrigins { get; set; } = "";

    /// <summary>Folder for uploaded avatars, relative to the app folder unless absolute.</summary>
    public string UploadsPath { get; set; } = "uploads";

    public string[] CorsOriginList =>
        CorsOrigins.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public void Validate()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(Jwt.Secret)) missing.Add("Jwt:Secret");
        if (string.IsNullOrWhiteSpace(Database.Server)) missing.Add("Database:Server");
        if (string.IsNullOrWhiteSpace(Database.Name)) missing.Add("Database:Name");
        if (string.IsNullOrWhiteSpace(Database.User)) missing.Add("Database:User");
        if (string.IsNullOrWhiteSpace(Database.Password)) missing.Add("Database:Password");
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"Missing required setting(s): {string.Join(", ", missing)}. Set them in appsettings.Production.json.");
        // HS256 needs a key of at least 256 bits.
        if (System.Text.Encoding.UTF8.GetByteCount(Jwt.Secret) < 32)
            throw new InvalidOperationException("Jwt:Secret must be at least 32 characters long.");
    }
}

public sealed class JwtSettings
{
    public string Secret { get; set; } = "";
    public int ExpiresMinutes { get; set; } = 480;
}

public sealed class DatabaseSettings
{
    public string Server { get; set; } = "";
    public int Port { get; set; } = 1433;
    public string Name { get; set; } = "";
    public string User { get; set; } = "";
    public string Password { get; set; } = "";

    public string ConnectionString => new SqlConnectionStringBuilder
    {
        DataSource = $"{Server},{Port}",
        InitialCatalog = Name,
        UserID = User,
        Password = Password,
        Encrypt = SqlConnectionEncryptOption.Optional,
        TrustServerCertificate = true,
        MaxPoolSize = 20,
        ConnectTimeout = 30,
    }.ConnectionString;
}

public sealed class SmtpSettings
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 465;
    public string User { get; set; } = "";
    public string Password { get; set; } = "";
    public string FromName { get; set; } = "MOP Tracker";
}
