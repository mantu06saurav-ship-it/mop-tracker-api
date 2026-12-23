using Dapper;
using Microsoft.Data.SqlClient;
using MopTracker.Api.Infrastructure;
using MopTracker.Api.Services;

namespace MopTracker.Api.Data;

/// <summary>Creates/upgrades every table on startup, so the API can run against a brand-new
/// database with no separate migration step. Safe to run repeatedly.</summary>
public sealed class Schema(Db db, ILogger<Schema> logger)
{
    public async Task EnsureAllTablesAsync()
    {
        await using var conn = await db.OpenAsync();
        await EnsureMopTracker(conn);
        await EnsureMopData(conn);
        await EnsureInventoryData(conn);
        await EnsureLatestZfg(conn);
        await EnsureUsers(conn);
        await EnsureSellerMapping(conn);
        await EnsureEmailSettings(conn);
        await EnsureScrapeScheduleSettings(conn);
        logger.LogInformation("Database schema check complete.");
    }

    private static async Task<bool> TableExists(SqlConnection conn, string name) =>
        await conn.ExecuteScalarAsync<int?>("SELECT OBJECT_ID(@name)", new { name = $"dbo.{name}" }) is not null;

    private async Task AddColumnIfMissing(SqlConnection conn, string table, string column, string ddlType)
    {
        var len = await conn.ExecuteScalarAsync<int?>("SELECT COL_LENGTH(@table, @column)", new { table = $"dbo.{table}", column });
        if (len is null)
        {
            await conn.ExecuteAsync($"ALTER TABLE dbo.{table} ADD {column} {ddlType}");
            logger.LogInformation("Added missing column {Table}.{Column}", table, column);
        }
    }

    private async Task EnsureMopTracker(SqlConnection conn)
    {
        if (!await TableExists(conn, "mop_tracker"))
        {
            await conn.ExecuteAsync("""
                CREATE TABLE dbo.mop_tracker (
                    id INT IDENTITY(1,1) PRIMARY KEY,
                    batch_id VARCHAR(50),
                    portal VARCHAR(50),
                    code_type VARCHAR(20),
                    code VARCHAR(100),
                    sku VARCHAR(100),
                    mop FLOAT,
                    title NVARCHAR(500),
                    price_scraped FLOAT,
                    mrp FLOAT,
                    rating FLOAT,
                    reviews VARCHAR(50),
                    seller NVARCHAR(200),
                    product_url NVARCHAR(1000),
                    image_url NVARCHAR(1000),
                    inventory_status VARCHAR(30),
                    scrap_status VARCHAR(50),
                    price_status VARCHAR(20),
                    scraped_at DATETIME DEFAULT GETDATE()
                )
                """);
        }
        else
        {
            await AddColumnIfMissing(conn, "mop_tracker", "image_url", "NVARCHAR(1000)");
            await AddColumnIfMissing(conn, "mop_tracker", "inventory_status", "VARCHAR(30)");
        }
        // The scraper keeps one row per product per day and finds today's row by these
        // columns (scraper/mop_scraper/pipelines.py); keep in step with scraper/mop_scraper/db.py.
        await conn.ExecuteAsync("""
            IF NOT EXISTS (SELECT 1 FROM sys.indexes
                           WHERE name = 'IX_mop_tracker_portal_code_scraped_at' AND object_id = OBJECT_ID('dbo.mop_tracker'))
                CREATE INDEX IX_mop_tracker_portal_code_scraped_at ON dbo.mop_tracker (portal, code, scraped_at)
            """);
    }

    private async Task EnsureMopData(SqlConnection conn)
    {
        if (!await TableExists(conn, "mop_data"))
        {
            await conn.ExecuteAsync("""
                CREATE TABLE dbo.mop_data (
                    id INT IDENTITY(1,1) PRIMARY KEY,
                    brand NVARCHAR(200),
                    portal VARCHAR(50) NOT NULL,
                    code_type VARCHAR(20),
                    code VARCHAR(100) NOT NULL,
                    sku_code VARCHAR(100),
                    mop_for VARCHAR(100),
                    mop FLOAT,
                    created_at DATETIME DEFAULT GETDATE()
                )
                """);
        }
        else
        {
            await AddColumnIfMissing(conn, "mop_data", "mop_for", "VARCHAR(100)");
        }

        try
        {
            await conn.ExecuteAsync("""
                IF NOT EXISTS (
                    SELECT 1 FROM sys.key_constraints
                    WHERE name = 'UQ_mop_data_portal_code' AND parent_object_id = OBJECT_ID('dbo.mop_data')
                )
                ALTER TABLE dbo.mop_data ADD CONSTRAINT UQ_mop_data_portal_code UNIQUE (portal, code)
                """);
        }
        catch (SqlException)
        {
            logger.LogWarning("Could not add UQ_mop_data_portal_code (likely pre-existing duplicate rows) — app-level dedup still applies.");
        }
    }

