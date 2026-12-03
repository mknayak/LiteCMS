using System.Data.Common;
using System.Reflection;

namespace LiteCMS.Repository.PostgreSql;

/// <summary>Applies embedded Migrations/*.sql in name order, once each, under an advisory lock.</summary>
public static class Migrator
{
    public static IReadOnlyList<(string Name, string Sql)> Scripts()
    {
        var asm = typeof(Migrator).Assembly;
        return asm.GetManifestResourceNames()
            .Where(n => n.EndsWith(".sql", StringComparison.Ordinal) && n.Contains(".Migrations.", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal)
            .Select(n =>
            {
                using var s = asm.GetManifestResourceStream(n)!;
                using var reader = new StreamReader(s);
                var shortName = n[(n.IndexOf(".Migrations.", StringComparison.Ordinal) + ".Migrations.".Length)..];
                return (shortName, reader.ReadToEnd());
            })
            .ToList();
    }

    public static async Task<IReadOnlyList<string>> MigrateAsync(DbDataSource dataSource, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await Exec(conn, null, "SELECT pg_advisory_lock(727001)", ct);
        var applied = new List<string>();
        try
        {
            await Exec(conn, null, "CREATE TABLE IF NOT EXISTS schema_migrations (name text PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now())", ct);
            var done = new HashSet<string>();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT name FROM schema_migrations";
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) done.Add(r.GetString(0));
            }
            foreach (var (name, sql) in Scripts())
            {
                if (done.Contains(name)) continue;
                await using var tx = await conn.BeginTransactionAsync(ct);
                await Exec(conn, tx, sql, ct);
                await Exec(conn, tx, $"INSERT INTO schema_migrations (name) VALUES ('{name.Replace("'", "''")}')", ct);
                await tx.CommitAsync(ct);
                applied.Add(name);
            }
        }
        finally
        {
            await Exec(conn, null, "SELECT pg_advisory_unlock(727001)", CancellationToken.None);
        }
        return applied;
    }

    private static async Task Exec(DbConnection conn, DbTransaction? tx, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
