using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Core.Data.Query;
using eQuantic.Linq.Expressions;
using Microsoft.Azure.Cosmos.Linq;

namespace eQuantic.Core.Data.CosmosDb;

/// <summary>
///     Puts a test of this engine's in place of each one that computes (<c>x.Total * x.Quantity &gt; 100</c>,
///     <c>x.PlacedAt.Year == 2026</c>) or compares a date with a value, carried through the SDK's translator by a <see cref="CosmosMarker" />. The SDK
///     translates a part of them, and not as C# means it: a date's year becomes a property no document has, a cast that drops
///     a fraction does nothing, and two whole numbers divided keep theirs. A test that computes nothing stays the SDK's, and so
///     does one that calls a function this engine doesn't know and the SDK may; what the SDK would answer wrongly in it is
///     refused.
/// </summary>
internal sealed class CosmosComputedFilters : ExpressionVisitor
{
    private readonly CosmosStoredForms? _forms;
    private readonly bool _refuses;
    private readonly List<ParameterExpression> _enclosing = [];
    private Expression? _source;

    private CosmosComputedFilters(CosmosStoredForms? forms, bool refuses)
    {
        _forms = forms;
        _refuses = refuses;
    }

    /// <summary>Rewrites a predicate over a document, or the predicates of a query.</summary>
    /// <param name="expression">The predicate or the query, normalized, each relation in it resolved.</param>
    /// <param name="forms">What a document holds for each member.</param>
    /// <exception cref="NotSupportedException">A test computes what Cosmos DB has no exact expression for.</exception>
    public static TExpression Rewrite<TExpression>(TExpression expression, CosmosStoredForms forms) where TExpression : Expression
    {
        var filters = new CosmosComputedFilters(forms, refuses: false);
        return (TExpression)(expression is LambdaExpression { Parameters.Count: 1 } predicate && predicate.ReturnType == typeof(bool)
            ? filters.Predicate(predicate)
            : filters.Visit(expression));
    }

    /// <summary>
    ///     Refuses what this provider put on a query the application runs itself, where the SDK would translate a predicate of
    ///     it to something else than C# means.
    /// </summary>
    /// <param name="shaped">The query.</param>
    /// <param name="source">What the application gave, which is its own.</param>
    /// <param name="forms">What a document holds for each member; <c>null</c> where the serializer is not this provider's.</param>
    /// <exception cref="NotSupportedException">One of them computes what the SDK gets wrong without a word.</exception>
    public static void Refuse(Expression shaped, Expression source, CosmosStoredForms? forms) =>
        new CosmosComputedFilters(forms, refuses: true) { _source = source }.Visit(shaped);

    public override Expression? Visit(Expression? node) => ReferenceEquals(node, _source) ? node : base.Visit(node);

    /// <summary>The predicates of a query's own operators, and of an embedded list's (<c>x.Lines.Any(line => …)</c>).</summary>
    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (node.Method.DeclaringType != typeof(Queryable) && node.Method.DeclaringType != typeof(Enumerable))
        {
            return base.VisitMethodCall(node);
        }

