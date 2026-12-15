using System.Reflection;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Repository;

namespace eQuantic.Core.Data.Cassandra.Migration;

/// <summary>
///     Discovers the <see cref="Data.Migration.Migration" /> types marked with <see cref="MigrationAttribute" />
///     across the supplied assemblies, orders them by timestamp, skips the ones already recorded in the
///     <see cref="IMigrationHistory" />, and applies the rest in order through the <see cref="IMigrationExecutor" />
///     — recording each as it succeeds. Safe to call on every startup.
/// </summary>
public sealed class CassandraMigrationRunner : IMigrationRunner
{
    private readonly IMigrationExecutor _executor;
    private readonly IMigrationHistory _history;
    private readonly IReadOnlyList<Assembly> _assemblies;
    private readonly MigrationSource? _source;
    private readonly ILockingUnitOfWork? _locks;

    /// <summary>The named lock a run holds: every runner over the database takes the same one.</summary>
    internal const string LockName = "eQuantic.Core.Data.Migrations";

    /// <summary>Initializes the runner.</summary>
    /// <param name="executor">Applies each migration's declared operations.</param>
    /// <param name="history">Tracks which migrations have already run.</param>
    /// <param name="assemblies">The assemblies scanned for migrations.</param>
    public CassandraMigrationRunner(IMigrationExecutor executor, IMigrationHistory history, IEnumerable<Assembly> assemblies,
        MigrationSource? source = null)
    {
        _executor = executor;
        _history = history;
        _assemblies = assemblies.Distinct().ToArray();
        _source = source;
    }

    /// <summary>Initializes a runner that holds the database's named lock while it runs.</summary>
    /// <param name="executor">Applies each migration's declared operations.</param>
    /// <param name="history">Tracks which migrations have already run.</param>
    /// <param name="assemblies">The assemblies scanned for migrations.</param>
    /// <param name="source">The migrations registered by name, if any.</param>
    /// <param name="locks">
    ///     Holds the named lock from before the run reads the history until its last migration is recorded, so runners
    ///     started together apply each migration once.
    /// </param>
    public CassandraMigrationRunner(IMigrationExecutor executor, IMigrationHistory history, IEnumerable<Assembly> assemblies,
        MigrationSource? source, ILockingUnitOfWork? locks)
        : this(executor, history, assemblies, source) =>
        _locks = locks;

    /// <inheritdoc />
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        // Held until the last migration is recorded: a runner started alongside waits, then finds nothing pending.
        var held = _locks is null
            ? null
            : await _locks.AcquireLockAsync(LockName, Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        try
        {
            return await RunUnderLockAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (held is not null)
            {
                await held.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<int> RunUnderLockAsync(CancellationToken cancellationToken)
    {
        await _history.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);

        var pending = Discover();
        if (pending.Count == 0)
        {
            return 0;
        }

        var applied = new HashSet<string>(await _history.GetAppliedIdsAsync(cancellationToken).ConfigureAwait(false));

        var count = 0;
        foreach (var (attribute, migration) in pending)
        {
            if (applied.Contains(attribute.Id))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();

            var builder = new MigrationBuilder();
            migration.Up(builder);
            MigrationBaseline.Check(attribute, builder.Operations);

            await _executor.ApplyAsync(builder.Operations, cancellationToken).ConfigureAwait(false);
            await _history
                .RecordAsync(new AppliedMigration(attribute.Id, attribute.Title, attribute.Date, DateTime.UtcNow), cancellationToken)
                .ConfigureAwait(false);

            count++;
        }

        return count;
    }

    private IReadOnlyList<(MigrationAttribute Attribute, Data.Migration.Migration Instance)> Discover() =>
        MigrationDiscovery.Pending(_assemblies, _source);
}
