using System.Collections.Concurrent;
using System.Linq.Expressions;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Relational.Extensions;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Read;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace eQuantic.Core.Data.GroupConditions.Contract;

/// <summary>
///     The condition over a group keeps the groups C# keeps on every relational engine: those whose key or whose aggregate is
///     null included, which a <c>HAVING</c> alone leaves out, since SQL cannot decide a comparison with a null.
/// </summary>
public abstract class GroupConditionContract
{
    private readonly StatementLog _statements = new();

    private Func<IServiceScope>? _shared;

    /// <summary>Opens a database of the engine under test with the given services; the contract's table is created in it.</summary>
    protected abstract Task<Func<IServiceScope>> NewDatabaseAsync(Action<IServiceCollection> register);

    /// <summary>The database every test reads, which none writes to.</summary>
    private async Task<IServiceScope> ReadingAsync()
    {
        if (_shared is not null)
        {
            return _shared();
        }

        var newScope = await NewDatabaseAsync(services =>
        {
            services.AddRelationalModel(model => model.Entity<Load>(load => load.Table("loads")));
            services.AddSingleton<ILoggerFactory>(_ =>
            {
                var factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Debug));
                factory.AddProvider(_statements);
                return factory;
            });
        });

        using (var scope = newScope())
        {
            await scope.ServiceProvider.GetRequiredService<IMigrationExecutor>().ApplyAsync(
                new MigrationBuilder().For<Load>(load => load.EnsureCollection()).Operations);
            await scope.ServiceProvider.GetRequiredService<IAsyncRepository<Load, string>>().AddRangeAsync(GroupConditionShapes.Rows());
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        return (_shared = newScope)();
    }

    private static IGroupedReadRepository<Load> Loads(IServiceScope scope) =>
        (IGroupedReadRepository<Load>)scope.ServiceProvider.GetRequiredService<IAsyncRepository<Load, string>>();

    /// <summary>Every condition.</summary>
    public static IEnumerable<GroupCase> Conditions() =>
        [.. GroupConditionShapes.Aggregates(), .. GroupConditionShapes.Sums(), .. GroupConditionShapes.NeverNull(), .. GroupConditionShapes.Keys()];

    [TestCaseSource(nameof(Conditions))]
    public async Task A_condition_keeps_the_groups_LINQ_to_Objects_keeps(GroupCase condition)
    {
        using var scope = await ReadingAsync();

        Assert.That(await condition.DifferenceAsync(Loads(scope)), Is.Null);
    }

    [Test]
    public async Task Any_condition_keeps_the_groups_LINQ_to_Objects_keeps([Values] bool zones)
    {
        using var scope = await ReadingAsync();

        await GroupConditionShapes.AssertDrawnAsync(Loads(scope), 300, zones);
    }

    [Test]
    public async Task A_group_projects_what_LINQ_to_Objects_does()
    {
        using var scope = await ReadingAsync();

        await GroupConditionShapes.AssertProjectedAsync(Loads(scope));
    }

    // ---------------------------------------------------------------- the statement

    [Test]
    public async Task What_is_never_null_is_compared_in_the_plain_form()
    {
        using var scope = await ReadingAsync();
        async Task<string> Statement(Expression<Func<IGrouping<string, Load>, bool>> having)
        {
            _statements.Clear();
            await Loads(scope).GroupByAsync(x => x.Route, g => new { g.Key, Units = g.Sum(x => x.Units) }, having);
            return _statements.Statements.Single(statement => statement.Contains("HAVING", StringComparison.Ordinal));
        }

        foreach (var having in new Expression<Func<IGrouping<string, Load>, bool>>[]
                 {
                     g => !(g.Count() > 2), g => g.Count() != 2, g => !(g.Max(x => x.Units) > 3 && g.Count() > 0), g => g.Sum(x => x.Units) != 3,
                     g => g.Average(x => x.Units) != 3, g => g.Key != "none",
                     g => g.Max(x => x.Weight) > 3, g => g.Max(x => x.Weight) == 3 || g.Min(x => x.Weight) <= 1,
                 })
        {
            Assert.That(await Statement(having), Does.Not.Contain("NULL").And.Not.Contain("COALESCE"), having.ToString());
        }

        Assert.That(await Statement(g => !(g.Max(x => x.Weight) > 3)), Does.Contain("IS NULL"), "the log holds the condition");
    }

    /// <summary>The statements the engine logs as executed.</summary>
    private sealed class StatementLog : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _statements = new();

        public IReadOnlyList<string> Statements => _statements.ToList();

        public void Clear() => _statements.Clear();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            // CommandExecuted: one entry per statement the engine sent.
            if (eventId.Id == 10001)
            {
                _statements.Enqueue(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }
}
