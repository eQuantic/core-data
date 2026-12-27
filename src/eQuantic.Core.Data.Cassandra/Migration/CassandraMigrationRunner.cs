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
    /// <remarks>
    ///     A run that loses the lock (<see cref="INamedLock.Lost" />) stops before its next step, and records nothing more
    ///     (see <see cref="MigrationRun" />).
    /// </remarks>
    /// <exception cref="InvalidOperationException">The run lost the migrations' lock, and stopped.</exception>
    public Task<int> RunAsync(CancellationToken cancellationToken = default) =>
        MigrationRun.RunAsync(_executor, _history, () => MigrationDiscovery.Pending(_assemblies, _source), _locks, LockName, cancellationToken);
}
