using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Text;
using LiteCMS.Core;

namespace LiteCMS.Repository.PostgreSql;

/// <summary>
/// Thin ADO.NET helper over one connection + transaction. Codes against System.Data.Common so this
/// library has no driver dependency; the host supplies an NpgsqlDataSource as DbDataSource.
/// Parameters come from an anonymous object: new { id, site_id = x } → @id, @site_id.
/// </summary>
internal sealed class Db(DbConnection connection, DbTransaction transaction)
{
    public DbConnection Connection { get; } = connection;
    public DbTransaction Transaction { get; } = transaction;

    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> PropCache = new();

    public DbCommand Command(string sql, object? args)
    {
        var cmd = Connection.CreateCommand();
        cmd.Transaction = Transaction;
        cmd.CommandText = sql;
        if (args is null) return cmd;
        foreach (var p in PropCache.GetOrAdd(args.GetType(), t => t.GetProperties()))
        {
            var prm = cmd.CreateParameter();
            prm.ParameterName = p.Name;
            var value = p.GetValue(args);
            var type = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
            if (type == typeof(string)) prm.DbType = DbType.String;
            else if (type == typeof(DateTimeOffset)) { prm.DbType = DbType.DateTimeOffset; if (value is DateTimeOffset d) value = d.ToUniversalTime(); }
            else if (type == typeof(int)) prm.DbType = DbType.Int32;
            else if (type == typeof(long)) prm.DbType = DbType.Int64;
            else if (type == typeof(bool)) prm.DbType = DbType.Boolean;
            prm.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(prm);
        }
        return cmd;
    }

    public async Task<int> ExecAsync(string sql, object? args, CancellationToken ct)
    {
        await using var cmd = Command(sql, args);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<T?> ScalarAsync<T>(string sql, object? args, CancellationToken ct)
    {
        await using var cmd = Command(sql, args);
        var v = await cmd.ExecuteScalarAsync(ct);
        return v is null or DBNull ? default : (T)Convert.ChangeType(v, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
    }

    public async Task<List<T>> QueryAsync<T>(string sql, object? args, Func<DbDataReader, T> map, CancellationToken ct)
    {
        await using var cmd = Command(sql, args);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<T>();
        while (await r.ReadAsync(ct)) list.Add(map(r));
        return list;
    }

    public async Task<T?> FirstAsync<T>(string sql, object? args, Func<DbDataReader, T> map, CancellationToken ct) where T : class =>
        (await QueryAsync(sql, args, map, ct)).FirstOrDefault();
}

internal static class ReaderExtensions
{
    public static string Str(this DbDataReader r, string col) => r.GetString(r.GetOrdinal(col));
    public static string? StrN(this DbDataReader r, string col)
    {
        var i = r.GetOrdinal(col);
        return r.IsDBNull(i) ? null : r.GetString(i);
    }
    public static int Int(this DbDataReader r, string col) => r.GetInt32(r.GetOrdinal(col));
    public static long Long(this DbDataReader r, string col) => r.GetInt64(r.GetOrdinal(col));
    public static bool Bool(this DbDataReader r, string col) => r.GetBoolean(r.GetOrdinal(col));
    public static DateTimeOffset Dto(this DbDataReader r, string col) => r.GetFieldValue<DateTimeOffset>(r.GetOrdinal(col));
    public static DateTimeOffset? DtoN(this DbDataReader r, string col)
    {
        var i = r.GetOrdinal(col);
        return r.IsDBNull(i) ? null : r.GetFieldValue<DateTimeOffset>(i);
    }
    public static string[] Arr(this DbDataReader r, string col)
    {
        var i = r.GetOrdinal(col);
        return r.IsDBNull(i) ? [] : r.GetFieldValue<string[]>(i);
    }
}

/// <summary>Enum ↔ snake_case text, matching the CHECK constraints in the schema.</summary>
internal static class Enums
{
    public static string Snake<T>(T value) where T : struct, Enum
    {
        var s = value.ToString();
        var sb = new StringBuilder(s.Length + 4);
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsUpper(s[i]) && i > 0) sb.Append('_');
            sb.Append(char.ToLowerInvariant(s[i]));
        }
        return sb.ToString();
    }

    public static T Parse<T>(string snake) where T : struct, Enum =>
        Enum.Parse<T>(snake.Replace("_", ""), ignoreCase: true);
}
