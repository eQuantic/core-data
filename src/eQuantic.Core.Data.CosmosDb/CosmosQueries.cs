using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.Azure.Cosmos;
using Microsoft.Azure.Cosmos.Linq;

namespace eQuantic.Core.Data.CosmosDb;

/// <summary>
///     Opens and runs this provider's LINQ queries. A query none of whose tests this engine rendered runs as the SDK runs it.
///     One that carries a <see cref="CosmosMarker" /> is rendered by the SDK, its markers resolved, and the text run over the
///     same container under the same options: every read, count and write by a filter goes through here, since a query run
///     with its markers unresolved finds nothing.
/// </summary>
internal static class CosmosQueries
{
    private static readonly ConditionalWeakTable<object, Opened> Sources = [];

    private sealed record Opened(Container Container, QueryRequestOptions? Options, string? Continuation);

    /// <summary>A query over a container's documents.</summary>
    /// <param name="container">The container.</param>
    /// <param name="options">The request's options, or <c>null</c>.</param>
    /// <param name="continuation">Where an earlier read stopped, or <c>null</c>.</param>
    /// <param name="synchronous">Whether the application may enumerate the query itself.</param>
    public static IQueryable<T> Open<T>(Container container, QueryRequestOptions? options = null, string? continuation = null, bool synchronous = false)
    {
        var query = container.GetItemLinqQueryable<T>(synchronous, continuation, options);
        Sources.Add(query, new Opened(container, options, continuation));
        return query;
    }

    /// <summary>The query's text and parameters, as Cosmos DB runs it.</summary>
    /// <param name="query">The query, ready.</param>
    public static QueryDefinition Definition<T>(IQueryable<T> query)
    {
        var rendered = query.ToQueryDefinition();
        if (!CosmosMarker.In(query.Expression).Any)
        {
            return rendered;
        }

        var resolved = new QueryDefinition(CosmosMarker.Resolve(rendered.QueryText));
        foreach (var (name, value) in rendered.GetQueryParameters())
        {
            resolved.WithParameter(name, value);
        }

        return resolved;
    }

    /// <summary>The query's results, page by page.</summary>
    /// <param name="query">The query, ready.</param>
    public static FeedIterator<T> Feed<T>(IQueryable<T> query)
    {
        if (!CosmosMarker.In(query.Expression).Any)
        {
            return query.ToFeedIterator();
        }

        var source = Source(query.Expression);
        return source.Container.GetItemQueryIterator<T>(Definition(query), source.Continuation, source.Options);
    }

    /// <summary>The query's results, all of them.</summary>
    /// <param name="query">The query, ready.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static async Task<List<T>> ReadAsync<T>(IQueryable<T> query, CancellationToken cancellationToken)
    {
        var results = new List<T>();
        using var iterator = Feed(query);
        while (iterator.HasMoreResults)
        {
            results.AddRange(await iterator.ReadNextAsync(cancellationToken).ConfigureAwait(false));
        }

        return results;
    }

    /// <summary>The query's results, for the synchronous surface.</summary>
    /// <param name="query">The query, ready.</param>
    public static IEnumerable<T> Read<T>(IQueryable<T> query) =>
        CosmosMarker.In(query.Expression).Any ? ReadAsync(query, CancellationToken.None).GetAwaiter().GetResult() : query.AsEnumerable();

    /// <summary>How many documents the query finds.</summary>
    /// <param name="query">The query, ready.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static async Task<int> CountAsync<T>(IQueryable<T> query, CancellationToken cancellationToken) =>
        CosmosMarker.In(query.Expression).Any
            ? await AggregateAsync<int>(query, nameof(Queryable.Count), [typeof(T)], cancellationToken).ConfigureAwait(false)
            : await query.CountAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>The smallest value the query finds.</summary>
    /// <param name="query">The query, ready.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static async Task<T?> MinAsync<T>(IQueryable<T> query, CancellationToken cancellationToken) =>
        CosmosMarker.In(query.Expression).Any
            ? await AggregateAsync<T>(query, nameof(Queryable.Min), [typeof(T)], cancellationToken).ConfigureAwait(false)
            : await query.MinAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>The largest value the query finds.</summary>
    /// <param name="query">The query, ready.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static async Task<T?> MaxAsync<T>(IQueryable<T> query, CancellationToken cancellationToken) =>
        CosmosMarker.In(query.Expression).Any
            ? await AggregateAsync<T>(query, nameof(Queryable.Max), [typeof(T)], cancellationToken).ConfigureAwait(false)
            : await query.MaxAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>The sum of the values the query finds.</summary>
    /// <param name="query">The query, ready.</param>
    /// <param name="sum">The SDK's own sum of such values.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static async Task<T> SumAsync<T>(IQueryable<T> query, Func<IQueryable<T>, CancellationToken, Task<Response<T>>> sum, CancellationToken cancellationToken) =>
        CosmosMarker.In(query.Expression).Any
            ? (await AggregateAsync<T>(query, nameof(Queryable.Sum), null, cancellationToken).ConfigureAwait(false))!
            : await sum(query, cancellationToken).ConfigureAwait(false);

    /// <summary>The average of the values the query finds.</summary>
    /// <param name="query">The query, ready.</param>
    /// <param name="average">The SDK's own average of such values.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static async Task<TAverage> AverageAsync<T, TAverage>(IQueryable<T> query, Func<IQueryable<T>, CancellationToken, Task<Response<TAverage>>> average,
        CancellationToken cancellationToken) =>
        CosmosMarker.In(query.Expression).Any
            ? (await AggregateAsync<TAverage>(query, nameof(Queryable.Average), null, cancellationToken).ConfigureAwait(false))!
            : await average(query, cancellationToken).ConfigureAwait(false);

    /// <summary>One value computed over what a query finds, in the text the SDK renders for the operator.</summary>
    private static async Task<TResult?> AggregateAsync<TResult>(IQueryable query, string aggregate, Type[]? typeArguments, CancellationToken cancellationToken) =>
        (await ReadAsync(query.Provider.CreateQuery<TResult>(Expression.Call(typeof(Queryable), aggregate, typeArguments, query.Expression)), cancellationToken)
            .ConfigureAwait(false)).FirstOrDefault();

    /// <summary>What a query reads, which its expression starts from.</summary>
    private static Opened Source(Expression query)
    {
        while (query is MethodCallExpression { Arguments: [var source, ..] })
        {
            query = source;
        }

        return query is ConstantExpression { Value: { } root } && Sources.TryGetValue(root, out var opened)
            ? opened
            : throw new InvalidOperationException($"The query over '{query}' was not opened by this provider, so the filter it computes cannot run.");
    }
}
