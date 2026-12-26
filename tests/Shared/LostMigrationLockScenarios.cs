using System.Collections.Concurrent;
using eQuantic.Core.Data.Migration;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.TestInfrastructure;

/// <summary>
///     A migration whose steps each runner of a test states for itself. It declares none unless one does: the assembly scan
///     of every test database finds it too, and records it empty.
/// </summary>
[Migration("Outlives its lock", 2026, 12, 26, 0, 0, 1)]
public sealed class OutlivesItsLockMigration : Data.Migration.Migration
{
    internal static readonly AsyncLocal<Action<IMigrationBuilder>?> Steps = new();

    public override void Up(IMigrationBuilder migration) => Steps.Value?.Invoke(migration);
}

/// <summary>
///     What a run does when it loses the migrations' lock, on the stores that hold it as a lease. The lease is lost for
///     real: the server is paused for longer than it lasts, so no renewal is answered in time, and the runner waiting for
///     the lock takes it once the server is back.
/// </summary>
/// <param name="scope">A new scope over the test's database: a runner of its own, on a two-second lease.</param>
/// <param name="stall">Pauses the server for a while. It has stopped when this returns, and disposing the answer waits for it to resume.</param>
/// <param name="step">A step that asks the server for something.</param>
internal sealed class LostMigrationLockScenarios(Func<IServiceScope> scope, Func<TimeSpan, Task<IAsyncDisposable>> stall,
    Action<IMigrationBuilder> step)
{
    /// <summary>The lease the runners' lock is held for.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan Outage = Lease * 2.5;

    /// <summary>
    ///     The run stops before its next step: the runner that took the lock meanwhile applies the migration, from the first
    ///     step to the last, and nothing of the run that lost it comes in between.
    /// </summary>
    public async Task TheRunStopsBeforeItsNextStep()
    {
        var steps = new ConcurrentQueue<string>();
        var stalled = new TaskCompletionSource<IAsyncDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = OutcomeAsync(migration =>
        {
            migration.Run(async (_, _) =>
            {
                steps.Enqueue("first: started");
                stalled.SetResult(await stall(Outage));
            });
            step(migration);
            migration.Run((_, _) => Done(steps, "first: went on"));
        });
        await Task.WhenAny(stalled.Task, first).ConfigureAwait(false); // Not on NUnit's context, which would go on inside the step.
        Assert.That(stalled.Task.IsCompletedSuccessfully, $"the first run never got to its step: {(first.IsCompleted ? (await first).Failure : null)}");
        var outage = await stalled.Task;
        var second = OutcomeAsync(migration =>
        {
            migration.Run((_, _) => Done(steps, "second: started"));
            step(migration);
            migration.Run((_, _) => Done(steps, "second: went on"));
        });
        await outage.DisposeAsync();
        var (lost, took) = (await first, await second); // Both over before anything is asserted, and the database goes.

        AssertStopped(lost);
        Assert.That(took, Is.EqualTo(new Outcome(1, null)), "the runner that waited took the lock, and applied the migration");
        Assert.That(steps, Is.EqualTo(new[] { "first: started", "second: started", "second: went on" }));
        Assert.That(await AppliedAsync(), Has.Count.EqualTo(1));
    }

    /// <summary>
    ///     A migration whose last step outlived the lock is not recorded, even though every step ran: another runner may have
    ///     run some of them again meanwhile. The next run applies it.
    /// </summary>
    public async Task TheRunRecordsNothing()
    {
        var lost = await OutcomeAsync(migration => migration.Run(async (_, _) =>
        {
            await using (await stall(Outage))
            {
            }
        }));
        var recorded = await AppliedAsync();

        AssertStopped(lost);
        Assert.That(recorded, Is.Empty);
        Assert.That(await OutcomeAsync(step), Is.EqualTo(new Outcome(1, null)), "a later run applies it");
        Assert.That(await AppliedAsync(), Has.Count.EqualTo(1));
    }

    /// <summary>A step still at work when the lock is lost is told so by its token, and the run ends with it.</summary>
    public async Task TheStepUnderWayIsToldToStop()
    {
        IAsyncDisposable? outage = null;
        var told = false;
        var lost = await OutcomeAsync(migration => migration.Run(async (_, cancellationToken) =>
        {
            outage = await stall(Outage);
            await Task.WhenAny(Task.Delay(Outage * 4, cancellationToken)); // Work that goes on for as long as it may.
            told = cancellationToken.IsCancellationRequested;
        }));
        await outage!.DisposeAsync();

        Assert.That(told, Is.True);
        AssertStopped(lost);
        Assert.That(await AppliedAsync(), Is.Empty);
    }

    private static void AssertStopped(Outcome run)
    {
        Assert.That(run.Failure, Is.InstanceOf<InvalidOperationException>(), $"the run answered {run.Applied}");
        Assert.That(run.Failure!.Message, Does.Contain("lost the migrations' lock").And.Contain("Outlives its lock"));
    }

    private static Task Done(ConcurrentQueue<string> steps, string what)
    {
        steps.Enqueue(what);
        return Task.CompletedTask;
    }

    /// <summary>
    ///     A run of its own, and how it ended. It runs on the thread pool as an application's would, away from the
    ///     synchronization context NUnit gives a test.
    /// </summary>
    private Task<Outcome> OutcomeAsync(Action<IMigrationBuilder> steps) => Task.Run(async () =>
    {
        OutlivesItsLockMigration.Steps.Value = steps; // Of this run only: nothing outside it sees the value.
        using var runner = scope();
        try
        {
            return new Outcome(await runner.ServiceProvider.GetRequiredService<IMigrationRunner>().RunAsync(), null);
        }
        catch (Exception failure)
        {
            return new Outcome(null, failure);
        }
    });

    private async Task<IReadOnlyCollection<string>> AppliedAsync()
    {
        using var reader = scope();
        return await reader.ServiceProvider.GetRequiredService<IMigrationHistory>().GetAppliedIdsAsync();
    }

    /// <summary>What a run answered, or how it failed.</summary>
    private sealed record Outcome(int? Applied, Exception? Failure);
}