        var parameters = node.Method.GetParameters();
        var arguments = node.Arguments.Select((argument, index) => parameters[index].Name != "predicate" ? Visit(argument) : argument switch
        {
            LambdaExpression { Parameters.Count: 1 } predicate => Predicate(predicate),
            UnaryExpression { NodeType: ExpressionType.Quote, Operand: LambdaExpression { Parameters.Count: 1 } predicate } =>
                Predicate(predicate) is var rewritten && ReferenceEquals(rewritten, predicate) ? argument : Expression.Quote(rewritten),
            _ => Visit(argument),
        }).ToList();
        return node.Update(Visit(node.Object), arguments);
    }

    /// <summary>What a projection reads of a document, a test inside it may read too.</summary>
    protected override Expression VisitLambda<T>(Expression<T> node)
    {
        _enclosing.AddRange(node.Parameters);
        try
        {
            return base.VisitLambda(node);
        }
        finally
        {
            _enclosing.RemoveRange(_enclosing.Count - node.Parameters.Count, node.Parameters.Count);
        }
    }

    private LambdaExpression Predicate(LambdaExpression predicate)
    {
        _enclosing.Add(predicate.Parameters[0]);
        try
        {
            var body = Clause(predicate.Body, negated: false);
            return ReferenceEquals(body, predicate.Body) ? predicate : Expression.Lambda(predicate.Type, body, predicate.Parameters);
        }
        finally
        {
            _enclosing.RemoveAt(_enclosing.Count - 1);
        }
    }

    private Expression Clause(Expression clause, bool negated)
    {
        switch (clause)
        {
            case BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.OrElse } logical when logical.Type == typeof(bool):
                var (left, right) = (Clause(logical.Left, negated), Clause(logical.Right, negated));
                return logical.Update(left, logical.Conversion, right);
            case UnaryExpression { NodeType: ExpressionType.Not, Operand: BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.OrElse } or UnaryExpression { NodeType: ExpressionType.Not } } not
                when not.Type == typeof(bool):
                return not.Update(Clause(not.Operand, negated: true));
            default:
                // A negated test goes whole, so that one a range answers is a range still.
                return Computed(clause, negated) ?? Visit(new Mistaken(_refuses ? null : _forms).Visit(clause));
        }
    }

    private Expression? Computed(Expression test, bool definite)
    {
        // The innermost document a test reads is the one it is a test of: x.Stops.Any(stop => stop.Quantity > 2 && x.LeftAt.Year == 2026).
        var depth = _enclosing.FindLastIndex(parameter => test.ReadsParameter(parameter));
        if (_forms is null || depth < 0)
        {
            return null;
        }

        var row = _enclosing[depth];

        QueryFilter filter;
        try
        {
            filter = FilterInterpreter.Interpret(test, new ValueScope(row, _enclosing.Take(depth).Select((outer, index) => (outer, index)).ToDictionary(pair => pair.outer, pair => pair.index)));
        }
        catch (NotSupportedException)
        {
            // Not one of this engine's: the SDK may read it.
            return null;
        }

        var taken = Taken.In(test);
        if (_refuses)
        {
            return !HasItsOwn(filter) ? null
                : throw new NotSupportedException($"'{test}' has no exact translation to Cosmos DB in this filter: the SDK writes the value as its type is written, and a " +
                                                  "converter writes the member otherwise. Read through the repository, which writes it out.");

            bool HasItsOwn(QueryFilter part) => part switch
            {
                LogicalFilter { Operands: var operands } => operands.Any(HasItsOwn),
                NegatedOrderFilter negated => HasItsOwn(negated.Reversed),
                ComparisonFilter { Value: null } nothing => Read(row, nothing.Member) is { } member && _forms.NullOf(member) is not null,
                ComparisonFilter { Value: ParameterMember outer } comparison => AreApart(Read(row, comparison.Member), comparison.Operator, Read(_enclosing[outer.Parameter], outer.Path)),
                ComparisonFilter comparison => IsMistaken([Read(row, comparison.Member)], [comparison.Value]),
                InFilter among => IsMistaken([Read(row, among.Member)], among.Values),
                StringFilter text => IsMistaken([Read(row, text.Member)], []),
                TextFilter text => IsMistaken([Read(row, text.Member)], []),
                ValueFilter { Left: ColumnValue one, Right: ColumnValue other } both => AreApart(Read(row, one.Path), both.Operator, Read(row, other.Path)),
                ValueFilter values => Holds([values.Left, values.Right], []),
                ValueInFilter among => Holds([among.Value], among.Values),
                ValueTextFilter text => Holds([text.Text, text.Part], []),
                EmptyTextFilter empty => Holds([empty.Text], []),
                _ => false,
            };

            bool Holds(IEnumerable<QueryValue> values, IEnumerable<object?> beside)
            {
                var parts = values.SelectMany(Parts).ToList();
                return parts.OfType<ConditionalValue>().Any(conditional => HasItsOwn(conditional.Test))
                       || IsMistaken([.. parts.Select(part => part is ColumnValue column ? Read(row, column.Path) : part is EnclosingValue outer ? Read(_enclosing[outer.Member.Parameter], outer.Member.Path) : null)],
                           [.. beside, .. parts.OfType<ConstantValue>().Select(constant => constant.Value)]);
            }

            static IEnumerable<QueryValue> Parts(QueryValue value) => value switch
            {
                FunctionValue function => function.Arguments.SelectMany(Parts),
                ArithmeticValue arithmetic => [.. Parts(arithmetic.Left), .. Parts(arithmetic.Right)],
                NegatedValue negated => Parts(negated.Operand),
                WidenedValue widened => Parts(widened.Operand),
                TruncatedValue truncated => Parts(truncated.Operand),
                DefaultedValue defaulted => [.. Parts(defaulted.Value), .. Parts(defaulted.Other)],
                ConditionalValue conditional => [conditional, .. Parts(conditional.WhenTrue), .. Parts(conditional.Otherwise)],
                _ => [value],
            };

            bool IsMistaken(IReadOnlyCollection<MemberInfo?> members, IReadOnlyCollection<object?> beside) =>
                members.OfType<MemberInfo>().Any(member => _forms.IsMistaken(member) || beside.Any(value => _forms.IsMoved(member, value)));

            // Two that one converter writes are compared by what it writes, which tells whether they are equal unless it writes equal values
            // apart, and their order where it sorts, unless a null has a place in it.
            bool AreApart(MemberInfo? one, ComparisonOperator op, MemberInfo? other) => IsMistaken([one, other], [])
                && !(one is not null && other is not null && _forms.NullOf(one) == _forms.NullOf(other) && _forms.Of(one) == _forms.Of(other) && _forms.ConverterOf(one) == _forms.ConverterOf(other)
                     && !_forms.WritesEqualApart(one) && (!EnumOrder.IsOrdered(op) || (_forms.Of(one) == CosmosStoredForm.Sortable && _forms.NullOf(one) is null)));

            MemberInfo? Read(ParameterExpression owner, string path) => CosmosValueRenderer.Member(owner, path, taken)?.Member;
        }

        if (!Computes(filter, row, taken) || !IsKnown(filter))
        {
            return null;
        }

        // x.Last.At, of a part a document may not have, is no nullable date to C#: the negation of its order holds where there is none.
        if (test is UnaryExpression { NodeType: ExpressionType.Not } && filter is ComparisonFilter { Value: not null } comparison && EnumOrder.IsOrdered(comparison.Operator))
        {
            filter = new NegatedOrderFilter(comparison);
        }

        var renderer = new CosmosValueRenderer(row, _enclosing.Select((outer, index) => (outer, index)).ToDictionary(pair => pair.index, pair => pair.outer), taken, _forms);
        var sql = renderer.Test(filter, definite);

        // The SDK works a call that reads no member out by itself, and this one is no method: a test of an empty list reads the document.
        return CosmosMarker.Create(sql, renderer.Members.Count > 0 ? renderer.Members : [row]);
    }

    /// <summary>Whether a test is one the SDK is not to translate: it computes, or compares a date or a float.</summary>
    private bool Computes(QueryFilter filter, ParameterExpression row, IReadOnlyDictionary<(ParameterExpression, string), MemberExpression> taken) => filter switch
    {
        // x.Name.Equals(x.Alias, ignoring case): the SDK has STRINGEQUALS for it, and says what a null on either side answers.
        ValueFilter { Left: FunctionValue { Method: null, Arguments: [ColumnValue] }, Right: FunctionValue { Function: ValueFunction.Lower, Method: null, Arguments: [ColumnValue] } } => false,
        ValueFilter or ValueInFilter or ValueTextFilter or EmptyTextFilter => true,
        _ when IsItsOwn(filter, row, taken) => true,
        // The SDK writes a float with the digits of a double (0.10000000149011612), where the serializer gave the document its own (0.1).
        ComparisonFilter { Value: float single } comparison => float.IsFinite(single) && IsNumber(comparison.Member, row, taken),
        InFilter among when among.Values.Any(value => value is float) =>
            among.Values.All(value => value is null or float) && IsNumber(among.Member, row, taken),
        // The SDK compares a date as its text, and "10:00:00Z" is after "10:00:00.5Z" as one.
        ComparisonFilter { Value: DateTime or DateTimeOffset } comparison => IsText(comparison.Member, row, taken, ordered: true),
        InFilter among => among.Values.Any(value => value is DateTime or DateTimeOffset) && IsText(among.Member, row, taken, ordered: true),
        ComparisonFilter { Value: ParameterMember } comparison => IsText(comparison.Member, row, taken, EnumOrder.IsOrdered(comparison.Operator)),
        NegatedOrderFilter negated => Computes(negated.Reversed, row, taken),
        LogicalFilter logical => logical.Operands.Any(operand => Computes(operand, row, taken)),
        _ => false,
    };

    /// <summary>Whether a test compares a member with a value that the SDK would not write as the member is written: it asks the value's type, and never the member's own converter.</summary>
    private bool IsItsOwn(QueryFilter filter, ParameterExpression row, IReadOnlyDictionary<(ParameterExpression, string), MemberExpression> taken)
    {
        return filter switch
        {
            ComparisonFilter { Value: null } nothing => Read(row, nothing.Member) is { } member && _forms!.NullOf(member) is not null,
            ComparisonFilter { Value: ParameterMember outer } comparison => Is(row, comparison.Member) || Is(_enclosing[outer.Parameter], outer.Path),
            ComparisonFilter comparison => Is(row, comparison.Member),
            InFilter among => Is(row, among.Member),
            StringFilter text => Is(row, text.Member),
            TextFilter text => Is(row, text.Member),
            _ => false,
        };

        bool Is(ParameterExpression owner, string path) => Read(owner, path) is { } member && _forms!.IsItsOwn(member);

        MemberInfo? Read(ParameterExpression owner, string path) => CosmosValueRenderer.Member(owner, path, taken)?.Member;
    }

    /// <summary>
    ///     The members a test reads that the document's own type does not have, by the path each is known by: a document, or a part
    ///     of one, was taken for another type (<c>((Cruise)x).Boards</c>).
    /// </summary>
    private sealed class Taken : ExpressionVisitor
    {
        private readonly Dictionary<(ParameterExpression Owner, string Path), MemberExpression> _members = [];
        private readonly Dictionary<(ParameterExpression Owner, string Path), MemberInfo> _read = [];

        /// <exception cref="NotSupportedException">The test reads two members of one name, the second one hiding the first.</exception>
        public static IReadOnlyDictionary<(ParameterExpression Owner, string Path), MemberExpression> In(Expression test)
        {
            var taken = new Taken();
            taken.Visit(test);
            return taken._members;
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            var parts = new Stack<string>();
            Expression? current = node;
            while (current is MemberExpression member)
            {
                if (Nullable.GetUnderlyingType(member.Member.DeclaringType!) is null)
                {
                    parts.Push(member.Member.Name);
                }

                current = member.Expression;
                while (current is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs } cast)
                {
                    current = cast.Operand;
                }
            }

            if (current is ParameterExpression owner && Nullable.GetUnderlyingType(node.Member.DeclaringType!) is null)
            {
                Read((owner, string.Join('.', parts)), node);
            }

            return base.VisitMember(node);
        }

        private void Read((ParameterExpression Owner, string Path) key, MemberExpression node)
        {
            // One the type has is read as the type declares it, though the test names an interface's; one a derived type hides it with is not it.
            var own = CosmosValueRenderer.Member(key.Owner, key.Path, new Dictionary<(ParameterExpression, string), MemberExpression>())?.Member;
            var read = own is null || (own.DeclaringType != node.Member.DeclaringType && own.DeclaringType!.IsAssignableFrom(node.Member.DeclaringType)) ? node.Member : own;
            if (!_read.TryAdd(key, read))
            {
                // The same one, where an interface names it.
                if (_read[key].DeclaringType != read.DeclaringType && _read[key].DeclaringType!.IsClass && read.DeclaringType!.IsClass)
                {
                    throw new NotSupportedException($"A test on Cosmos DB reads one member named '{key.Path}', and '{node}' is another of that name. Test each apart.");
                }
            }
            else if (read != own)
            {
                // The SDK has no "as", and a cast is as much to it: the member's name.
                _members.Add(key, (MemberExpression)new Casts().Visit(node));
            }
        }

        private sealed class Casts : ExpressionVisitor
        {
            protected override Expression VisitUnary(UnaryExpression node) =>
                node.NodeType == ExpressionType.TypeAs ? Expression.Convert(Visit(node.Operand), node.Type) : base.VisitUnary(node);
        }
    }

    /// <summary>Whether a document holds a member as a text that does not compare as the member does: a date, or a label by its order.</summary>
    private bool IsText(string path, ParameterExpression row, IReadOnlyDictionary<(ParameterExpression, string), MemberExpression> taken, bool ordered) =>
        CosmosValueRenderer.Member(row, path, taken)?.Member is { } member
        && _forms!.Of(member) is var form && (form is CosmosStoredForm.Date or CosmosStoredForm.UtcDate || (ordered && form == CosmosStoredForm.Label));

    /// <summary>Whether a document holds a member as the number it is.</summary>
    private bool IsNumber(string path, ParameterExpression row, IReadOnlyDictionary<(ParameterExpression, string), MemberExpression> taken) =>
        CosmosValueRenderer.Member(row, path, taken)?.Member is { } member && _forms!.Of(member) == CosmosStoredForm.Value;

    /// <summary>Whether every function a test calls is one this engine knows, and everything it asks is one a document can be asked.</summary>
    private static bool IsKnown(QueryFilter filter) => filter switch
    {
        ValueFilter values => IsKnown(values.Left) && IsKnown(values.Right),
        ValueInFilter among => IsKnown(among.Value),
        ValueTextFilter text => IsKnown(text.Text) && IsKnown(text.Part),
        EmptyTextFilter empty => IsKnown(empty.Text),
        NegatedOrderFilter negated => IsKnown(negated.Reversed),
        LogicalFilter logical => logical.Operands.All(IsKnown),
        ConstantFilter or ComparisonFilter { Value: not SetScalar } or InFilter or StringFilter or TextFilter => true,
        _ => false,
    };

    private static bool IsKnown(QueryValue value) => value switch
    {
        FunctionValue function => function.Function != ValueFunction.Named && function.Arguments.All(IsKnown),
        ArithmeticValue arithmetic => IsKnown(arithmetic.Left) && IsKnown(arithmetic.Right),
        NegatedValue negated => IsKnown(negated.Operand),
        WidenedValue widened => IsKnown(widened.Operand),
        TruncatedValue truncated => IsKnown(truncated.Operand),
        DefaultedValue defaulted => IsKnown(defaulted.Value) && IsKnown(defaulted.Other),
        ConditionalValue conditional => IsKnown(conditional.Test) && IsKnown(conditional.WhenTrue) && IsKnown(conditional.Otherwise),
        _ => true,
    };

    // ---------------------------------------------------------------- what stays the SDK's

    /// <summary>Refuses, in a clause the SDK translates, what it gets wrong without a word.</summary>
    /// <param name="forms">What a document holds for each member; <c>null</c> where the application runs the query itself, and a repository would have rendered it.</param>
    private sealed class Mistaken(CosmosStoredForms? forms) : ExpressionVisitor
    {
        private static readonly HashSet<Type> Dates = [typeof(DateTime), typeof(DateTimeOffset), typeof(TimeSpan), typeof(DateOnly), typeof(TimeOnly)];

        /// <summary>An embedded list's predicate answers for itself.</summary>
        protected override Expression VisitLambda<T>(Expression<T> node) => node;

        protected override Expression VisitMember(MemberExpression node) =>
            node is not { Expression: { } owner, Member.DeclaringType: { } declaring } || !owner.ReadsParameter() ? base.VisitMember(node)
            : Dates.Contains(declaring) ? throw Refused(node, "a document holds the date as a text, which has no such member")
            : node.Member.Name == nameof(ICollection.Count) && typeof(IEnumerable).IsAssignableFrom(declaring) ? Counted(node, owner)
            : base.VisitMember(node);

        protected override Expression VisitUnary(UnaryExpression node) =>
            !node.ReadsParameter() ? base.VisitUnary(node)
            : ValueInterpreter.DropsFraction(node) ? throw Refused(node, "the cast would keep the fraction C# drops")
            : node.NodeType == ExpressionType.ArrayLength ? Counted(node, node.Operand)
            : base.VisitUnary(node);

        /// <summary>x.Lines.Count: the SDK reads it as a member of the list, which no document has, and Count() as what it is.</summary>
        private Expression Counted(Expression node, Expression list) =>
            forms is not null && CosmosStoredForms.Walked(list.Type) is { } element && Uncast(list) switch
            {
                MemberExpression { Member: var member } => !ValueInterpreter.IsCollection(member.DeclaringType) && forms.IsList(member),
                // One of a list of lists; what is made of a member says nothing of how a document holds it.
                ParameterExpression or IndexExpression or BinaryExpression { NodeType: ExpressionType.ArrayIndex } or MethodCallExpression { Method.Name: "get_Item" } => forms.IsList(Uncast(list).Type),
                _ => false,
            }
                ? Expression.Call(typeof(Enumerable), nameof(Enumerable.Count), [element], Visit(list))
                : throw Refused(node, "the SDK reads it as a member of the list, which a document does not hold; call Count()");

        private static Expression Uncast(Expression list) => list is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs } cast ? Uncast(cast.Operand) : list;

        protected override Expression VisitBinary(BinaryExpression node) =>
            node.NodeType == ExpressionType.Divide && ValueInterpreter.Integral(node.Type) && node.ReadsParameter()
                ? throw Refused(node, "the division would keep the fraction C# drops")
                : base.VisitBinary(node);

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.ReadsParameter())
            {
                if ((node.Method.DeclaringType == typeof(Math) || node.Method.DeclaringType == typeof(decimal)) && node.Method.Name == nameof(Math.Round))
                {
                    throw Refused(node, "Cosmos DB rounds a half away from zero, and C# to the even neighbour");
                }

                if (node.Method.DeclaringType == typeof(string) && node.Method.Name == "get_Chars")
                {
                    throw Refused(node, "a letter would be compared as its number; compare Substring(index, 1) with a text");
                }

                if (node is { Object: MethodCallExpression or BinaryExpression, Method.Name: nameof(string.StartsWith) or nameof(string.EndsWith) or nameof(string.Contains) }
                    && node.Method.DeclaringType == typeof(string) && CosmosNulls.IsNull(node.Arguments[0]))
                {
                    throw Refused(node, "C# throws over a null text, and Cosmos DB would find neither the document nor its opposite");
                }
            }

            return base.VisitMethodCall(node);
        }

        private NotSupportedException Refused(Expression part, string reason) =>
            new($"'{part}' has no exact translation to Cosmos DB in this filter: {reason}." + (forms is null ? " Read through the repository, which writes it out." : string.Empty));
    }
}