    private static async Task EnsureInventoryData(SqlConnection conn)
    {
        if (await TableExists(conn, "inventory_data")) return;
        await conn.ExecuteAsync("""
            CREATE TABLE dbo.inventory_data (
                id INT IDENTITY(1,1) PRIMARY KEY,
                inventory_type VARCHAR(50),
                sku_code VARCHAR(100) NOT NULL,
                item_name NVARCHAR(300),
                shelf VARCHAR(50) NOT NULL DEFAULT '',
                batch VARCHAR(50) NOT NULL DEFAULT '',
                batch_status VARCHAR(50),
                stock_on_hand INT,
                available_atp INT,
                blocked_committed INT,
                not_found INT,
                cost FLOAT,
                color VARCHAR(50),
                brand NVARCHAR(200),
                source_updated_at DATETIME,
                status VARCHAR(30),
                inventory_allocation BIT,
                inventory_variance BIT,
                stock_miskeeping BIT,
                image_url NVARCHAR(1000),
                pendency_all_channels INT,
                total_inventory INT,
                uploaded_by NVARCHAR(200),
                uploaded_at DATETIME DEFAULT GETDATE(),
                CONSTRAINT UQ_inventory_data_sku_batch_shelf UNIQUE (sku_code, batch, shelf)
            )
            """);
    }

    private async Task EnsureLatestZfg(SqlConnection conn)
    {
        if (!await TableExists(conn, "latest_zfg"))
        {
            var cols = string.Join(",\n    ", Constants.LatestZfgFieldDefs.Select(f => $"{f.Column} {f.SqlType}"));
            await conn.ExecuteAsync($"""
                CREATE TABLE dbo.latest_zfg (
                    id INT IDENTITY(1,1) PRIMARY KEY,
                    {cols},
                    uploaded_by NVARCHAR(200),
                    uploaded_at DATETIME DEFAULT GETDATE(),
                    CONSTRAINT UQ_latest_zfg_sku UNIQUE (sku)
                )
                """);
        }
        else
        {
            await AddColumnIfMissing(conn, "latest_zfg", "size_level", "VARCHAR(50)");
            await AddColumnIfMissing(conn, "latest_zfg", "sap_indicator", "VARCHAR(50)");
        }
    }

    private static async Task EnsureUsers(SqlConnection conn)
    {
        if (await TableExists(conn, "Users")) return;
        await conn.ExecuteAsync("""
            CREATE TABLE dbo.Users (
                UserId BIGINT IDENTITY(1,1) PRIMARY KEY,
                EmployeeCode NVARCHAR(20) NOT NULL UNIQUE,
                FirstName NVARCHAR(100) NOT NULL,
                LastName NVARCHAR(100) NULL,
                Email NVARCHAR(255) NOT NULL UNIQUE,
                PhoneNumber NVARCHAR(20) NULL,
                PasswordHash NVARCHAR(500) NOT NULL,
                Role NVARCHAR(50) NOT NULL CONSTRAINT CK_Users_Role_3 CHECK (Role IN ('Super Admin','Manager','Viewer')),
                Designation NVARCHAR(100) NOT NULL,
                Department NVARCHAR(100) NULL,
                ReportingManagerId BIGINT NULL,
                ProfileImageUrl NVARCHAR(500) NULL,
                IsEmailVerified BIT NOT NULL DEFAULT 0,
                IsActive BIT NOT NULL DEFAULT 1,
                IsDeleted BIT NOT NULL DEFAULT 0,
                LastLogin DATETIME2 NULL,
                CreatedAt DATETIME2 NOT NULL DEFAULT GETDATE(),
                UpdatedAt DATETIME2 NULL,
                CreatedBy NVARCHAR(100) NULL,
                UpdatedBy NVARCHAR(100) NULL,
                CONSTRAINT FK_Users_Manager FOREIGN KEY (ReportingManagerId) REFERENCES dbo.Users(UserId)
            )
            """);
    }

