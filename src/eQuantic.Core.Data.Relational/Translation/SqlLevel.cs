using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository.Options;

namespace eQuantic.Core.Data.Relational.Translation;

/// <summary>An ordering by a mapped member, or by a member of a referenced row.</summary>
/// <param name="Member">The member path, or the key as it is written when it is no column.</param>
/// <param name="Descending">Whether the order is descending.</param>
/// <param name="Nulls">Where the rows without a value go.</param>
/// <param name="Value">What is ordered by when it is no column of the rows: a referenced row's member, or a value computed from the row.</param>
internal sealed record SqlOrdering(string Member, bool Descending, NullsOrder Nulls = NullsOrder.Default, QueryValue? Value = null)
{
    /// <summary>The same ordering the other way round, its nulls included.</summary>
    public SqlOrdering Inverted() => this with
    {
        Descending = !Descending,
        Nulls = Nulls switch
        {
            NullsOrder.First => NullsOrder.Last,
            NullsOrder.Last => NullsOrder.First,
            _ => NullsOrder.Default,
        },
    };
}

/// <summary>A condition a level's rows must meet.</summary>
internal abstract class SqlCondition;

/// <summary>An interpreted predicate. Its members are columns of the level's rows, read through <see cref="Row" />.</summary>
/// <param name="filter">The predicate.</param>
/// <param name="row">The lambda parameter the predicate reads the level's rows through, so a subquery inside it can reach them.</param>
internal sealed class SqlPredicate(QueryFilter filter, int? row) : SqlCondition
{
    /// <summary>The predicate.</summary>
    public QueryFilter Filter { get; } = filter;

    /// <summary>The lambda parameter the predicate reads the level's rows through.</summary>
    public int? Row { get; } = row;
}

/// <summary>
///     The rows for which C# would not call the predicate true — what <c>All</c> looks for. Rendered as
///     <c>CASE WHEN p THEN 1 ELSE 0 END = 0</c>, so a row SQL cannot decide counts as failing, as it does in C#.
/// </summary>
internal sealed class SqlNotTrue(QueryFilter filter, int? row) : SqlCondition
{
    /// <summary>The predicate.</summary>
    public QueryFilter Filter { get; } = filter;

    /// <summary>The lambda parameter the predicate reads the level's rows through.</summary>
    public int? Row { get; } = row;
}

/// <summary>A test on a helper column a lower level computed: <c>__eq_w1 = 0</c>.</summary>
internal sealed class SqlHelperTest(string column, string op, long value) : SqlCondition
{
    /// <summary>The helper column.</summary>
    public string Column { get; } = column;

    /// <summary>The SQL comparison operator.</summary>
    public string Operator { get; } = op;

    /// <summary>The value compared to.</summary>
    public long Value { get; } = value;
}

/// <summary>
///     Whether the row appears among another level's — <c>Intersect</c>, or with <see cref="Negated" />, <c>Except</c>: its
///     key, or its value when the rows were projected to a member.
/// </summary>
internal sealed class SqlKeyIn(SqlLevel other, bool negated, string? member) : SqlCondition
{
    /// <summary>The member the rows were projected to, or null to look for their key.</summary>
    public string? Member { get; } = member;

    /// <summary>The level whose keys are looked at.</summary>
    public SqlLevel Other { get; } = other;

    /// <summary>Whether the key must not appear.</summary>
    public bool Negated { get; } = negated;
}

/// <summary>What a window column computes.</summary>
internal enum SqlWindowKind
{
    /// <summary>How many rows so far, in order, failed a test — <c>TakeWhile</c> and <c>SkipWhile</c>.</summary>
    RunningFailures,

    /// <summary>The row's position in its partition, in order — <c>DistinctBy</c>, <c>SkipLast</c>.</summary>
    RowNumber,
}

