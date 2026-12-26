using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using eQuantic.Linq.Expressions;
using eQuantic.Linq.Expressions.Nodes;

namespace eQuantic.Core.Data.Query;

/// <summary>
///     Interprets a typed predicate into the dialect-agnostic <see cref="QueryFilter" /> model. It first transforms
///     the predicate into eQuantic.Linq.Expressions' structured node model (<see cref="ExpressionSerializer.ToNode" />),
///     which partial-evaluates captured variables and computed sub-trees into constants and normalizes the tree — so
///     the visitor only ever meets columns and folded values, never closures or compiler plumbing. It then walks
///     those nodes: a parameter-rooted member access is a column, every other operand is a constant. It covers the
///     shapes real stores can express: comparisons; <c>IN</c> (from <c>Contains</c> and from OR-ed equalities on one
///     member); collection <c>CONTAINS</c>/<c>CONTAINS KEY</c>; boolean members (<c>x =&gt; x.Flag</c>);
///     negation, pushed into the comparison where possible; and clauses that read no member, which decide or go away
///     (<see cref="ConstantFilter" />). Providers render the result to their query dialect.
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public static partial class FilterInterpreter
{
    /// <summary>
    ///     The parameter whose members are the columns of the row being tested, while a lambda is interpreted in
    ///     scope (<see cref="Interpret(LambdaNode, ExpressionNode)" />): members read from any other parameter belong to an
    ///     enclosing row and become <see cref="ParameterMember" /> values. Unset, every parameter-rooted member is a
    ///     column — a top-level predicate has only one parameter. Interpretation never awaits, so the scope cannot
    ///     leak across threads.
    /// </summary>
    [ThreadStatic]
    private static int? _row;

    /// <summary>Interprets a predicate into the filter model.</summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="predicate">The predicate.</param>
    public static QueryFilter Interpret<TEntity>(Expression<Func<TEntity, bool>> predicate) => Interpret((LambdaExpression)predicate);

    /// <summary>Interprets a predicate lambda into the filter model (untyped overload, for reflected predicates).</summary>
    /// <param name="predicate">The predicate lambda (its first parameter is the entity).</param>
    public static QueryFilter Interpret(LambdaExpression predicate)
    {
        // Transform to the structured node model: closures/captured variables and any parameter-free sub-tree are
        // folded to constants, so the visitor below deals only with parameter-rooted members and literal values.
        // A row the lambda does not declare is one around it, never the one tested.
        return Interpret(ToNode(predicate));
    }

    /// <summary>
    ///     Converts a predicate into its node-model form — one partial-evaluation pass. Engines that split a
    ///     predicate (pushdown conjuncts, OR branches) convert once and interpret each part with
    ///     <see cref="Interpret(ExpressionNode)" />.
    /// </summary>
    /// <param name="predicate">The predicate lambda.</param>
    public static LambdaNode ToNode(LambdaExpression predicate) => (LambdaNode)NodeEvaluation.ToNode(predicate);

    /// <summary>Interprets a node-model predicate body (or one of its conjuncts/branches) into the filter model.</summary>
    /// <param name="body">The predicate body node.</param>
    /// <exception cref="NotSupportedException">It reads two rows, and nothing here says which one is tested.</exception>
    public static QueryFilter Interpret(ExpressionNode body)
    {
        var rows = new Dictionary<int, ParameterNode>();
        Free(body, [], rows);
        return rows.Count > 1
            ? throw new NotSupportedException($"A test that reads '{string.Join("' and '", rows.Values.Select(row => row.Name))}' compares two rows, and only one is read here.")
            : Visit(body);
    }

    /// <summary>
    ///     Interprets a lambda in its own scope: its parameter's members are the tested row's columns, and a member
    ///     of any enclosing lambda's parameter is a <see cref="ParameterMember" /> — the correlation of a predicate
    ///     over a set (<c>newer =&gt; newer.CustomerId == order.CustomerId</c>).
    /// </summary>
    /// <param name="lambda">The lambda node.</param>
    /// <param name="body">The part of its body to interpret; the whole body when omitted.</param>
    internal static QueryFilter Interpret(LambdaNode lambda, ExpressionNode? body = null)
    {
        var enclosing = _row;
        _row = lambda.Parameters is [var parameter, ..] ? parameter.Id : null;
        try
        {
            return Visit(body ?? lambda.Body);
        }
        finally
        {
            _row = enclosing;
        }
    }

    /// <summary>
    ///     Reads an operand as the model's value for it: a member of the tested row (<see cref="RowMember" />), a
    ///     member of an enclosing row (<see cref="ParameterMember" />), a scalar of a set (<see cref="SetScalar" />),
    ///     or a constant.
    /// </summary>
    /// <param name="lambda">The lambda the operand belongs to.</param>
    /// <param name="node">The operand.</param>
    internal static object? Operand(LambdaNode lambda, ExpressionNode node)
    {
        var enclosing = _row;
        _row = lambda.Parameters is [var parameter, ..] ? parameter.Id : null;
        try
        {
            return Operand(node);
        }
        finally
        {
            _row = enclosing;
        }
    }

    /// <summary>The member path a key selector reads from its parameter — <c>x =&gt; x.Customer.Name</c> → <c>Customer.Name</c>.</summary>
    /// <param name="selector">The selector lambda.</param>
    internal static string? KeyPath(LambdaNode selector)
    {
        var enclosing = _row;
        _row = selector.Parameters is [var parameter, ..] ? parameter.Id : null;
        try
        {
            return Path(selector.Body);
        }
        finally
        {
            _row = enclosing;
        }
    }

    /// <summary>
    ///     Rebuilds a typed predicate for a body node of a converted lambda — e.g. a conjunct the dialect refused,
    ///     handed back as a compilable expression for client-side residual evaluation.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="lambda">The converted lambda the node came from (its parameters anchor the rebuild).</param>
    /// <param name="body">The body node to rebuild.</param>
    public static Expression<Func<TEntity, bool>> RebuildPredicate<TEntity>(LambdaNode lambda, ExpressionNode body) =>
        (Expression<Func<TEntity, bool>>)NodeEvaluation.ToExpression(new LambdaNode { Parameters = lambda.Parameters, Body = body });

    private static QueryFilter Visit(ExpressionNode node)
    {
        node = Unwrap(node);
        return node switch
        {
            BinaryNode binary => Binary(binary),
            UnaryNode { NodeType: ExpressionType.Not, Operand: { } operand } => Negate(operand),
            MethodCallNode call => Call(call),
            ConstantNode { Value: bool known } => new ConstantFilter(known),
            ConditionalNode conditional => Either(conditional),
            _ when HasValue(node) is { } nullable => Presence(nullable, present: true),
            MemberNode member when Path(member) is { } column => new ComparisonFilter(column, ComparisonOperator.Equal, true),
            _ => throw Unsupported(node),
        };
    }

    private static QueryFilter Binary(BinaryNode binary)
    {
        switch (binary.NodeType)
        {
            case ExpressionType.AndAlso or ExpressionType.And:
                return And(Visit(binary.Left), Visit(binary.Right));
            case ExpressionType.OrElse or ExpressionType.Or:
                return Or(Visit(binary.Left), Visit(binary.Right));
            case ExpressionType.ExclusiveOr:
                return Compare(binary, ComparisonOperator.NotEqual);
            case ExpressionType.Coalesce:
                return Defaulted(binary);
        }

        if (TryNormalizeCompareTo(binary, out var normalized))
        {
            return normalized;
        }

        return Compare(binary, Comparison(binary.NodeType));
    }

    /// <summary>
    ///     Normalizes <c>left.CompareTo(right) &lt;op&gt; 0</c> into the direct comparison — the shape ordered
    ///     comparisons take for types without comparison operators (string, Guid), e.g. keyset paging predicates.
    /// </summary>
    private static bool TryNormalizeCompareTo(BinaryNode binary, out QueryFilter filter)
    {
        filter = null!;
        if (!TryComparison(binary.NodeType, out var op))
        {
            return false;
        }

        if (IsZero(binary.Right) && CompareToCall(binary.Left, op) is { } left)
        {
            filter = left;
            return true;
        }

        if (IsZero(binary.Left) && CompareToCall(binary.Right, Flip(op)) is { } right)
        {
            filter = right;
            return true;
        }

        return false;
    }

    private static bool IsZero(ExpressionNode node) =>
        Unwrap(node) is ConstantNode { Value: 0 };

    private static QueryFilter? CompareToCall(ExpressionNode node, ComparisonOperator op)
    {
        if (Unwrap(node) is not MethodCallNode { Method.Name: nameof(IComparable.CompareTo), Object: { } receiver, Arguments: [var argument] })
        {
            return null;
        }

        return Path(receiver) is { } member && !ReadsRow(argument)
            ? NodeEvaluation.TryValue(argument, out var value) ? new ComparisonFilter(member, op, value) : null
            : Computed(receiver, op, argument);
    }

    private static QueryFilter Compare(BinaryNode binary, ComparisonOperator op)
    {
        // A scalar of a set compared to anything — orders.Count(...) > 1, order.PlacedAt == orders.Max(...) —
        // keeps the scalar on the left; it must be recognised before the operands are read as values, because
        // reading it as a value would run the recording.
        if (SetExpressions.TryScalar(binary.Left, out var leftScalar))
        {
            return new SetComparisonFilter(leftScalar, op, Operand(binary.Right));
        }

        if (SetExpressions.TryScalar(binary.Right, out var rightScalar))
        {
            return new SetComparisonFilter(rightScalar, Flip(op), Operand(binary.Left));
        }

        // (x.Quantity > 2) == false, x.ShippedAt.HasValue == true, either side: the test itself, or its negation.
        if ((Answered(binary.Left, op, binary.Right) ?? Answered(binary.Right, op, binary.Left)) is { } test)
        {
            return test;
        }

        // x.Name.ToLower() == v (or ToUpper, either side): the member's folded text against the value as it is.
        if (op is ComparisonOperator.Equal or ComparisonOperator.NotEqual
            && (CaseFolded(binary.Left, binary.Right, out var folded) || CaseFolded(binary.Right, binary.Left, out folded)))
        {
            return op == ComparisonOperator.Equal ? folded : NotText(folded);
        }

        // x.Name.ToLower() == null (or !=, ToUpper, either side): null folds to null and a text folds to a text, so it is
        // the member's own null test, as the residual reads it (PredicateNormalizer.CompileResidual) and as the document
        // stores answer it.
        if (op is ComparisonOperator.Equal or ComparisonOperator.NotEqual
            && (FoldedNull(binary.Left, binary.Right) ?? FoldedNull(binary.Right, binary.Left)) is { } nullable)
        {
            return new ComparisonFilter(nullable, op, null);
        }

        if (Path(binary.Left) is { } leftMember && IsValue(binary.Right) && !(IsRounded(binary.Left) && Value(binary.Right) is not null))
        {
            return new ComparisonFilter(leftMember, op, Value(binary.Right));
        }

        if (Path(binary.Right) is { } rightMember && IsValue(binary.Left) && !(IsRounded(binary.Right) && Value(binary.Left) is not null))
        {
            return new ComparisonFilter(rightMember, Flip(op), Value(binary.Left));
        }

        // A function the application named: the dialect's registry decides whether it translates.
        if (TryFunction(binary.Left, out var function, out var member, out var arguments) && IsValue(binary.Right))
        {
            return new FunctionFilter(function, member, arguments, op, Value(binary.Right));
        }

        if (TryFunction(binary.Right, out function, out member, out arguments) && IsValue(binary.Left))
        {
            return new FunctionFilter(function, member, arguments, Flip(op), Value(binary.Left));
        }

        return Computed(binary.Left, op, binary.Right);
    }

    private static QueryFilter Negate(ExpressionNode operand)
    {
        operand = Unwrap(operand);

        if (HasValue(operand) is { } nullable)
        {
            return Presence(nullable, present: false);
        }

        if (operand is MemberNode member && Path(member) is { } column)
        {
            // !x.Fragile.Value, where C# throws for a null: a flag without a value is not a true one.
            return IsNullableValue(operand)
                ? new ComparisonFilter(column, ComparisonOperator.NotEqual, true)
                : new ComparisonFilter(column, ComparisonOperator.Equal, false);
        }

        if (operand is BinaryNode binary && TryComparison(binary.NodeType, out var op))
        {
            // C# lifts an ordered comparison of a nullable member, and a lifted comparison is false for null: its
            // negation holds for null, which the reversed comparison alone would not say (null <= v is not true either).
            var negated = Compare(binary, Negated(op));
            if (EnumOrder.IsOrdered(op) && negated is SetComparisonFilter or ComparisonFilter { Value: ParameterMember } or FunctionFilter or ValueFilter)
            {
                // The store reads or computes what is compared, and it knows which side can be null.
                return new NegatedOrderFilter(negated);
            }

            return op is not (ComparisonOperator.Equal or ComparisonOperator.NotEqual) && Lifted(binary)
                                                                                     && negated is ComparisonFilter { Value: not null } comparison
                ? new LogicalFilter(LogicalOperator.Or, [negated, new ComparisonFilter(comparison.Member, ComparisonOperator.Equal, null)])
                : negated;
        }

        return Visit(operand) switch
        {
            ConstantFilter known => new ConstantFilter(!known.Value),
            TextFilter text => NotText(text),
            var visited => new LogicalFilter(LogicalOperator.Not, [visited]),
        };
    }

    /// <summary>
    ///     The negation of a text test: a member that is null fails <c>string.Equals(x.Name, v, comparison)</c> (C# answers
    ///     false), so it passes the negation, as it passes <c>x.Name != v</c>; the store's NOT alone would drop it.
    /// </summary>
    private static QueryFilter NotText(QueryFilter text) =>
        text is TextFilter { Match: TextMatch.Equals } equality
            ? new LogicalFilter(LogicalOperator.Or,
                [new LogicalFilter(LogicalOperator.Not, [text]), new ComparisonFilter(equality.Member, ComparisonOperator.Equal, null)])
            : new LogicalFilter(LogicalOperator.Not, [text]);

    /// <summary>
    ///     Whether a comparison is lifted: the compiler typed one of its sides nullable, or it reads the value of one, whose null
    ///     (which C# throws for) is answered as the lifted comparison answers it.
    /// </summary>
    private static bool Lifted(BinaryNode binary) =>
        Nullable(binary.Left) || Nullable(binary.Right) || IsNullableValue(binary.Left) || IsNullableValue(binary.Right);

    private static bool Nullable(ExpressionNode node) => node switch
    {
        UnaryNode { Type.Name: { } name } => name.StartsWith("System.Nullable", StringComparison.Ordinal),
        ConstantNode { Type.Name: { } name } => name.StartsWith("System.Nullable", StringComparison.Ordinal),
        _ => false,
    };

    private static QueryFilter And(QueryFilter left, QueryFilter right) => (left, right) switch
    {
        (ConstantFilter known, _) => known.Value ? right : left,
        (_, ConstantFilter known) => known.Value ? left : right,
        _ => new LogicalFilter(LogicalOperator.And, [left, right]),
    };

    private static QueryFilter Or(QueryFilter left, QueryFilter right)
    {
        if (left is ConstantFilter first)
        {
            return first.Value ? left : right;
        }

        if (right is ConstantFilter second)
        {
            return second.Value ? right : left;
        }

        // OR of equalities/INs on one member folds into a single IN (the shape key-value stores express as IN).
        if (TryValues(left, out var leftMember, out var leftValues)
            && TryValues(right, out var rightMember, out var rightValues)
            && leftMember == rightMember)
        {
            return new InFilter(leftMember, [.. leftValues, .. rightValues]);
        }

        return new LogicalFilter(LogicalOperator.Or, [left, right]);
    }

    private static QueryFilter Call(MethodCallNode call)
    {
        // A predicate over a set of the read's own recording — orders.Any(...), orders.All(...),
        // orders.Select(...).Contains(...) — is kept whole for the provider to translate as a subquery.
        if (SetExpressions.TryFilter(call, Operand, out var setFilter))
        {
            return setFilter;
        }

        if (TryText(call, out var textFilter))
        {
            return textFilter;
        }

        // string.StartsWith / EndsWith / Contains over a member — the single-argument overloads only, so the
        // store's collation decides case sensitivity exactly as string equality already does.
        if (call.Method.Name is nameof(string.StartsWith) or nameof(string.EndsWith)
            && call.Object is { } receiver && Path(receiver) is { } stringMember && call.Arguments is [var soleArgument]
            && !ReadsRow(soleArgument) && Value(soleArgument) is string affix)
        {
            return new StringFilter(stringMember,
                call.Method.Name == nameof(string.StartsWith) ? StringOperator.StartsWith : StringOperator.EndsWith, affix);
        }

        if (call.Method.Name == "Contains" && IsStringMethod(call.Method)
            && call.Object is { } text && Path(text) is { } textMember && call.Arguments is [var fragmentArgument]
            && !ReadsRow(fragmentArgument) && Value(fragmentArgument) is string fragment)
        {
            return new StringFilter(textMember, StringOperator.Contains, fragment);
        }

        if (call.Method.Name == "Contains" && !IsStringMethod(call.Method) && TryMembership(call, out var membership))
        {
            return membership;
        }

        if (call.Method.Name == "ContainsKey" && call.Object is { } map && Path(map) is { } mapMember && call.Arguments is [var keyArgument])
        {
            return new CollectionFilter(mapMember, Value(keyArgument), key: true);
        }

        // What is asked of a text or a value the store computes, or of two members.
        if (ComputedCall(call) is { } computed)
        {
            return computed;
        }

        // Any other call over a member — instance (member.Fn(args)) or marker-style static (Fn(member, args)) —
        // becomes a named function: the dialect's registry decides whether it translates; unknown names degrade
        // to the gated residual, where the method's real body runs.
        if (TryFunction(call, out var function, out var functionMember, out var arguments))
        {
            return new FunctionFilter(function, functionMember, arguments, op: null, value: null);
        }

        throw Unsupported(call);
    }

    /// <summary>
    ///     Recognizes a membership test. What holds the values is the receiver of an instance call and the first argument of a
    ///     static one (<c>Enumerable.Contains(source, value)</c>, or the span form C# 14 binds an array to), whichever
    ///     operand is a member: a member there is a collection column the value is looked for in, and a member on the other side
    ///     is a column tested against a list of values.
    /// </summary>
    private static bool TryMembership(MethodCallNode call, out QueryFilter filter)
    {
        filter = null!;
        var operands = new List<ExpressionNode>();
        if (call.Object is not null)
        {
            operands.Add(call.Object);
        }

        if (call.Arguments is not null)
        {
            operands.AddRange(call.Arguments);
        }

        if (operands.Count is < 2 or > 3)
        {
            return false;
        }

        // The third operand is a comparer: with none, the values compare by the store's own equality; no store takes another.
        // A static call with three that is not the framework's own is a function a dialect may translate.
        if (operands.Count == 3 && !(NodeEvaluation.TryValue(operands[2], out var comparer) && comparer is null))
        {
            return call.Object is null && !IsSequenceMethod(call.Method) ? false : throw Unsupported(call);
        }

        if (Path(operands[0]) is { } collection)
        {
            // A static call that is not the framework's own is a function a dialect may translate by its name.
            if (call.Object is null && !IsSequenceMethod(call.Method))
            {
                return false;
            }

            filter = new CollectionFilter(collection, Value(operands[1]), key: false);
            return true;
        }

        if (Path(operands[1]) is { } column && !IsRounded(operands[1]))
        {
            filter = new InFilter(column, Values(operands[0]));
            return true;
        }

        if ((call.Object is not null || IsSequenceMethod(call.Method)) && !ReadsRow(operands[0]) && ReadsRow(operands[1]))
        {
            filter = Among(Read(operands[1]), Values(operands[0]));
            return true;
        }

        return false;
    }

    private static bool IsSequenceMethod(eQuantic.Linq.Expressions.Metadata.MethodRef method) =>
        method.DeclaringType?.Name is { } name
        && (name.EndsWith(nameof(Enumerable), StringComparison.Ordinal) || name.EndsWith(nameof(MemoryExtensions), StringComparison.Ordinal));

    // ---------------------------------------------------------------- text without regard to case

    /// <summary>
    ///     Recognizes a text test that does not follow the store's collation: <c>string.Equals(x.Name, v, comparison)</c>,
    ///     <c>x.Name.Equals(v, comparison)</c>, <c>x.Name.Contains/StartsWith/EndsWith(v, comparison)</c> with a comparison
    ///     that ignores case, and <c>Equals</c>/<c>Contains</c>/<c>StartsWith</c>/<c>EndsWith</c> over <c>x.Name.ToLower()</c>
    ///     or <c>ToUpper()</c>.
    /// </summary>
    private static bool TryText(MethodCallNode call, out QueryFilter filter)
    {
        filter = null!;
        var arguments = call.Arguments ?? [];
        var match = call.Method.Name switch
        {
            nameof(string.Equals) => TextMatch.Equals,
            nameof(string.StartsWith) => TextMatch.StartsWith,
            nameof(string.EndsWith) => TextMatch.EndsWith,
            nameof(string.Contains) => TextMatch.Contains,
            _ => (TextMatch?)null,
        };
        if (match is null || !IsStringMethod(call.Method))
        {
            return false;
        }

        // string.Equals(a, b, comparison): the member on either side.
        if (call.Object is null && match == TextMatch.Equals && arguments.Count == 3 && IgnoresCase(arguments[2]))
        {
            return Text(arguments[0], arguments[1], TextMatch.Equals, out filter) || Text(arguments[1], arguments[0], TextMatch.Equals, out filter);
        }

        if (call.Object is not { } receiver)
        {
            return false;
        }

        // x.Name.Op(v, comparison) — and v.Equals(x.Name, comparison).
        if (arguments.Count == 2 && IgnoresCase(arguments[1]))
        {
            return Text(receiver, arguments[0], match.Value, out filter)
                   || (match == TextMatch.Equals && Text(arguments[0], receiver, match.Value, out filter));
        }

        // x.Name.ToLower().Op(v)
        if (arguments.Count == 1 && Folding(receiver) is { } folding && NodeEvaluation.TryValue(arguments[0], out var value))
        {
            switch (value)
            {
                case string text:
                    filter = new TextFilter(folding.Member, match.Value, text, folding.Case);
                    return true;
                case null when match == TextMatch.Equals:
                    // x.Name.ToLower().Equals(null) holds for no row, as the residual reads it: a null member fails a text
                    // test, and a text never equals null. Written as that reading ("the member is a text, and its folded
                    // text is null"), it stays two-valued under a negation, which then holds for every row.
                    filter = new LogicalFilter(LogicalOperator.And,
                    [
                        new ComparisonFilter(folding.Member, ComparisonOperator.NotEqual, null),
                        new ComparisonFilter(folding.Member, ComparisonOperator.Equal, null),
                    ]);
                    return true;
            }
        }

        return false;
    }

    /// <summary>A case-ignoring test of <paramref name="memberNode" /> against <paramref name="valueNode" />, when they are a member and a value.</summary>
    private static bool Text(ExpressionNode memberNode, ExpressionNode valueNode, TextMatch match, out QueryFilter filter)
    {
        filter = null!;
        if (Path(memberNode) is not { } member || !NodeEvaluation.TryValue(valueNode, out var value))
        {
            return false;
        }

        filter = value switch
        {
            string text => new TextFilter(member, match, text, TextCase.Ignore),
            null when match == TextMatch.Equals => new ComparisonFilter(member, ComparisonOperator.Equal, null),
            _ => throw new NotSupportedException($"A text match of '{member}' needs a string value."),
        };
        return true;
    }

    /// <summary><c>x.Name.ToLower() == v</c>: the folded member on one side, a string value on the other.</summary>
    private static bool CaseFolded(ExpressionNode foldedNode, ExpressionNode valueNode, out QueryFilter filter)
    {
        filter = null!;
        if (Folding(foldedNode) is not { } folding || !NodeEvaluation.TryValue(valueNode, out var value) || value is not string text)
        {
            return false;
        }

        filter = new TextFilter(folding.Member, TextMatch.Equals, text, folding.Case);
        return true;
    }

    /// <summary>The member of <c>x.Name.ToLower() == null</c>: the folded member on one side, a null value on the other; else <c>null</c>.</summary>
    private static string? FoldedNull(ExpressionNode foldedNode, ExpressionNode valueNode) =>
        Folding(foldedNode) is { } folding && NodeEvaluation.TryValue(valueNode, out var value) && value is null ? folding.Member : null;

    /// <summary>The member and the case of <c>x.Name.ToLower()</c> / <c>ToLowerInvariant()</c> / <c>ToUpper()</c> / <c>ToUpperInvariant()</c>.</summary>
    private static (string Member, TextCase Case)? Folding(ExpressionNode node)
    {
        if (Unwrap(node) is not MethodCallNode { Object: { } receiver } call || call.Arguments is { Count: > 0 } || !IsStringMethod(call.Method)
            || Path(receiver) is not { } member)
        {
            return null;
        }

        return call.Method.Name switch
        {
            nameof(string.ToLower) or nameof(string.ToLowerInvariant) => (member, TextCase.Lower),
            nameof(string.ToUpper) or nameof(string.ToUpperInvariant) => (member, TextCase.Upper),
            _ => null,
        };
    }

    /// <summary>Whether the node is a <see cref="StringComparison" /> that ignores case (ordinal or invariant).</summary>
    private static bool IgnoresCase(ExpressionNode node) =>
        NodeEvaluation.TryValue(node, out var value) && value is StringComparison or int
                                                      && (StringComparison)Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture)
                                                      is StringComparison.OrdinalIgnoreCase or StringComparison.InvariantCultureIgnoreCase;

    /// <summary>
    ///     Recognizes a function over a member: an instance call whose receiver is a member chain, or a static
    ///     (marker) call whose first argument is one — every remaining argument must fold to a constant.
    /// </summary>
    private static bool TryFunction(ExpressionNode node, out string function, out string member, out IReadOnlyList<object?> arguments)
    {
        function = string.Empty;
        member = string.Empty;
        arguments = [];

        if (Unwrap(node) is not MethodCallNode call || IsKnown(call.Method))
        {
            return false;
        }

        if (call.Object is { } receiver && Path(receiver) is { } instanceMember)
        {
            return Collect(call, instanceMember, 0, ref function, ref member, ref arguments);
        }

        if (call.Object is null && call.Arguments is { Count: >= 1 } staticArguments && Path(staticArguments[0]) is { } markerMember)
        {
            return Collect(call, markerMember, 1, ref function, ref member, ref arguments);
        }

        return false;

        static bool Collect(MethodCallNode call, string memberPath, int skip,
            ref string function, ref string member, ref IReadOnlyList<object?> arguments)
        {
            var values = new List<object?>();
            var callArguments = call.Arguments ?? [];
            for (var index = skip; index < callArguments.Count; index++)
            {
                if (!NodeEvaluation.TryValue(callArguments[index], out var value))
                {
                    return false;
                }

                values.Add(value);
            }

            function = call.Method.Name;
            member = memberPath;
            arguments = values;
            return true;
        }
    }

    /// <summary>Whether the method is declared by <see cref="string" /> (disambiguates the two <c>Contains</c> shapes; the type reference may carry the alias or the full name).</summary>
    private static bool IsStringMethod(eQuantic.Linq.Expressions.Metadata.MethodRef method) =>
        method.DeclaringType?.Name is { } name
        && (name.Equals("string", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".String", StringComparison.Ordinal));

    // ---------------------------------------------------------------- helpers

    private static bool TryValues(QueryFilter filter, out string member, out IReadOnlyList<object?> values)
    {
        switch (filter)
        {
            case ComparisonFilter { Operator: ComparisonOperator.Equal, Value: not (RowMember or ParameterMember) } comparison:
                member = comparison.Member;
                values = [comparison.Value];
                return true;
            case InFilter inFilter:
                member = inFilter.Member;
                values = inFilter.Values;
                return true;
            default:
                member = string.Empty;
                values = [];
                return false;
        }
    }

    /// <summary>The dotted member path when the node is a member chain rooted at the lambda parameter; else null.</summary>
    private static string? Path(ExpressionNode node)
    {
        var parts = new List<string>();
        var current = Unwrap(node);
        while (current is MemberNode member)
        {
            if (IsComputed(member.Member))
            {
                return null;
            }

            // The value of a nullable member is the member: the null C# would throw for is the store's to answer.
            if (!IsNullable(member.Member.DeclaringType))
            {
                parts.Add(member.Member.Name);
            }

            current = member.Expression is null ? null : Unwrap(member.Expression);
        }

        if (current is not ParameterNode parameter || parts.Count == 0 || (_row is { } row && parameter.Id != row))
        {
            return null;
        }

        parts.Reverse();
        return string.Join(".", parts);
    }

    /// <summary>The member of an enclosing row the node reads, while a lambda is interpreted in scope; else null.</summary>
    private static ParameterMember? EnclosingMember(ExpressionNode node)
    {
        if (_row is not { } row)
        {
            return null;
        }

        var parts = new List<string>();
        var current = Unwrap(node);
        while (current is MemberNode member)
        {
            if (IsComputed(member.Member))
            {
                return null;
            }

            // The value of a nullable member is the member: the null C# would throw for is the store's to answer.
            if (!IsNullable(member.Member.DeclaringType))
            {
                parts.Add(member.Member.Name);
            }

            current = member.Expression is null ? null : Unwrap(member.Expression);
        }

        if (current is not ParameterNode parameter || parameter.Id == row || parts.Count == 0)
        {
            return null;
        }

        parts.Reverse();
        return new ParameterMember(Identity(parameter.Id), string.Join(".", parts));
    }

    /// <summary>
    ///     An operand as the model's value for it: a set scalar, a member of the tested row, a member of an
    ///     enclosing row, or a constant.
    /// </summary>
    private static object? Operand(ExpressionNode node)
    {
        if (SetExpressions.TryScalar(node, out var scalar))
        {
            return scalar;
        }

        return Path(node) is { } path ? new RowMember(path) : Value(node);
    }

    /// <summary>
    ///     The value of a constant operand — folded, or structural-but-parameter-free and evaluated by
    ///     <see cref="NodeEvaluation" /> (the same folding LINQ providers apply at translation time).
    /// </summary>
    private static object? Value(ExpressionNode node)
    {
        if (EnclosingMember(node) is { } enclosing)
        {
            return enclosing;
        }

        return NodeEvaluation.TryValue(node, out var value)
            ? value
            : throw new NotSupportedException("Each filter clause must compare a member to a constant value.");
    }

    /// <summary>The elements of a constant collection (folded, inline-structural, or evaluated parameter-free).</summary>
    private static IReadOnlyList<object?> Values(ExpressionNode node) =>
        NodeEvaluation.TryValues(node, out var values)
            ? values
            : throw new NotSupportedException("An IN clause requires a constant collection of values.");

    /// <summary>Strips compiler-inserted conversions so a member/constant underneath is reached.</summary>
    private static ExpressionNode Unwrap(ExpressionNode node) => NodeEvaluation.Unwrap(node);

    private static ComparisonOperator Comparison(ExpressionType nodeType) =>
        TryComparison(nodeType, out var op) ? op : throw new NotSupportedException($"The operator '{nodeType}' is not a supported comparison.");

    private static bool TryComparison(ExpressionType nodeType, out ComparisonOperator op)
    {
        op = nodeType switch
        {
            ExpressionType.Equal => ComparisonOperator.Equal,
            ExpressionType.NotEqual => ComparisonOperator.NotEqual,
            ExpressionType.GreaterThan => ComparisonOperator.GreaterThan,
            ExpressionType.GreaterThanOrEqual => ComparisonOperator.GreaterThanOrEqual,
            ExpressionType.LessThan => ComparisonOperator.LessThan,
            ExpressionType.LessThanOrEqual => ComparisonOperator.LessThanOrEqual,
            _ => (ComparisonOperator)(-1),
        };
        return (int)op >= 0;
    }

    private static ComparisonOperator Flip(ComparisonOperator op) => op switch
    {
        ComparisonOperator.GreaterThan => ComparisonOperator.LessThan,
        ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThanOrEqual,
        ComparisonOperator.LessThan => ComparisonOperator.GreaterThan,
        ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThanOrEqual,
        _ => op,
    };

    private static ComparisonOperator Negated(ComparisonOperator op) => op switch
    {
        ComparisonOperator.Equal => ComparisonOperator.NotEqual,
        ComparisonOperator.NotEqual => ComparisonOperator.Equal,
        ComparisonOperator.GreaterThan => ComparisonOperator.LessThanOrEqual,
        ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThan,
        ComparisonOperator.LessThan => ComparisonOperator.GreaterThanOrEqual,
        ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThan,
        _ => op,
    };

    private static NotSupportedException Unsupported(ExpressionNode node) =>
        new($"The filter shape '{node.GetType().Name}' is not supported.");
}