    private async Task EnsureSellerMapping(SqlConnection conn)
    {
        if (await TableExists(conn, "seller_mapping"))
        {
            await AddColumnIfMissing(conn, "seller_mapping", "email_active", "BIT NOT NULL DEFAULT 1");
            return;
        }
        await conn.ExecuteAsync("""
            CREATE TABLE dbo.seller_mapping (
                id INT IDENTITY(1,1) PRIMARY KEY,
                seller NVARCHAR(200) NOT NULL,
                portal VARCHAR(50) NOT NULL,
                sub_type VARCHAR(20),
                vertical_head NVARCHAR(100),
                kam NVARCHAR(100),
                created_at DATETIME DEFAULT GETDATE(),
                updated_at DATETIME,
                email_active BIT NOT NULL DEFAULT 1,
                CONSTRAINT UQ_seller_mapping_seller_portal UNIQUE (seller, portal)
            )
            """);
        foreach (var s in Constants.SeedSellerMapping)
        {
            await conn.ExecuteAsync(
                "INSERT INTO dbo.seller_mapping (seller, portal, sub_type, vertical_head, kam) VALUES (@seller, @portal, @sub_type, @vertical_head, @kam)",
                new { seller = s.Seller, portal = s.Portal, sub_type = s.SubType, vertical_head = s.VerticalHead, kam = s.Kam });
        }
    }

    private async Task EnsureEmailSettings(SqlConnection conn)
    {
        if (await TableExists(conn, "email_settings"))
        {
            await AddColumnIfMissing(conn, "email_settings", "last_delivery", "NVARCHAR(MAX)");
            return;
        }
        await conn.ExecuteAsync("""
            CREATE TABLE dbo.email_settings (
                id INT PRIMARY KEY,
                mode VARCHAR(10) NOT NULL DEFAULT 'manual',
                to_emails NVARCHAR(1000),
                cc_emails NVARCHAR(1000),
                send_time VARCHAR(5) NOT NULL DEFAULT '09:00',
                enabled BIT NOT NULL DEFAULT 0,
                last_sent_date VARCHAR(10),
                last_sent_at DATETIME,
                updated_by NVARCHAR(150),
                updated_at DATETIME,
                last_delivery NVARCHAR(MAX)
            )
            """);
        await conn.ExecuteAsync("INSERT INTO dbo.email_settings (id, mode, send_time, enabled) VALUES (1, 'manual', '09:00', 0)");
    }

    private async Task EnsureScrapeScheduleSettings(SqlConnection conn)
    {
        if (!await TableExists(conn, "scrape_schedule_settings"))
        {
            await conn.ExecuteAsync("""
                CREATE TABLE dbo.scrape_schedule_settings (
                    id INT PRIMARY KEY,
                    enabled BIT NOT NULL DEFAULT 1,
                    times NVARCHAR(500) NOT NULL,
                    updated_by NVARCHAR(150),
                    updated_at DATETIME
                )
                """);
        }
        // Written by the separate Windows Task Scheduler scraper (scraper/mop_scraper/runner.py):
        // which scheduled slot ran last, and how the most recent run went, for the web app.
        // The scraper ensures the same columns itself (scraper/mop_scraper/db.py); keep the two in step.
        await AddColumnIfMissing(conn, "scrape_schedule_settings", "last_run_slot", "VARCHAR(20)");
        await AddColumnIfMissing(conn, "scrape_schedule_settings", "last_run_status", "VARCHAR(20)");
        await AddColumnIfMissing(conn, "scrape_schedule_settings", "last_run_started_at", "DATETIME");
        await AddColumnIfMissing(conn, "scrape_schedule_settings", "last_run_finished_at", "DATETIME");
        await AddColumnIfMissing(conn, "scrape_schedule_settings", "last_run_summary", "NVARCHAR(500)");
        await conn.ExecuteAsync("""
            IF NOT EXISTS (SELECT 1 FROM dbo.scrape_schedule_settings WHERE id = 1)
                INSERT INTO dbo.scrape_schedule_settings (id, enabled, times)
                VALUES (1, 1, N'00:00,06:00,12:00,18:00')
            """);
    }
}
