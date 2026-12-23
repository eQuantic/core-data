using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

namespace eQuantic.Core.Data.Query;

/// <summary>
///     The query a repository builds a read on when it translates the read itself instead of handing it to a
///     LINQ provider. Every call made on it — the options' own filter and sortings, and whatever a before- or
///     after-customization adds — is recorded into one expression, which the repository then translates.
///     <para>
///         It never runs. A customization that tests the set it was handed,
///         <c>orders.Where(order =&gt; !orders.Any(newer =&gt; …))</c>, would find nothing in an empty stand-in and
///         let every row through. Refusing to enumerate turns that silent wrong answer into a shape the
///         translator recognises: the set it tests is this recording, so it can be translated like any other.
///     </para>
/// </summary>
internal sealed class QueryRecorder : IQueryProvider
{
    private QueryRecorder()
    {
    }

    /// <summary>The recording's root: every row of the entity, before anything is applied.</summary>
    public IRecordedQuery Root { get; private set; } = null!;

    /// <summary>Starts a recording whose root stands for every row of <typeparamref name="TEntity" />.</summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    public static RecordedQuery<TEntity> Start<TEntity>()
    {
        var recorder = new QueryRecorder();
        var root = new RecordedQuery<TEntity>(recorder, null);
        recorder.Root = root;
        return root;
    }

    /// <summary>Whether the value is a query of this recording — its root, or anything built on it.</summary>
    public bool Owns(object? value) => value is IRecordedQuery query && ReferenceEquals(query.Recorder, this);

    /// <inheritdoc />
    public IQueryable CreateQuery(Expression expression)
    {
        var element = ElementType(expression.Type);
        return (IQueryable)Activator.CreateInstance(
            typeof(RecordedQuery<>).MakeGenericType(element),
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            args: [this, expression],
            culture: null)!;
    }

    /// <inheritdoc />
    public IQueryable<TElement> CreateQuery<TElement>(Expression expression) => new RecordedQuery<TElement>(this, expression);

    /// <inheritdoc />
    public object Execute(Expression expression) => throw Refusal();

    /// <inheritdoc />
    public TResult Execute<TResult>(Expression expression) => throw Refusal();

    /// <summary>
    ///     The refusal every attempt to run a recording gets. It is a <see cref="NotSupportedException" /> on
    ///     purpose: that is what the translators already treat as "this shape does not translate".
    /// </summary>
    internal static RecordingRefusedException Refusal() => new();

    private static Type ElementType(Type sequence)
    {
        if (sequence.IsGenericType && sequence.GetGenericTypeDefinition() == typeof(IEnumerable<>))
        {
            return sequence.GetGenericArguments()[0];
        }

        foreach (var contract in sequence.GetInterfaces())
        {
            if (contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            {
                return contract.GetGenericArguments()[0];
            }
        }

        throw new ArgumentException($"'{sequence}' is not a sequence.", nameof(sequence));
    }
}

/// <summary>
///     Thrown when something tries to run a recording. Its own type, so the code recording a read can tell a
///     customization that ran its query while it was built from one that failed for a reason of its own.
/// </summary>
internal sealed class RecordingRefusedException() : NotSupportedException(
    "The query handed to a customization is being recorded, not run: it cannot be enumerated or executed " +
    "while the read is built. The repository translates what was recorded into the store's own query, and " +
    "runs client-side only what the store cannot express, behind AllowClientEvaluation().");

/// <summary>A query of a <see cref="QueryRecorder" /> recording, whatever its element type.</summary>
internal interface IRecordedQuery : IQueryable
{
    /// <summary>The recording the query belongs to.</summary>
    QueryRecorder Recorder { get; }

    /// <summary>Whether this is the recording's root rather than something built on it.</summary>
    bool IsRoot { get; }
}

/// <summary>A query of a recording. Ordered, so a customization may extend the sortings with <c>ThenBy</c>.</summary>
/// <typeparam name="T">The element type.</typeparam>
internal sealed class RecordedQuery<T> : IOrderedQueryable<T>, IRecordedQuery
{
    internal RecordedQuery(QueryRecorder recorder, Expression? expression)
    {
        Recorder = recorder;
        Expression = expression ?? Expression.Constant(this);
    }

    /// <inheritdoc />
    public QueryRecorder Recorder { get; }

    /// <inheritdoc />
    public bool IsRoot => Expression is ConstantExpression constant && ReferenceEquals(constant.Value, this);

    /// <inheritdoc />
    public Type ElementType => typeof(T);

    /// <inheritdoc />
    public Expression Expression { get; }

    /// <inheritdoc />
    public IQueryProvider Provider => Recorder;

    /// <inheritdoc />
    public IEnumerator<T> GetEnumerator() => throw QueryRecorder.Refusal();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>
    ///     How the query reads in a plan: the root by its entity, anything else as the calls built on it. The root
    ///     must not print its own expression — that expression is a constant holding the root itself.
    /// </summary>
    public override string ToString() => IsRoot ? typeof(T).Name : Expression.ToString();
}
