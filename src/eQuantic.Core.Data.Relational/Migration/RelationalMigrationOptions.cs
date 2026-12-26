using System.Data.Common;

namespace eQuantic.Core.Data.Relational.Migration;

/// <summary>
///     Tunes how migrations run on PostgreSQL, SQL Server, MySQL and MariaDB. Register one instance as a singleton
///     (<c>services.AddSingleton(new RelationalMigrationOptions { CommandTimeout = TimeSpan.FromHours(1) })</c>); without
///     one, the default below applies.
/// </summary>
public sealed class RelationalMigrationOptions
{
    /// <summary>What a migration's command waits at least, when the application does not say.</summary>
    private static readonly TimeSpan Default = TimeSpan.FromMinutes(10);

    private TimeSpan? _commandTimeout;

    /// <summary>
    ///     How long each command of a migration may take, whatever the connection string gives a query. Unset (the default),
    ///     it is 10 minutes, or the connection string's command timeout when that is longer. Set, it stands as it is, in
    ///     whole seconds (part of one counts as one); <see cref="Timeout.InfiniteTimeSpan" /> is no limit.
    ///     <para>
    ///         The work of a migration grows with the table: an index over some millions of rows takes longer than the 30
    ///         seconds a connection string gives by default, and would fail on every run. It has a limit all the same,
    ///         because a step that waits for a table another session holds keeps every query behind it waiting too.
    ///     </para>
    ///     <para>
    ///         It covers the migration's steps and what they read of the catalogue, its history, each attempt at the lock a
    ///         run holds (not the wait for another run to end, which has no limit), and the commands a <c>Run</c> step makes
    ///         with <see cref="RelationalMigrationExecutionContext.CreateCommand" />.
    ///     </para>
    /// </summary>
    public TimeSpan? CommandTimeout
    {
        get => _commandTimeout;
        set
        {
            // The drivers take whole seconds, read zero as no limit, and count milliseconds in an int.
            if (value is { } timeout && timeout != Timeout.InfiniteTimeSpan
                && (timeout < TimeSpan.FromSeconds(1) || timeout.TotalSeconds > int.MaxValue / 1000))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value,
                    $"A migration's command timeout is between a second and {TimeSpan.FromSeconds(int.MaxValue / 1000)}, or Timeout.InfiniteTimeSpan.");
            }

            _commandTimeout = value;
        }
    }

    /// <summary>A command of a migration on an open connection, inside its transaction when there is one, with its timeout.</summary>
    /// <param name="options">The application's options, or <c>null</c> for the default.</param>
    /// <param name="connection">The open connection.</param>
    /// <param name="transaction">The migration's transaction, or <c>null</c>.</param>
    /// <param name="sql">The SQL text.</param>
    internal static DbCommand CreateCommand(RelationalMigrationOptions? options, DbConnection connection, DbTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        if (options?.CommandTimeout is { } stated)
        {
            command.CommandTimeout = stated == Timeout.InfiniteTimeSpan ? 0 : (int)Math.Ceiling(stated.TotalSeconds);
        }
        else if (command.CommandTimeout != 0 && command.CommandTimeout < Default.TotalSeconds)
        {
            // A command starts with the connection string's timeout, zero being no limit.
            command.CommandTimeout = (int)Default.TotalSeconds;
        }

        return command;
    }
}
