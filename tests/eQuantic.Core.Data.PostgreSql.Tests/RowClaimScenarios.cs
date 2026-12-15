using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Repository;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>A job waiting in a queue that several workers drain.</summary>
public sealed class QueuedJob : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Batch { get; set; } = "";

    public int Number { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>The queue's table, the same on every engine.</summary>
internal static class RowClaimSchema
{
    public static RelationalModelBuilder Configure(RelationalModelBuilder builder) => builder
        .Entity<QueuedJob>(_ => { });

    // Indexed by what a claim filters and orders by: MySQL and SQL Server lock every row a locking read scans, so
    // without it the first claim would scan, and hold, the whole queue.
    public static void Migrate(IMigrationBuilder migration) => migration
        .For<QueuedJob>(job => job
            .EnsureCollection()
            .CompositeIndex(keys => keys.Ascending(x => x.Batch).Ascending(x => x.Number)));
}

/// <summary>
///     A locking read claims the rows it returns for its transaction: two workers claiming with SKIP LOCKED never share a
///     row, a claim against rows another transaction holds returns none at once, and a locking read outside a transaction
///     is refused. The same on every relational engine.
/// </summary>
internal static class RowClaimScenarios
{
    private static IAsyncRepository<QueuedJob, Guid> Repo(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IAsyncRepository<QueuedJob, Guid>>();

    private static RelationalUnitOfWork UnitOfWork(IServiceScope scope) =>
        (RelationalUnitOfWork)scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

    /// <summary>Ten jobs of a batch of the test's own, numbered 1 to 10.</summary>
    private static async Task<string> QueueAsync(Func<IServiceScope> newScope)
    {
        var batch = Guid.NewGuid().ToString("N");
        using var scope = newScope();
        for (var number = 1; number <= 10; number++)
        {
            await Repo(scope).AddAsync(new QueuedJob { Batch = batch, Number = number });
        }

        await UnitOfWork(scope).CommitAsync();
        return batch;
    }

    private static QueryOptions<QueuedJob> Claim(string batch, int take) => new QueryOptions<QueuedJob>()
        .Where(x => x.Batch == batch)
        .OrderBy(x => x.Number)
        .Take(take)
        .ForUpdate(skipLocked: true);

    public static async Task TwoClaimsNeverShareARow(Func<IServiceScope> newScope)
    {
        var batch = await QueueAsync(newScope);
        using var first = newScope();
        using var second = newScope();
        await UnitOfWork(first).BeginTransactionAsync();
        await UnitOfWork(second).BeginTransactionAsync();

        var mine = await Repo(first).GetAllAsync(Claim(batch, 5));
        var theirs = await Repo(second).GetAllAsync(Claim(batch, 5));

        Assert.That(mine.Select(job => job.Number), Is.EqualTo(new[] { 1, 2, 3, 4, 5 }), "the first claim takes the first five");
        Assert.That(theirs.Select(job => job.Number), Is.EqualTo(new[] { 6, 7, 8, 9, 10 }),
            "the second skips the five the first holds, and takes the next");

        await UnitOfWork(first).CommitTransactionAsync();
        await UnitOfWork(second).CommitTransactionAsync();
    }

    public static async Task AClaimAgainstHeldRowsReturnsNoneAtOnce(Func<IServiceScope> newScope)
    {
        var batch = await QueueAsync(newScope);
        using var holder = newScope();
        using var claimer = newScope();
        await UnitOfWork(holder).BeginTransactionAsync();
        await UnitOfWork(claimer).BeginTransactionAsync();
        Assert.That((await Repo(holder).GetAllAsync(Claim(batch, 10))).Count(), Is.EqualTo(10));

        var claim = Repo(claimer).GetAllAsync(Claim(batch, 10));
        var finished = await Task.WhenAny(claim, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.That(finished, Is.SameAs(claim), "the claim does not wait for the rows another transaction holds");
        Assert.That(await claim, Is.Empty);

        await UnitOfWork(holder).RollbackTransactionAsync();
        await UnitOfWork(claimer).RollbackTransactionAsync();
    }

    public static async Task ARowLockOnAReadThatReturnsNoRowsIsRefused(Func<IServiceScope> newScope)
    {
        var batch = await QueueAsync(newScope);
        using var scope = newScope();
        await UnitOfWork(scope).BeginTransactionAsync();
        var locking = new QueryOptions<QueuedJob>().Where(x => x.Batch == batch).ForUpdate();

        Assert.That(() => Repo(scope).CountAsync(locking), Throws.TypeOf<NotSupportedException>().With.Message.Contain("CountAsync"));
        Assert.That(() => Repo(scope).SumAsync(x => x.Number, locking), Throws.TypeOf<NotSupportedException>());

        await UnitOfWork(scope).RollbackTransactionAsync();
    }

    public static async Task ALockingReadOutsideATransactionIsRefused(Func<IServiceScope> newScope)
    {
        var batch = await QueueAsync(newScope);
        using var scope = newScope();

        Assert.That(() => Repo(scope).GetAllAsync(Claim(batch, 5)),
            Throws.InvalidOperationException.With.Message.Contain("BeginTransactionAsync"));
    }
}