/// <summary>A helper column a level computes over its rows, for the level above to test.</summary>
internal sealed class SqlWindow(string column, SqlWindowKind kind, IReadOnlyList<string> partition,
    IReadOnlyList<SqlOrdering> order, QueryFilter? test, int? row)
{
    /// <summary>The helper column's name.</summary>
    public string Column { get; } = column;

    /// <summary>What it computes.</summary>
    public SqlWindowKind Kind { get; } = kind;

    /// <summary>The members the rows are partitioned by; empty for one partition.</summary>
    public IReadOnlyList<string> Partition { get; } = partition;

    /// <summary>The order the rows are numbered or counted in — always ending with the key, so ties break the same way.</summary>
    public IReadOnlyList<SqlOrdering> Order { get; } = order;

    /// <summary>The test counted, for <see cref="SqlWindowKind.RunningFailures" />.</summary>
    public QueryFilter? Test { get; } = test;

    /// <summary>The lambda parameter the test reads the rows through.</summary>
    public int? Row { get; } = row;
}

/// <summary>
///     One <c>SELECT</c> of a translated read: a source — the table, a lower level as a derived table, or two
///     levels as a <c>UNION ALL</c> — its conditions, ordering, paging and helper column. SQL evaluates a level in
///     the order <c>FROM</c>, <c>WHERE</c>, window, <c>ORDER BY</c>, <c>OFFSET</c>/<c>LIMIT</c>; an operator that
///     must come after something the level already holds opens a new level over it.
/// </summary>
internal sealed class SqlLevel
{
    private SqlLevel()
    {
    }

    /// <summary>The level below, read as a derived table; null for the table or a union.</summary>
    public SqlLevel? Inner { get; private init; }

    /// <summary>The left branch of a <c>UNION ALL</c>.</summary>
    public SqlLevel? Left { get; private init; }

    /// <summary>The right branch of a <c>UNION ALL</c>.</summary>
    public SqlLevel? Right { get; private init; }

    /// <summary>The conditions, conjoined.</summary>
    public List<SqlCondition> Conditions { get; } = [];

    /// <summary>The ordering; empty when the level is unordered.</summary>
    public List<SqlOrdering> Orderings { get; set; } = [];

    /// <summary>The rows skipped.</summary>
    public long Offset { get; set; }

    /// <summary>The rows kept, or null for all.</summary>
    public long? Limit { get; set; }

    /// <summary>The helper column computed over this level's rows, or null.</summary>
    public SqlWindow? Window { get; set; }

    /// <summary>Whether two rows may share a key, downstream of a <c>Concat</c>, or a value, once projected to a member.</summary>
    public bool MayHaveDuplicates { get; set; }

    /// <summary>The member a set was projected to, or null: its rows then stand for that member's values.</summary>
    public string? Projection { get; set; }

    /// <summary>Whether the level skips or limits rows.</summary>
    public bool Pages => Offset > 0 || Limit is not null;

    /// <summary>Whether the level reads the table itself.</summary>
    public bool IsTable => Inner is null && Left is null;

    /// <summary>The table, every row.</summary>
    public static SqlLevel Table() => new();

    /// <summary>A level over another, read as a derived table; it keeps the order its rows came in.</summary>
    public static SqlLevel Over(SqlLevel inner) => new()
    {
        Inner = inner,
        Orderings = inner.Orderings.ToList(),
        MayHaveDuplicates = inner.MayHaveDuplicates,
        Projection = inner.Projection,
    };

    /// <summary>Two levels' rows, one after the other.</summary>
    public static SqlLevel UnionAll(SqlLevel left, SqlLevel right) => new()
    {
        Left = left,
        Right = right,
        MayHaveDuplicates = true,
        Projection = left.Projection == right.Projection
            ? left.Projection
            : throw new NotSupportedException("Sets projected to two different members do not combine in the store."),
    };

    /// <summary>
    ///     The level a filter, an ordering or a helper column joins: this one, unless it already pages or computes a
    ///     helper column — SQL applies both after <c>WHERE</c>, so what follows them reads them as a derived table.
    /// </summary>
    public SqlLevel Open() => Pages || Window is not null ? Over(this) : this;
}
