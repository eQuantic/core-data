using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace eQuantic.Core.Data.Relational.Extensions;

/// <summary>
///     The relational database of a service collection: its engine, its connection and the model every contribution
///     builds together. One per service collection.
/// </summary>
public static class RelationalDatabaseServiceCollectionExtensions
{
    /// <summary>
    ///     Adds mappings to the relational database's model: the way a module maps its own tables where it is
    ///     registered. Any number of contributions, made before or after the database is registered
    ///     (<c>AddPostgreSqlDatabase</c>, <c>AddSqlServerDatabase</c>, <c>AddMySqlDatabase</c>, <c>AddMariaDbDatabase</c>),
    ///     compose into one model. A model that cannot be built (a type mapped twice, a mapping that cannot apply) is
    ///     refused when the contribution is made, or, for one made before the database, when the database is registered.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="model">Maps entities (tables, keys, column overrides).</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddRelationalModel(this IServiceCollection services, Action<RelationalModelBuilder> model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var contributions = Contributions(services);

        // With the database already registered, the model is checked now, as the database's own model is when it is
        // registered; before it, when it is. A refused contribution is never added.
        if (Instance<RelationalDatabaseRegistration>(services) is { } registered)
        {
            Check(registered.Dialect, contributions, model);
        }

        contributions.Items.Add(model);
        return services;
    }

    /// <summary>
    ///     The registration behind each engine's <c>Add…Database</c>. The first call registers the dialect, the model
    ///     built from every contribution, the evolution sources and the data source; a later call for the same engine and
    ///     connection adds its model to the first, and one for another engine or connection fails, naming both.
    /// </summary>
    internal static IServiceCollection AddRelationalDatabase<TDialect>(
        this IServiceCollection services,
        string engine,
        string connectionString,
        Func<TDialect> createDialect,
        Action<RelationalModelBuilder> model,
        Action<SqlFunctionRegistry>? functions,
        Action<IServiceCollection, TDialect, string> addDataSource)
        where TDialect : SqlDialect
    {
        ArgumentNullException.ThrowIfNull(model);

        if (Instance<RelationalDatabaseRegistration>(services) is { } registered)
        {
            if (registered.Dialect.GetType() != typeof(TDialect))
            {
                throw new InvalidOperationException(
                    $"A {registered.Engine} database is already registered, so a {engine} one cannot be added: a service " +
                    "collection holds one relational database. Add mappings to it with AddRelationalModel.");
            }

            if (!string.Equals(registered.ConnectionString, connectionString, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"A {registered.Engine} database is already registered with another connection string: a service " +
                    "collection holds one relational database. Add mappings to it with AddRelationalModel.");
            }

            var composed = Contributions(services);
            Check(registered.Dialect, composed, model);
            functions?.Invoke(registered.Dialect.Functions);
            composed.Items.Add(model);
            return services;
        }

        var dialect = createDialect();
        functions?.Invoke(dialect.Functions);
        var contributions = Contributions(services);

        // A model that cannot be built is refused here, before anything connects, as it always was, and leaves the
        // collection with no database registered.
        Check(dialect, contributions, model);
        contributions.Items.Add(model);
        services.AddSingleton(new RelationalDatabaseRegistration(dialect, engine, connectionString));

        // Built once, from every contribution there is by then. The dialect is handed out only after it: building the
        // model declares on it the enums stored as labels, which binding and the data source read.
        services.TryAddSingleton(_ => Build(dialect, contributions));
        services.TryAddSingleton<SqlDialect>(provider =>
        {
            provider.GetRequiredService<RelationalModel>();
            return dialect;
        });

        // Describes the model for the tooling that compares one version of it against another.
        services.TryAddSingleton<Data.Evolution.IModelSnapshotSource>(provider =>
            new Evolution.RelationalModelSnapshotSource(
                provider.GetRequiredService<RelationalModel>(), provider.GetRequiredService<SqlDialect>()));

        // Reads the same tables as the database actually has them, so the model can be checked against reality.
        services.TryAddSingleton<Data.Evolution.IDatabaseSnapshotSource>(provider =>
            new Evolution.RelationalDatabaseSnapshotSource(
                provider.GetRequiredService<RelationalModel>(), provider.GetRequiredService<SqlDialect>(),
                provider.GetRequiredService<DbDataSource>()));

        addDataSource(services, dialect, connectionString);
        return services;
    }

    private static RelationalModel Build(SqlDialect dialect, RelationalModelContributions contributions,
        Action<RelationalModelBuilder>? candidate = null)
    {
        var builder = new RelationalModelBuilder(dialect);
        foreach (var contribution in contributions.Items)
        {
            contribution(builder);
        }

        candidate?.Invoke(builder);
        return builder.Build();
    }

    /// <summary>Builds the model from the contributions so far and a candidate, only to refuse one that cannot be built.</summary>
    private static void Check(SqlDialect dialect, RelationalModelContributions contributions,
        Action<RelationalModelBuilder> candidate) => Build(dialect, contributions, candidate);

    private static RelationalModelContributions Contributions(IServiceCollection services)
    {
        if (Instance<RelationalModelContributions>(services) is { } contributions)
        {
            return contributions;
        }

        contributions = new RelationalModelContributions();
        services.AddSingleton(contributions);
        return contributions;
    }

    private static T? Instance<T>(IServiceCollection services) where T : class =>
        services.LastOrDefault(descriptor => descriptor.ServiceType == typeof(T))?.ImplementationInstance as T;

    /// <summary>The database registered: its dialect, the engine's name for messages, and its connection.</summary>
    private sealed record RelationalDatabaseRegistration(SqlDialect Dialect, string Engine, string ConnectionString);

    /// <summary>The mappings the model is built from, in the order they were made.</summary>
    private sealed class RelationalModelContributions
    {
        public List<Action<RelationalModelBuilder>> Items { get; } = [];
    }
}
