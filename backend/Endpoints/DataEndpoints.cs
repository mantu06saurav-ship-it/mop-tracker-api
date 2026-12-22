using Dapper;
using Microsoft.Data.SqlClient;
using MopTracker.Api.Infrastructure;
using MopTracker.Api.Services;

namespace MopTracker.Api.Endpoints;

/// <summary>Excel uploads and data reads: MOP data, inventory and SAP ZFG master data.</summary>
public static class DataEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/mop-data-status", (Db db) => TableStatusAsync(db, "mop_data"));
        api.MapGet("/inventory-data-status", (Db db) => TableStatusAsync(db, "inventory_data"));
        api.MapGet("/latest-zfg-status", (Db db) => TableStatusAsync(db, "latest_zfg"));

        api.MapPost("/upload-mop-data", UploadMopDataAsync);
        api.MapPost("/upload-inventory-data", UploadInventoryAsync);
        api.MapPost("/upload-latest-zfg", UploadLatestZfgAsync);

        api.MapGet("/inventory-data", async (Db db) =>
        {
            var rows = await db.QueryRowsAsync("SELECT * FROM dbo.inventory_data");
            return Results.Json(new
            {
                rows,
                summary = new
                {
                    total_rows = rows.Count,
                    total_skus = DistinctNonEmpty(rows, "sku_code"),
                    total_stock_on_hand = (long)rows.Sum(r => r.Num("stock_on_hand") ?? 0),
                    total_available_atp = (long)rows.Sum(r => r.Num("available_atp") ?? 0),
                    total_batches = DistinctNonEmpty(rows, "batch"),
                    total_brands = DistinctNonEmpty(rows, "brand"),
                },
            }, Json.Options);
        });

        api.MapGet("/latest-zfg-data", async (Db db) =>
        {
            var rows = await db.QueryRowsAsync("SELECT * FROM dbo.latest_zfg");
            return Results.Json(new
            {
                rows,
                summary = new
                {
                    total_rows = rows.Count,
                    total_skus = DistinctNonEmpty(rows, "sku"),
                    total_brands = DistinctNonEmpty(rows, "brand"),
                    total_classes = DistinctNonEmpty(rows, "class"),
                    total_requirement = rows.Sum(r => r.Num("requirement") ?? 0),
                },
            }, Json.Options);
        });
    }

    private static int DistinctNonEmpty(List<Row> rows, string column) =>
        rows.Select(r => r.Get(column)).Where(v => v is not null && !(v is string s && s.Length == 0)).Select(Py.Str).Distinct(StringComparer.Ordinal).Count();

    private static async Task<IResult> TableStatusAsync(Db db, string table)
    {
        await using var conn = await db.OpenAsync();
        if (await conn.ExecuteScalarAsync<int?>("SELECT OBJECT_ID(@name)", new { name = $"dbo.{table}" }) is null)
            return Results.Json(new { exists = false }, Json.Options);
        var columns = await Db.QueryRowsAsync(conn,
            "SELECT COLUMN_NAME AS name, DATA_TYPE AS type, CHARACTER_MAXIMUM_LENGTH AS max_length " +
            "FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA='dbo' AND TABLE_NAME=@table", new { table });
        var rowCount = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM dbo.{table}");
        return Results.Json(new { exists = true, columns, row_count = rowCount }, Json.Options);
    }

    private static async Task<List<Dictionary<string, object>>> ReadUploadAsync(HttpRequest request)
    {
        var file = await FormFiles.RequireFileAsync(request);
        await using var stream = new MemoryStream();
        await file.CopyToAsync(stream);
        stream.Position = 0;
        try
        {
            return ExcelService.ReadExcel(stream);
        }
        catch (Exception ex) when (ex is not ApiException)
        {
            throw new ApiException(400, $"Could not read the Excel file: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ MOP data

    private static async Task<IResult> UploadMopDataAsync(HttpRequest request, Db db)
    {
        var rows = await ReadUploadAsync(request);
        var form = await request.ReadFormAsync();
        var overrideValue = form["override"].ToString().Trim().ToLowerInvariant();
        var allowOverride = overrideValue is "true" or "1";

        if (rows.Count > 0)
        {
            var columns = rows[0].Keys;
            var missing = Constants.MopDataHeaderAliases.Where(kv => !ExcelService.HasAnyAlias(columns, kv.Value)).Select(kv => kv.Key).ToList();
            if (missing.Count > 0)
                throw new ApiException(400,
                    $"Missing required column(s): {string.Join(", ", missing)}. Found columns: {string.Join(", ", columns.Order(StringComparer.Ordinal))}");
        }

        await using var conn = await db.OpenAsync();
        await using var tx = conn.BeginTransaction();
        var existing = new HashSet<(string, string)>();
        foreach (var r in await Db.QueryRowsAsync(conn, "SELECT portal, code FROM dbo.mop_data", tx: tx))
            existing.Add(((r.Str("portal") ?? "").ToLowerInvariant(), r.Str("code") ?? ""));

        var seen = new HashSet<(string, string)>();
        int inserted = 0, updated = 0, skipped = 0;
        var a = Constants.MopDataHeaderAliases;
        foreach (var row in rows)
        {
            var brand = ExcelService.GetText(row, a["brand"]);
            var portal = ExcelService.GetText(row, a["portal"]);
            var code = ExcelService.GetText(row, a["code"]);
            var codeType = ExcelService.GetText(row, a["code_type"]);
            var skuCode = ExcelService.GetText(row, a["sku_code"]);
            var mop = Parsing.ParsePrice(ExcelService.GetValue(row, a["mop"]));
            var mopFor = ExcelService.GetText(row, ["MOP FOR"]);

            if (brand.Length == 0 || portal.Length == 0 || code.Length == 0 || mop is null) { skipped++; continue; }
            var key = (portal.ToLowerInvariant(), code);
            if (seen.Contains(key)) { skipped++; continue; }

            var p = new { brand, portal, code_type = codeType, code, sku_code = skuCode, mop_for = mopFor, mop };
            if (existing.Contains(key))
            {
                if (!allowOverride) { skipped++; continue; }
                await conn.ExecuteAsync("""
                    UPDATE dbo.mop_data SET brand=@brand, code_type=@code_type, sku_code=@sku_code,
                           mop_for=@mop_for, mop=@mop
                    WHERE portal = @portal AND code = @code
                    """, p, tx);
                updated++;
            }
            else
            {
                await conn.ExecuteAsync("""
                    INSERT INTO dbo.mop_data (brand, portal, code_type, code, sku_code, mop_for, mop)
                    VALUES (@brand, @portal, @code_type, @code, @sku_code, @mop_for, @mop)
                    """, p, tx);
                inserted++;
            }
            seen.Add(key);
        }
        await tx.CommitAsync();

        return Results.Json(new
        {
            total_rows_in_file = rows.Count,
            inserted,
            updated,
            skipped_duplicates_or_invalid = skipped,
        }, Json.Options);
    }

    // ------------------------------------------------------------------ inventory

    private static async Task<IResult> UploadInventoryAsync(HttpRequest request, Db db)
    {
        var rows = await ReadUploadAsync(request);
        if (rows.Count > 0 && !ExcelService.HasAnyAlias(rows[0].Keys, Constants.InventorySkuAliases))
            throw new ApiException(400, "Missing required SKU column");

        await using var conn = await db.OpenAsync();
        await using var tx = conn.BeginTransaction();
        var existing = new Dictionary<(string, string, string), int>();
        foreach (var r in await Db.QueryRowsAsync(conn, "SELECT id, sku_code, batch, shelf FROM dbo.inventory_data", tx: tx))
            existing[(r.Str("sku_code") ?? "", r.Str("batch") ?? "", r.Str("shelf") ?? "")] = Convert.ToInt32(r.Get("id"));

        var defs = Constants.InventoryFieldDefs;
        var setClause = string.Join(", ", defs.Select(d => $"{d.Column} = @{d.Column}"));
        var insertColumns = new[] { "sku_code" }.Concat(defs.Select(d => d.Column)).ToList();
        var insertSql = $"INSERT INTO dbo.inventory_data ({string.Join(", ", insertColumns)}) OUTPUT INSERTED.id " +
                        $"VALUES ({string.Join(", ", insertColumns.Select(c => "@" + c))})";

        int inserted = 0, updated = 0, skipped = 0;
        foreach (var row in rows)
        {
            try
            {
                var skuCode = ExcelService.GetText(row, Constants.InventorySkuAliases);
                if (skuCode.Length == 0) { skipped++; continue; }

                var values = new Dictionary<string, object?>();
                foreach (var d in defs) values[d.Column] = ExcelService.ParseFieldValue(ExcelService.GetValue(row, d.Aliases), d.Kind);
                var batch = values["batch"] as string ?? "";
                var shelf = values["shelf"] as string ?? "";
                var key = (skuCode, batch, shelf);

                if (existing.TryGetValue(key, out var id))
                {
                    var p = Db.Params(values);
                    p.Add("id", id);
                    await conn.ExecuteAsync($"UPDATE dbo.inventory_data SET {setClause} WHERE id = @id", p, tx);
                    updated++;
                }
                else
                {
                    var p = Db.Params(values);
                    p.Add("sku_code", skuCode);
                    existing[key] = await conn.ExecuteScalarAsync<int>(insertSql, p, tx);
                    inserted++;
                }
            }
            catch (Exception)
            {
                // One bad row is skipped, not fatal (as before).
                skipped++;
            }
        }
        await tx.CommitAsync();
        return Results.Json(new { total_rows_in_file = rows.Count, inserted, updated, skipped_invalid = skipped }, Json.Options);
    }

    // ------------------------------------------------------------------ SAP ZFG master data

    private static string[] ZfgAliases(string column) =>
        column == "sku" ? Constants.LatestZfgSkuAliases : [column.Replace("_", " ").ToUpperInvariant()];

    private static async Task<IResult> UploadLatestZfgAsync(HttpRequest request, Db db)
    {
        var rows = await ReadUploadAsync(request);
        if (rows.Count > 0 && !ExcelService.HasAnyAlias(rows[0].Keys, Constants.LatestZfgSkuAliases))
            throw new ApiException(400, "Missing required SKU column");

        await using var conn = await db.OpenAsync();
        await using var tx = conn.BeginTransaction();
        var existing = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var r in await Db.QueryRowsAsync(conn, "SELECT id, sku FROM dbo.latest_zfg", tx: tx))
            if (r.Str("sku") is { } s) existing[s] = Convert.ToInt32(r.Get("id"));

        var defs = Constants.LatestZfgFieldDefs.Where(d => d.Column != "sku").ToList();
        var setClause = string.Join(", ", defs.Select(d => $"{d.Column} = @{d.Column}"));
        var insertColumns = new[] { "sku" }.Concat(defs.Select(d => d.Column)).ToList();
        var insertSql = $"INSERT INTO dbo.latest_zfg ({string.Join(", ", insertColumns)}) OUTPUT INSERTED.id " +
                        $"VALUES ({string.Join(", ", insertColumns.Select(c => "@" + c))})";

        int inserted = 0, updated = 0, skipped = 0;
        foreach (var row in rows)
        {
            try
            {
                var sku = ExcelService.GetText(row, Constants.LatestZfgSkuAliases);
                if (sku.Length == 0) { skipped++; continue; }

                var values = new Dictionary<string, object?>();
                foreach (var d in defs) values[d.Column] = ExcelService.ParseFieldValue(ExcelService.GetValue(row, ZfgAliases(d.Column)), d.Kind);

                if (existing.TryGetValue(sku, out var id))
                {
                    var p = Db.Params(values);
                    p.Add("id", id);
                    await conn.ExecuteAsync($"UPDATE dbo.latest_zfg SET {setClause} WHERE id = @id", p, tx);
                    updated++;
                }
                else
                {
                    var p = Db.Params(values);
                    p.Add("sku", sku);
                    existing[sku] = await conn.ExecuteScalarAsync<int>(insertSql, p, tx);
                    inserted++;
                }
            }
            catch (Exception)
            {
                // One bad row is skipped, not fatal (as before).
                skipped++;
            }
        }
        await tx.CommitAsync();
        return Results.Json(new { total_rows_in_file = rows.Count, inserted, updated, skipped_invalid = skipped }, Json.Options);
    }
}
