using System.Data.Common;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Migration;

namespace eQuantic.Core.Data.MySql;

/// <summary>
///     MySQL and MariaDB commit each statement of DDL by itself, and have no <c>CREATE INDEX IF NOT EXISTS</c> that both
///     take, nor one that tells whether the index is the same.
/// </summary>
internal sealed class MySqlRepeatableSteps(SqlDialect dialect) : SqlRepeatableSteps
{
    private const string Probe = "_migrations_index";

    /// <inheritdoc />
    /// <remarks>
    ///     The server is the one that says so: the index is created on an empty copy of the table, and is the same when what
    ///     that adds to the copy's definition is in the table's too. The server rewrites a filter's text, and an old MariaDB
    ///     drops a key's direction; both definitions come out of it alike.
    /// </remarks>
    public override async Task<bool> HasIndexAsync(RelationalMigrationExecutionContext context, string table, string name,
        Func<string, string> createIndex, CancellationToken cancellationToken)
    {
        await using (var named = context.CreateCommand(
                         "SELECT COUNT(*) FROM information_schema.statistics " +
                         "WHERE table_schema = database() AND table_name = @p0 AND index_name = @p1"))
        {
            Bind(named, "p0", table);
            Bind(named, "p1", name);
            if (Convert.ToInt64(await named.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) == 0)
            {
                return false;
            }
        }

        // Of its columns alone, so that it takes no index the table has, and of a partitioned table too. With a key of its
        // own, which a server may ask of every table.
        var probe = dialect.Quote(Probe);
        await ExecuteAsync(context, $"DROP TEMPORARY TABLE IF EXISTS {probe}", cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(context,
            $"CREATE TEMPORARY TABLE {probe} ({dialect.Quote("_")} int DEFAULT 0 PRIMARY KEY) ENGINE=InnoDB " +
            $"SELECT * FROM {dialect.Quote(table)} LIMIT 0", cancellationToken).ConfigureAwait(false);
        var empty = await DefinitionAsync(context, probe, cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(context, createIndex(probe), cancellationToken).ConfigureAwait(false);
        var declared = await DefinitionAsync(context, probe, cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(context, $"DROP TEMPORARY TABLE {probe}", cancellationToken).ConfigureAwait(false);

        declared.ExceptWith(empty);
        return declared.IsSubsetOf(await DefinitionAsync(context, dialect.Quote(table), cancellationToken).ConfigureAwait(false));
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Both engines take the reference with <c>foreign_key_checks</c> off, and hold the table to it once the other one
    ///     exists. The setting is the session's: it goes back to what it was, also when the statement fails, or whoever gets
    ///     the connection from the pool next would write without its foreign keys.
    /// </remarks>
    public override async Task CreateReferencingTableAsync(RelationalMigrationExecutionContext context, string createTable,
        CancellationToken cancellationToken)
    {
        await using var setting = context.CreateCommand("SELECT @@foreign_key_checks");
        if (Convert.ToInt64(await setting.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) == 0)
        {
            await ExecuteAsync(context, createTable, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await ExecuteAsync(context, "SET foreign_key_checks = 0", cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(context, createTable, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                await ExecuteAsync(context, "SET foreign_key_checks = 1", CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception lost) when (lost is DbException or InvalidOperationException)
            {
                // The session is gone, and the setting with it: what is reported is why the table was not created.
            }

            throw;
        }

        await ExecuteAsync(context, "SET foreign_key_checks = 1", CancellationToken.None).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task<IReadOnlyList<(string Table, string Principal)>> DanglingReferencesAsync(
        RelationalMigrationExecutionContext context, CancellationToken cancellationToken)
    {
        await using var command = context.CreateCommand(
            """
            SELECT r.table_name, r.referenced_table_name
            FROM information_schema.referential_constraints r
            WHERE r.constraint_schema = database() AND NOT EXISTS (
              SELECT 1 FROM information_schema.tables t
              WHERE t.table_schema = r.unique_constraint_schema AND t.table_name = r.referenced_table_name AND t.table_type <> 'VIEW')
            ORDER BY r.table_name, r.referenced_table_name
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var dangling = new List<(string, string)>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            dangling.Add((reader.GetString(0), reader.GetString(1)));
        }

        return dangling;
    }

    /// <summary>The lines of the table's definition, as the server writes it: one for each column, index and constraint.</summary>
    private static async Task<HashSet<string>> DefinitionAsync(RelationalMigrationExecutionContext context, string quotedTable,
        CancellationToken cancellationToken)
    {
        await using var command = context.CreateCommand($"SHOW CREATE TABLE {quotedTable}");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return reader.GetString(1).Split('\n').Select(line => line.TrimEnd(',')).ToHashSet(StringComparer.Ordinal);
    }

    private static void Bind(DbCommand command, string name, string value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static async Task ExecuteAsync(RelationalMigrationExecutionContext context, string sql, CancellationToken cancellationToken)
    {
        await using var command = context.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
