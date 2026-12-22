using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;

namespace MopTracker.Api.Infrastructure;

/// <summary>A database row as an ordered column → value map. Serialized to JSON with the column
/// names unchanged, exactly like the FastAPI backend's <c>dict(row._mapping)</c>.</summary>
public sealed class Row : Dictionary<string, object?>
{
    public Row() : base(StringComparer.Ordinal) { }
    public Row(IDictionary<string, object?> source) : base(source, StringComparer.Ordinal) { }

    public object? Get(string key) => TryGetValue(key, out var v) ? v : null;
    public string? Str(string key) => Get(key)?.ToString();
    public double? Num(string key) => Get(key) switch
    {
        null => null,
        double d => d,
        float f => f,
        decimal m => (double)m,
        int i => i,
        long l => l,
        short s => s,
        byte b => b,
        _ => null,
    };
}

public sealed class Db(AppSettings settings)
{
    public async Task<SqlConnection> OpenAsync()
    {
        var conn = new SqlConnection(settings.Database.ConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    public async Task<List<Row>> QueryRowsAsync(string sql, object? param = null, IDbTransaction? tx = null, SqlConnection? conn = null)
    {
        if (conn is not null) return await QueryRowsAsync(conn, sql, param, tx);
        await using var c = await OpenAsync();
        return await QueryRowsAsync(c, sql, param, tx);
    }

    public static async Task<List<Row>> QueryRowsAsync(SqlConnection conn, string sql, object? param = null, IDbTransaction? tx = null)
    {
        var rows = await conn.QueryAsync(sql, param, tx, commandTimeout: 300);
        return rows.Select(r => new Row((IDictionary<string, object?>)r)).ToList();
    }

    public async Task<Row?> QueryRowAsync(string sql, object? param = null)
    {
        var rows = await QueryRowsAsync(sql, param);
        return rows.FirstOrDefault();
    }

    public async Task<T?> ScalarAsync<T>(string sql, object? param = null)
    {
        await using var c = await OpenAsync();
        return await c.ExecuteScalarAsync<T>(sql, param, commandTimeout: 300);
    }

    public async Task<int> ExecuteAsync(string sql, object? param = null)
    {
        await using var c = await OpenAsync();
        return await c.ExecuteAsync(sql, param, commandTimeout: 300);
    }

    /// <summary>Turns a column → value map into Dapper parameters (for dynamic column lists).</summary>
    public static DynamicParameters Params(IEnumerable<KeyValuePair<string, object?>> values)
    {
        var p = new DynamicParameters();
        foreach (var (k, v) in values)
        {
            if (v is string s) p.Add(k, s, DbType.String, size: s.Length > 4000 ? -1 : 4000);
            else p.Add(k, v);
        }
        return p;
    }
}
