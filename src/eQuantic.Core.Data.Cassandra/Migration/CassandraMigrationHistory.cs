using eQuantic.Core.Data.Migration;
using global::Cassandra;

namespace eQuantic.Core.Data.Cassandra.Migration;

/// <summary>
///     Tracks applied migrations in a dedicated Cassandra table (<c>schema_migrations</c> by default), keyed by the
///     migration's stable <see cref="MigrationAttribute.Id" />. Cassandra forbids a leading underscore in an
///     unquoted identifier, so the table cannot use the <c>_migrations</c> name other providers do.
/// </summary>
public sealed class CassandraMigrationHistory : IMigrationHistory
{
    /// <summary>The default history table name.</summary>
    public const string DefaultTableName = "schema_migrations";

    private readonly ISession _session;
    private readonly string _tableName;
    private readonly CassandraMigrationOptions? _options;

    /// <summary>Initializes the history over a session, with the default <see cref="CassandraMigrationOptions" />.</summary>
    /// <param name="session">The session.</param>
    /// <param name="tableName">The history table name; defaults to <see cref="DefaultTableName" />.</param>
    public CassandraMigrationHistory(ISession session, string? tableName = null)
        : this(session, tableName, null)
    {
    }

    /// <summary>Initializes the history over a session.</summary>
    /// <param name="session">The session.</param>
    /// <param name="tableName">The history table name, or <c>null</c> for <see cref="DefaultTableName" />.</param>
    /// <param name="options">How its statements run, or <c>null</c> for the defaults.</param>
    public CassandraMigrationHistory(ISession session, string? tableName, CassandraMigrationOptions? options)
    {
        _session = session;
        _tableName = tableName ?? DefaultTableName;
        _options = options;
    }

    /// <inheritdoc />
    public Task EnsureCreatedAsync(CancellationToken cancellationToken = default) =>
        ExecuteAsync($"CREATE TABLE IF NOT EXISTS {_tableName} (id text PRIMARY KEY, title text, date timestamp, appliedat timestamp)");

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<string>> GetAppliedIdsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var rows = await ExecuteAsync($"SELECT id FROM {_tableName}").ConfigureAwait(false);
            return rows.Select(row => row.GetValue<string>("id")).ToList();
        }
        catch (InvalidQueryException missing) when (IsMissingTable(missing))
        {
            return [];
        }
    }

    /// <summary>
    ///     Whether the server refused the query because the table is not there. CQL has one code for every invalid query, so
    ///     its message is what tells them apart: <c>unconfigured table</c> up to Cassandra 4.0, <c>does not exist</c> after.
    /// </summary>
    private static bool IsMissingTable(InvalidQueryException exception) =>
        exception.Message.Contains("unconfigured table", StringComparison.OrdinalIgnoreCase)
        || exception.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public Task RecordAsync(AppliedMigration migration, CancellationToken cancellationToken = default) =>
        ExecuteAsync($"INSERT INTO {_tableName} (id, title, date, appliedat) VALUES (?, ?, ?, ?)",
            migration.Id, migration.Title, migration.Date, migration.AppliedAt);

    private Task<RowSet> ExecuteAsync(string cql, params object?[] values) =>
        CassandraMigrationStatements.ExecuteAsync(_session, _options, cql, values);
}
