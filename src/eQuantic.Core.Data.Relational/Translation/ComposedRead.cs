using System.Linq.Expressions;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository.Options;

namespace eQuantic.Core.Data.Relational.Translation;

/// <summary>
///     A read whose options carry a customization, composed whole — global filter, before-customization, specification,
///     filter, the call's own filter, sortings, after-customization — and rendered as one derived table <b>that takes the
///     table's own name</b>: <c>FROM (SELECT … LIMIT 7) AS "orders"</c>. Whatever the engine builds over the table (a page,
///     a count, a sum, a group, a related member) is built over that instead, and nothing of it has to know. A read
///     without a customization never comes here and renders the statement it always has.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
internal sealed class ComposedRead<TEntity>
    where TEntity : class
{
    private readonly RelationalTranslator<TEntity> _translator;
    private readonly StoreRules _rules;

    private ComposedRead(RecordedRead<TEntity> read, IQueryable<TEntity> query, RelationalTranslator<TEntity> translator, StoreRules rules,
        bool unrecorded)
    {
        Read = read;
        Query = query;
        Unrecorded = unrecorded;
        _translator = translator;
        _rules = rules;
        Translation = translator.TranslateRead(translator.Read(query.Expression));

        // Said before anything is read: no opt-in would let these steps run.
        for (var depth = Translation.SplitDepth ?? int.MaxValue; depth <= Translation.Steps.Count; depth++)
        {
            foreach (var argument in ((MethodCallExpression)Spine(query.Expression, depth)).Arguments.Skip(1))
            {
                rules.RefuseRelations(argument, Translation.SplitReason);
            }
        }
    }

    /// <summary>The recorded read.</summary>
    public RecordedRead<TEntity> Read { get; }

    /// <summary>What was translated: the recorded read, or a set one of its client-side steps tests.</summary>
    public IQueryable<TEntity> Query { get; }

    /// <summary>How far the store takes it.</summary>
    public ReadTranslation Translation { get; }

    /// <summary>Whether a customization could not be recorded, and runs client-side with every stage after it.</summary>
    public bool Unrecorded { get; }

    /// <summary>Whether part of the read runs in memory over the store's rows, beyond a filter tested row by row.</summary>
    public bool HasClientSteps => Unrecorded || Translation.SplitDepth is not null;

    /// <summary>Whether the store runs the whole read.</summary>
    public bool IsNative => !HasClientSteps && Translation.Residual.Count == 0;

    /// <summary>Whether the options carry a customization, which is what this composes.</summary>
    public static bool Applies(QueryOptions<TEntity>? options) =>
        options is { BeforeCustomization: not null } or { AfterCustomization: not null };

    /// <summary>Composes the read of the given options.</summary>
    public static ComposedRead<TEntity> Compose(SqlDialect dialect, RelationalEntityConfiguration configuration, QueryOptions<TEntity> options,
        Expression<Func<TEntity, bool>>? globalFilter, Expression<Func<TEntity, bool>>? callFilter, RelationalRelations relations)
    {
        var read = RecordedRead<TEntity>.Record(options, globalFilter, callFilter);
        var translator = new RelationalTranslator<TEntity>(dialect, configuration, read.Recorder, relations);
        var rules = new StoreRules(typeof(TEntity), configuration.Keys.Select(key => key.Property).ToList(), relations.Crossed, dialect.SortsNullsLast);
        return new ComposedRead<TEntity>(read, read.Query, translator, rules, read.UnrecordedStage is not null);
    }

    /// <summary>A set a client-side step tests, as a read of its own: whole, whatever page the read itself is cut to.</summary>
    public ComposedRead<TEntity> Of(IQueryable<TEntity> set) => new(Read, set, _translator, _rules, unrecorded: false);

    /// <summary>The set an unrecorded customization has to be run on, as a read of its own.</summary>
    public ComposedRead<TEntity> Handed() => Of(Query);

    /// <summary>The plan the engine builds on: what stands for the table, and the order its rows leave in.</summary>
    public RelationalSqlPlan Plan()
    {
        var parameters = new List<object?>();
        var renderer = new SqlLevelRenderer<TEntity>(_translator, parameters);
        var table = _translator.Dialect.Quote(_translator.Configuration.TableName);
        return new RelationalSqlPlan(string.Empty, parameters, Translation.Residual)
        {
            From = $"({renderer.Rows(Translation.Level)}) AS {table}",
            Order = renderer.OrderTerms(Translation.Level, table, tieBroken: HasClientSteps),
            ClientSteps = HasClientSteps ? this : null,
        };
    }

    /// <summary>
    ///     Runs the rest of the read over the rows the store returned: LINQ to Objects, kept to the store's rules
    ///     (<see cref="StoreRules" />), from the first step the store could not take, every set a step tests read whole through
    ///     <paramref name="readAsync" />.
    /// </summary>
    public async Task<List<TEntity>> FinishAsync(List<TEntity> rows, Func<ComposedRead<TEntity>, Task<List<TEntity>>> readAsync)
    {
        if (Unrecorded)
        {
            return Read.Remainder!(_rules.Over(rows)).ToList();
        }

        if (Translation.SplitDepth is not { } depth)
        {
            return rows;
        }

        var source = Spine(Query.Expression, depth - 1);
        var handed = rows.AsQueryable();
        var sets = new Dictionary<object, object>(ReferenceEqualityComparer.Instance);
        foreach (var set in RecordedSets.In(Query.Expression, source, Read.Recorder))
        {
            if (sets.ContainsKey(set))
            {
                continue;
            }

            // The set the store just read: what a customization's predicate tests when it was handed exactly that.
            if (ReferenceEquals(((IQueryable)set).Expression, source))
            {
                sets[set] = handed;
                continue;
            }

            sets[set] = set is IQueryable<TEntity> query
                ? (await readAsync(Of(query)).ConfigureAwait(false)).AsQueryable()
                : throw new NotSupportedException(
                    "A step that runs client-side tests a projection of the queried set; test the set itself.");
        }

        var rebound = RecordedSets.Rebind(Query.Expression, source, Expression.Constant(handed), sets);
        return _rules.Run<TEntity>(rebound);
    }

    /// <summary>The node <paramref name="depth" /> calls up the read's spine: 0 is the recording's root.</summary>
    private static Expression Spine(Expression expression, int depth)
    {
        var nodes = new List<Expression>();
        var current = expression;
        while (current is MethodCallExpression { Method.IsStatic: true, Arguments.Count: > 0 } call)
        {
            nodes.Add(current);
            current = call.Arguments[0];
        }

        nodes.Add(current);
        nodes.Reverse();
        return nodes[depth];
    }

    // ---------------------------------------------------------------- saying what runs where

    /// <summary>What refuses the read without <c>.AllowClientEvaluation()</c>, naming the step.</summary>
    public NotSupportedException Refusal()
    {
        if (Unrecorded)
        {
            return new NotSupportedException(
                $"The {RecordedRead<TEntity>.Name(Read.UnrecordedStage!.Value)} cannot run in the store: {Read.UnrecordedReason}. " +
                "Call .AllowClientEvaluation() to run it client-side over the rows of the set it is handed, or restructure it.");
        }

        var reasons = new List<string>();
        if (Translation.Residual.Count > 0)
        {
            reasons.Add($"The clause(s) '{ResidualText}' cannot be expressed in SQL");
        }

        if (Translation.SplitDepth is { } depth)
        {
            var step = Translation.Steps.First(candidate => candidate.Depth == depth);
            reasons.Add($"'{step.Text}' of the {RecordedRead<TEntity>.Name(Read.StageAt(depth))} cannot run in the store: {Translation.SplitReason}");
        }

        return new NotSupportedException(string.Join("; ", reasons) +
                                         "; call .AllowClientEvaluation() to run them client-side over the rows the store selects, or restructure the read.");
    }

    /// <summary>What of the read runs client-side, for the plan and the log.</summary>
    public string ClientText => Unrecorded
        ? $"the {RecordedRead<TEntity>.Name(Read.UnrecordedStage!.Value)} ({Read.UnrecordedReason})"
        : string.Join("; then ", (Translation.Residual.Count > 0 ? [ResidualText] : Array.Empty<string>())
            .Concat(Translation.Steps.Where(step => !step.InStore).Select(step => step.Text)));

    /// <summary>One note per step of a customization, saying where it runs.</summary>
    public IEnumerable<string> Notes()
    {
        foreach (var step in Translation.Steps)
        {
            var stage = Read.StageAt(step.Depth);
            if (stage is ReadStage.Sortings && !step.InStore)
            {
                yield return $"The order's {step.Text} runs client-side.";
            }

            if (stage is ReadStage.BeforeCustomization or ReadStage.AfterCustomization)
            {
                yield return $"The {RecordedRead<TEntity>.Name(stage)}'s {step.Text} " + step switch
                {
                    { InStore: false } => "runs client-side.",
                    { ClientPart: { } part } => $"runs in the store, except '{part}', which runs client-side.",
                    _ => "runs in the store.",
                };
            }
        }

        if (Unrecorded)
        {
            yield return $"The {RecordedRead<TEntity>.Name(Read.UnrecordedStage!.Value)} runs client-side, and every stage after it: " +
                         $"{Read.UnrecordedReason}.";
        }

        if (HasClientSteps)
        {
            yield return "The store returns the rows up to the first step it cannot run; that step and everything after it, paging included, run client-side.";
        }

        if (Translation.Steps.Any(step => step.TestsSet))
        {
            yield return "A client-side step tests the queried set, so the whole set it tests is read.";
        }
    }

    private string ResidualText => string.Join(" AND ", Translation.Residual.Select(part => part.Body.ToString()));
}
