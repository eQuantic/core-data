namespace eQuantic.Core.Data.Cassandra.Migration;

/// <summary>
///     Tunes how migrations run on Cassandra. Register one instance as a singleton
///     (<c>services.AddSingleton(new CassandraMigrationOptions { StatementTimeout = TimeSpan.FromMinutes(5) })</c>);
///     without one, the default below applies.
/// </summary>
public sealed class CassandraMigrationOptions
{
    private TimeSpan _statementTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    ///     How long the client waits for the answer to each statement of a migration, whatever read timeout the session was
    ///     built with: 2 minutes by default. A loaded cluster takes longer over a schema change than the 12 seconds the
    ///     driver waits for a query, and a client that stops waiting stops nothing: the cluster goes on and applies the
    ///     change, while the run fails without recording the migration.
    ///     <para>
    ///         It covers the migration's steps, its history, and the other schema changes the provider makes: the keyspace
    ///         <c>AddCassandraSession</c> creates, and the tables of the named locks and the sequences. A <c>Run</c> step's
    ///         statement takes it when it is executed with <see cref="CassandraMigrationExecutionContext.ExecuteAsync" />.
    ///     </para>
    /// </summary>
    public TimeSpan StatementTimeout
    {
        get => _statementTimeout;
        set
        {
            // The driver counts whole milliseconds in an int, and reads zero as "the session's own".
            if (value < TimeSpan.FromMilliseconds(1) || value.TotalMilliseconds > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value,
                    $"A statement's timeout is between a millisecond and {TimeSpan.FromMilliseconds(int.MaxValue)}.");
            }

            _statementTimeout = value;
        }
    }
}
