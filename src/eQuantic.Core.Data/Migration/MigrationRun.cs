using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using eQuantic.Core.Data.Repository;

namespace eQuantic.Core.Data.Migration;

/// <summary>
///     A run of the migrations over a store whose named locks are leases, one runner at a time: it holds the migrations'
///     lock from before it reads the history until its last migration is recorded, so a runner started alongside waits, then
///     finds nothing pending. Shared by the document stores' runners; not meant to be called directly.
///     <para>
///         A lease can be lost while the run is at work: the store did not renew it in time, and the runner that waited may
///         hold the lock already (<see cref="INamedLock.Lost" />). The run stops there, as it does when its caller cancels
///         it: the step under way sees its token cancelled, no other step starts, and the migration is not recorded, even
///         when its last step finished. Otherwise the two runs would change the same data at once, and a migration the next
///         runner is still applying would be recorded as applied.
///     </para>
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class MigrationRun
{
    /// <summary>Applies the pending migrations, in order, and records each one once it is applied.</summary>
    /// <param name="executor">Applies each migration's declared operations.</param>
    /// <param name="history">Tracks which migrations have already run.</param>
    /// <param name="discover">Finds the migrations, in the order they run.</param>
    /// <param name="locks">Holds the migrations' lock while they run, or <c>null</c> to run without one.</param>
    /// <param name="lockName">The lock's name.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>How many migrations were applied.</returns>
    /// <exception cref="InvalidOperationException">The run lost the migrations' lock, and stopped.</exception>
    public static async Task<int> RunAsync(IMigrationExecutor executor, IMigrationHistory history,
        Func<IReadOnlyList<(MigrationAttribute Attribute, Migration Instance)>> discover, ILockingUnitOfWork? locks, string lockName,
        CancellationToken cancellationToken)
    {
        var held = locks is null
            ? null
            : await locks.AcquireLockAsync(lockName, Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        try
        {
            return await RunUnderLockAsync(executor, history, discover, held?.Lost ?? CancellationToken.None, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (held is not null)
            {
                await held.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<int> RunUnderLockAsync(IMigrationExecutor executor, IMigrationHistory history,
        Func<IReadOnlyList<(MigrationAttribute Attribute, Migration Instance)>> discover, CancellationToken lost,
        CancellationToken cancellationToken)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lost);
        var stop = stopping.Token;
        MigrationAttribute? applying = null;
        try
        {
            await history.EnsureCreatedAsync(stop).ConfigureAwait(false);

            var pending = discover();
            if (pending.Count == 0)
            {
                return 0;
            }

            var applied = new HashSet<string>(await history.GetAppliedIdsAsync(stop).ConfigureAwait(false));

            var count = 0;
            foreach (var (attribute, migration) in pending)
            {
                if (applied.Contains(attribute.Id))
                {
                    continue;
                }

                stop.ThrowIfCancellationRequested();

                var builder = new MigrationBuilder();
                migration.Up(builder);
                MigrationBaseline.Check(attribute, builder.Operations);

                applying = attribute;
                await executor.ApplyAsync(builder.Operations, stop).ConfigureAwait(false);

                // Applied from the first step to the last under the lock, or not recorded. Once it was, losing the lock does
                // not cut the record short: only the caller does.
                lost.ThrowIfCancellationRequested();
                await history
                    .RecordAsync(new AppliedMigration(attribute.Id, attribute.Title, attribute.Date, DateTime.UtcNow), cancellationToken)
                    .ConfigureAwait(false);
                applying = null;

                count++;
            }

            return count;
        }
        catch (OperationCanceledException stopped) when (lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                "The run lost the migrations' lock: its lease was not renewed in time, so another runner may hold it by now. " +
                (applying is null
                    ? "It stopped between two migrations, and those it applied are recorded."
                    : $"It stopped while it applied '{applying.Title}' ({applying.Id}), which it did not record.") +
                " The next run applies what is not recorded, from its first step.", stopped);
        }
    }
}
