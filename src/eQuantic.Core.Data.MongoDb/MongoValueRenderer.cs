using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using eQuantic.Core.Data.Query;
using eQuantic.Linq.Expressions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;

namespace eQuantic.Core.Data.MongoDb;

/// <summary>
///     Renders a test that computes as the filter document of a <c>$match</c>: a date compared with a value as a range of the
///     field itself, which an index serves, and anything else as an <c>$expr</c> that answers true or false, never null, so
///     that its negation is C#'s. A value is null when what it is computed from is null or not in the document, and a
///     comparison with it answers what a lifted one does.
/// </summary>
/// <param name="document">The type of the documents tested.</param>
internal sealed class MongoValueRenderer(Type document)
{
    /// <summary>The driver takes a date of no kind for one of the machine's own zone, and moves neither the first date nor the last.</summary>
    private static readonly Func<DateTime, DateTime> ByTheDriver = BsonUtils.ToUniversalTime;

    private int _bound;
    private bool _orders;

    /// <summary>The filter document of a test.</summary>
    /// <param name="filter">The test.</param>
    /// <exception cref="NotSupportedException">It holds something this renderer has no expression for.</exception>
    public BsonDocument Filter(QueryFilter filter) => Ranged(filter) ?? new BsonDocument("$expr", Test(filter));

    /// <summary>The expression of a value the documents are ordered by.</summary>
    /// <param name="value">The value.</param>
    /// <exception cref="NotSupportedException">It holds something this renderer has no expression for.</exception>
    public BsonValue Order(QueryValue value)
    {
        _orders = true;
        return Value(OwnDates.Ordered(value, Beside, Alone(value)));
    }

    // ---------------------------------------------------------------- ranges

    private BsonDocument? Ranged(QueryFilter filter) => filter switch
    {
        // What is no number is unequal to any, and in no range.
        ValueFilter { Operator: ComparisonOperator.NotEqual } values when SingleRange.Over(values, NotHeldOtherwise, hasInfinities: true) is not null =>
            Ranged(new ValueFilter(values.Left, ComparisonOperator.Equal, values.Right)) is { } equal ? new BsonDocument("$nor", new BsonArray { equal }) : null,
        ValueFilter values => (SingleRange.Over(values, NotHeldOtherwise, hasInfinities: true) ?? DateRanges.Over(values, keepsOffsets: false, Beside)) is { } range ? Range(range) : null,
        // Each year of a list is a range of its own.
        ValueInFilter { Values: { Count: > 0 } values } among =>
            values.Select(value => Ranged(new ValueFilter(among.Value, ComparisonOperator.Equal, new ConstantValue(value, value?.GetType() ?? typeof(object))))).ToList() is var ranges
            && ranges.All(range => range is not null)
                ? new BsonDocument("$or", new BsonArray(ranges))
                : null,
        _ => null,
    };

    private DateTime Beside(string member, DateTime date) => Taken(Field(member).Serializer)(date);

    /// <summary>
    ///     What the serializer of a member takes a date of the application's for. The driver's own digits, and whether it keeps
    ///     days alone, are of what the member holds and not of what is compared with a date computed from it.
    /// </summary>
    private static Func<DateTime, DateTime> Taken(IBsonSerializer serializer) => serializer switch
    {
        INullableSerializer nullable => Taken(nullable.ValueSerializer),
        DateTimeSerializer { DateOnly: true } => OwnDates.Clock,
        IMongoDateStorageSerializer => OwnDates.Moment,
        DateTimeSerializer => ByTheDriver,
        // One of the application's own is asked what it writes of the date, as beside the member itself: whether that is its clock,
        // its moment or its day is for it to say. A date in UTC is the moment it says, and below a millisecond is what BSON leaves out.
        _ => date => date.Kind != DateTimeKind.Utc && date != DateTime.MinValue && date != DateTime.MaxValue && Serialized(serializer, date) is BsonDateTime written
            ? written.ToUniversalTime().AddTicks(date.Ticks % TimeSpan.TicksPerMillisecond)
            : ByTheDriver(date),
    };

    private BsonDocument? Range(QueryFilter range)
    {
        switch (range)
        {
            case ConstantFilter known:
                return new BsonDocument(known.Value ? "$nor" : "$or", new BsonArray { new BsonDocument("_id", new BsonDocument("$in", new BsonArray())) });
            case ComparisonFilter { Value: null } absent:
                return new BsonDocument(Field(absent.Member).Name, absent.Operator == ComparisonOperator.Equal ? BsonNull.Value : new BsonDocument("$ne", BsonNull.Value));
            case ComparisonFilter { Value: double } single:
                var (number, held) = Field(single.Member);
                return Representation(held) == BsonType.Double ? new BsonDocument(number, new BsonDocument(Operator(single.Operator), Constant(single.Value))) : null;
            case ComparisonFilter bound:
                var (field, serializer) = Field(bound.Member);
                // The server keeps milliseconds: a bound between two of them would be another moment.
                return Ticks(bound.Value) % TimeSpan.TicksPerMillisecond == 0 && Representation(serializer) == BsonType.DateTime
                    ? new BsonDocument(field, new BsonDocument(Operator(bound.Operator), Constant(bound.Value)))
                    : null;
            case NegatedOrderFilter { Reversed: ComparisonFilter reversed }:
                return Range(reversed) is { } holds
                    ? new BsonDocument("$or", new BsonArray { holds, new BsonDocument(Field(reversed.Member).Name, BsonNull.Value) })
                    : null;
            case LogicalFilter { Operator: LogicalOperator.And or LogicalOperator.Or } logical:
                var operands = logical.Operands.Select(Range).ToList();
                return operands.All(operand => operand is not null)
                    ? new BsonDocument(logical.Operator == LogicalOperator.And ? "$and" : "$or", new BsonArray(operands))
                    : null;
            default:
                return null;
        }

        static long Ticks(object? value) => value switch
        {
            DateTime moment => moment.Ticks,
            DateTimeOffset moment => moment.Ticks,
            _ => 1,
        };
    }

    // ---------------------------------------------------------------- tests

    /// <summary>
    ///     A test of a decimal cast to a double, with the cast in it; <c>null</c> for any other. The other stores take one for the
    ///     other as C# does, and MongoDB compares the two exactly: the double <c>9.9</c> is a little more than <c>9.9m</c>.
    /// </summary>
    public static QueryFilter? Doubled(QueryFilter filter, Type document)
    {
        return filter switch
        {
            ComparisonFilter { Value: double value } comparison when Cast(comparison.Member) is { } cast =>
                new ValueFilter(cast, comparison.Operator, new ConstantValue(value, typeof(double))),
            InFilter among when among.Values.Any(value => value is double) && Cast(among.Member) is { } cast =>
                among.Values.All(value => value is null or double)
                    ? new ValueInFilter(cast, among.Values)
                    // (double)x.Total == 2.345 || x.Total == 9.9m: each compared as the number it was written as.
                    : new LogicalFilter(LogicalOperator.Or,
                        [new ValueInFilter(cast, [.. among.Values.Where(value => value is double)]), new InFilter(among.Member, [.. among.Values.Where(value => value is not double)])]),
            _ => null,
        };

        WidenedValue? Cast(string path)
        {
            Type? type = document;
            foreach (var name in path.Split('.'))
            {
                type = type?.GetProperty(name)?.PropertyType;
            }

            return type == typeof(decimal) ? new WidenedValue(new ColumnValue(path, type), typeof(double))
                : type == typeof(decimal?) ? new WidenedValue(new ColumnValue(path, type), typeof(double?))
                : null;
        }
    }

    private BsonValue Test(QueryFilter filter, bool holdsForNull = false)
    {
        switch (Doubled(filter, document) ?? filter)
        {
            case ConstantFilter known:
                return known.Value;
            case LogicalFilter { Operator: LogicalOperator.Not, Operands: [var operand] }:
                return Call("$not", Test(operand));
            case LogicalFilter { Operator: LogicalOperator.And or LogicalOperator.Or } logical:
                return new BsonDocument(logical.Operator == LogicalOperator.And ? "$and" : "$or", new BsonArray(logical.Operands.Select(operand => Test(operand))));
            case NegatedOrderFilter negated:
                return Test(negated.Reversed, holdsForNull: true);
            case ComparisonFilter { Value: not (null or ParameterMember or SetScalar) } ranked when EnumOrder.IsOrdered(ranked.Operator) && IsLabelled(ranked.Member):
                // An enum kept as its labels orders by its members' values: the labels whose member satisfies the comparison.
                var (label, labels) = Field(ranked.Member);
                var satisfying = Call("$in", Present("$" + label, CanBeNull(ranked.Member)), new BsonArray(
                    EnumOrder.Satisfying(Unwrapped(labels.ValueType), ranked.Operator, ranked.Value).Select(member => Literal(Serialized(labels, member)))));
                return holdsForNull && CanBeNull(ranked.Member) ? Call("$or", IsNull("$" + label), satisfying) : satisfying;
            case ComparisonFilter { Value: not (ParameterMember or SetScalar) } comparison:
                var (field, serializer) = Field(comparison.Member);
                return Compare("$" + field, CanBeNull(comparison.Member), comparison.Operator,
                    comparison.Value is null ? BsonNull.Value : Literal(Serialized(Ordered(comparison.Operator, serializer), comparison.Value)),
                    comparison.Value is null, holdsForNull);
            case ValueFilter chosen when ValueChoices.Apart(chosen, IsLabelled, holdsForNull) is { } apart:
                return Test(apart);
            case ValueInFilter chosen when ValueChoices.Apart(chosen, IsLabelled) is { } apart:
                return Test(apart);
            case ValueFilter own when OwnDates.Read(own, Beside, Alone(own.Left, own.Right), NotHeldOtherwise, holdsForNull) is { } read:
                return Test(read, holdsForNull);
            case ValueInFilter own when OwnDates.Read(own, Beside, Alone(own.Value), NotHeldOtherwise) is { } read:
                return Test(read);
            case ValueFilter values:
                return Compare(Value(Native(values.Left)), CanBeNull(values.Left), values.Operator, Value(Native(values.Right)), CanBeNull(values.Right), holdsForNull);
            case ValueInFilter among:
                return Call("$in", Present(Value(among.Value), CanBeNull(among.Value)), new BsonArray(among.Values.Select(Constant)));
            case InFilter among:
                var (listed, elements) = Field(among.Member);
                return Call("$in", Present("$" + listed, CanBeNull(among.Member)),
                    new BsonArray(among.Values.Select(value => value is null ? BsonNull.Value : Literal(Serialized(elements, value)))));
            case ValueTextFilter text:
                return Matches(text);
            case StringFilter text:
                return Matches(new ValueTextFilter(Text(text.Member), text.Operator switch
                {
                    StringOperator.StartsWith => TextMatch.StartsWith,
                    StringOperator.EndsWith => TextMatch.EndsWith,
                    _ => TextMatch.Contains,
                }, new ConstantValue(text.Value, typeof(string)), ignoresCase: false));
            case TextFilter { CanMatch: false }:
                return false;
            case TextFilter text:
                return Matches(new ValueTextFilter(
                    text.Case == TextCase.Ignore ? Text(text.Member) : new FunctionValue(text.Case == TextCase.Lower ? ValueFunction.Lower : ValueFunction.Upper, [Text(text.Member)], typeof(string), null, null),
                    text.Match, new ConstantValue(text.Value, typeof(string)), text.Case == TextCase.Ignore));
            case EmptyTextFilter { OrWhiteSpace: true } blank:
                return Call("$eq", Trimmed("$trim", Call("$ifNull", Value(blank.Text), string.Empty), WhiteSpace.All), string.Empty);
            case EmptyTextFilter empty:
                return Call("$eq", Call("$ifNull", Value(empty.Text), string.Empty), string.Empty);
            case FunctionFilter { Arguments: [RelationPredicate relation] }:
                throw Unsupported($"'{relation.Text}', a test of a document of another collection");
            default:
                throw Unsupported(filter.GetType().Name);
        }
    }

    /// <summary>A comparison that answers for a null what C# does: a null equals a null alone, and is neither above nor below a value.</summary>
    private BsonValue Compare(BsonValue left, bool leftNullable, ComparisonOperator op, BsonValue right, bool rightNullable, bool holdsForNull)
    {
        if (op is ComparisonOperator.Equal or ComparisonOperator.NotEqual)
        {
            // A field that is not in the document equals no null.
            return Call(Operator(op), Present(left, leftNullable && rightNullable || right.IsBsonNull), Present(right, leftNullable && rightNullable || left.IsBsonNull));
        }

        if (!leftNullable && !rightNullable)
        {
            return Call(Operator(op), left, right);
        }

        return Bind(left, one => Bind(right, another =>
        {
            var nulls = new BsonArray(new[] { (one, leftNullable), (another, rightNullable) }.Where(side => side.Item2).Select(side => IsNull(side.Item1)));
            var compared = Call(Operator(op), one, another);
            return holdsForNull
                ? Call("$or", [.. nulls, compared])
                : Call("$and", Call("$not", nulls.Count == 1 ? nulls[0] : Call("$or", [.. nulls])), compared);
        }));
    }

    private static ColumnValue Text(string member) => new(member, typeof(string));

    private BsonValue Matches(ValueTextFilter test)
    {
        if (test is { IgnoresCase: true, Part: ConstantValue { Value: string known } })
        {
            var part = Regex.Escape(known);
            var pattern = test.Match switch
            {
                TextMatch.StartsWith => "^" + part,
                TextMatch.EndsWith => part + @"\z",
                TextMatch.Equals => "^" + part + @"\z",
                _ => part,
            };
            return Call("$regexMatch", new BsonDocument { { "input", Value(test.Text) }, { "regex", new BsonRegularExpression(pattern, "i") } });
        }

        return Bind(Compared(test.Text), whole => Bind(Compared(test.Part), part =>
        {
            BsonValue found = test.Match switch
            {
                TextMatch.Equals => Call("$eq", whole, part),
                TextMatch.StartsWith => Call("$eq", Call("$indexOfCP", whole, part), 0),
                TextMatch.Contains => Call("$gte", Call("$indexOfCP", whole, part), 0),
                _ => Bind(Call("$subtract", Length(whole), Length(part)), start =>
                    Call("$and", Call("$gte", start, 0), Call("$eq", Call("$substrCP", whole, Call("$max", start, 0), Length(part)), part))),
            };
            return Unless([whole, part], [CanBeNull(test.Text), CanBeNull(test.Part)], false, found);
        }));

        // Two texts of the document's are compared without regard to case as C# does it, both in upper case.
        BsonValue Compared(QueryValue value) => test.IgnoresCase
            ? Bind(Value(value), text => Unless([text], [CanBeNull(value)], BsonNull.Value, Folded(text, LetterCase.Upper)))
            : Value(value);
    }

    // ---------------------------------------------------------------- values

    /// <summary>The value under a widening of a whole number, which the server compares by itself with any other number.</summary>
    private static QueryValue Native(QueryValue value) => value is WidenedValue widened && ValueInterpreter.Integral(widened.Operand.Type) ? widened.Operand : value;

    private BsonValue Value(QueryValue value)
    {
        switch (value)
        {
            case ColumnValue column:
                var (field, serializer) = Field(column.Path);
                return IsNatural(column.Type, serializer) ? "$" + field : throw new StoredOtherwiseException(column.Path);
            case ConstantValue constant:
                return Constant(constant.Value);
            case RelatedValue related:
                throw Unsupported($"'{related.Member.Text}', which is of a document of another collection");
            case NegatedValue negated:
                return Call("$multiply", Value(negated.Operand), -1);
            case WidenedValue widened:
                return Unwrapped(widened.Type) switch
                {
                    var type when type == typeof(decimal) => Call("$toDecimal", Value(widened.Operand)),
                    // Any other number may have more digits than a float.
                    var type when type == typeof(float) && Unwrapped(widened.Operand.Type) != typeof(float) => Single(Call("$toDouble", Value(widened.Operand))),
                    var type when type == typeof(double) || type == typeof(float) => Call("$toDouble", Value(widened.Operand)),
                    _ => Value(widened.Operand),
                };
            case TruncatedValue truncated:
                return Call("$toLong", Value(truncated.Operand));
            case DefaultedValue defaulted:
                return Call("$ifNull", Value(defaulted.Value), Value(defaulted.Other));
            case ConditionalValue conditional:
                return Call("$cond", Test(conditional.Test), Value(conditional.WhenTrue), Value(conditional.Otherwise));
            case ArithmeticValue arithmetic:
                return Unwrapped(arithmetic.Type) == typeof(float) ? Single(Computed(arithmetic)) : Computed(arithmetic);
            case FunctionValue function:
                // The year of a date, and its day, are read off its own clock.
                return Computed(OwnDates.OnItsClock(function, OwnDates.Clock));
            default:
                throw Unsupported(value.GetType().Name);
        }
    }

    /// <summary>
    ///     The float nearest to a number, as C# rounds what it computes from two: the server computes them as the doubles it holds.
    ///     A float has 24 binary digits, and none below the 149th after the point. From halfway past the largest it is infinity.
    /// </summary>
    private BsonValue Single(BsonValue number) => Bind(number, value => Call("$cond", Call("$eq", value, 0), 0.0,
        Call("$cond", Call("$gte", Call("$abs", value), 3.4028235677973366E+38), Call("$multiply", value, double.PositiveInfinity),
            Bind(Call("$pow", 2, Call("$min", 149, Call("$subtract", 23, Call("$floor", Call("$log", Call("$abs", value), 2))))),
                scale => Call("$divide", Call("$round", Call("$multiply", value, scale), 0), scale)))));

    private BsonValue Computed(ArithmeticValue arithmetic)
    {
        var (left, right) = (Value(arithmetic.Left), Value(arithmetic.Right));
        switch (arithmetic.Operator)
        {
            case ArithmeticOperator.Add:
                return Call("$add", left, right);
            case ArithmeticOperator.Subtract:
                return Call("$subtract", left, right);
            case ArithmeticOperator.Multiply:
                return Call("$multiply", left, right);
            case ArithmeticOperator.Divide:
                return Call("$divide", left, right);
            case ArithmeticOperator.DivideWhole:
                // The server divides into a double, which does not hold every long.
                var dividend = Unwrapped(arithmetic.Type) == typeof(int) ? left : Call("$toDecimal", left);
                return Call("$toLong", Call("$trunc", Call("$divide", dividend, right)));
            case ArithmeticOperator.Remainder:
                return Call("$mod", left, right);
            default:
                throw Unsupported(arithmetic.Operator.ToString());
        }
    }

    private BsonValue Computed(FunctionValue function)
    {
        BsonValue Argument(int index) => Value(function.Arguments[index]);

        BsonValue Of(Func<BsonValue, BsonValue> compute) => Bind(Argument(0), value => Unless([value], [CanBeNull(function.Arguments[0])], BsonNull.Value, compute(value)));

        BsonValue OfTwo(Func<BsonValue, BsonValue, BsonValue> compute) => Bind(Argument(0), first => Bind(Argument(1), second =>
            Unless([first, second], [CanBeNull(function.Arguments[0]), CanBeNull(function.Arguments[1])], BsonNull.Value, compute(first, second))));

        // A length of time in whole milliseconds, which is what the server keeps.
        BsonValue Later(long milliseconds) => Call("$add", Argument(0), Call("$toLong", Call("$round", Call("$multiply", Argument(1), milliseconds), 0)));

        // What a trimming takes off: the letters it was given, or white space.
        string Letters() => function.Arguments.Count > 1 ? (string)((ConstantValue)function.Arguments[1]).Value! : WhiteSpace.All;

        BsonValue Rounded(Func<BsonValue, BsonValue> round) => Of(number =>
        {
            var digits = function.Arguments.Count > 1 ? Known(function.Arguments[1]) : 0;
            var scale = (long)Math.Pow(10, digits);
            return digits == 0 ? round(number) : Bind(Call("$multiply", number, scale), scaled => Call("$divide", round(scaled), scale));
        });

        switch (function.Function)
        {
            case ValueFunction.Length:
                return Of(Length);
            // In a filter the driver has a form of its own for it.
            case ValueFunction.Count when _orders && function.Arguments is [ColumnValue items]:
                return "$" + Field(items.Path).Name is var list ? Unless([list], [true], BsonNull.Value, Call("$size", list)) : null!;
            case ValueFunction.Concat:
                return Call("$concat", function.Arguments.Select(part => part is ConstantValue { Value: string text }
                    ? Literal(text)
                    : Call("$ifNull", part.Type == typeof(string) ? Value(part) : Call("$toString", Value(part)), string.Empty)).ToArray());
            case ValueFunction.Substring:
                return Of(text => Call("$substrCP", text, Argument(1), function.Arguments.Count > 2 ? Argument(2) : Length(text)));
            case ValueFunction.Replace:
                return Call("$replaceAll", new BsonDocument
                {
                    { "input", Argument(0) }, { "find", Argument(1) },
                    { "replacement", function.Arguments[2] is ConstantValue { Value: null } ? string.Empty : Argument(2) },
                });
            case ValueFunction.Trim:
                return Trimmed("$trim", Argument(0), Letters());
            case ValueFunction.TrimStart:
                return Trimmed("$ltrim", Argument(0), Letters());
            case ValueFunction.TrimEnd:
                return Trimmed("$rtrim", Argument(0), Letters());
            case ValueFunction.Lower:
                return Of(text => Folded(text, LetterCase.Lower));
            case ValueFunction.Upper:
                return Of(text => Folded(text, LetterCase.Upper));
            case ValueFunction.Year:
                return Call("$year", Argument(0));
            case ValueFunction.Month:
                return Call("$month", Argument(0));
            case ValueFunction.Day:
                return Call("$dayOfMonth", Argument(0));
            case ValueFunction.Hour:
                return Call("$hour", Argument(0));
            case ValueFunction.Minute:
                return Call("$minute", Argument(0));
            case ValueFunction.Second:
                return Call("$second", Argument(0));
            case ValueFunction.DayOfYear:
                return Call("$dayOfYear", Argument(0));
            case ValueFunction.DayOfWeek:
                return Call("$subtract", Call("$dayOfWeek", Argument(0)), 1);
            case ValueFunction.Date:
                return Of(date => Call("$dateFromParts", new BsonDocument
                    { { "year", Call("$year", date) }, { "month", Call("$month", date) }, { "day", Call("$dayOfMonth", date) } }));
            case ValueFunction.AddMonths:
                return Call("$dateAdd", new BsonDocument { { "startDate", Argument(0) }, { "unit", "month" }, { "amount", Argument(1) } });
            case ValueFunction.AddTicks when Known(function.Arguments[1]) is var ticks && ticks % TimeSpan.TicksPerMillisecond == 0:
                return Call("$add", Argument(0), ticks / TimeSpan.TicksPerMillisecond);
            case ValueFunction.AddDays:
                return Later(86_400_000);
            case ValueFunction.AddHours:
                return Later(3_600_000);
            case ValueFunction.AddMinutes:
                return Later(60_000);
            case ValueFunction.AddSeconds:
                return Later(1_000);
            case ValueFunction.Abs:
                return Call("$abs", Argument(0));
            case ValueFunction.RoundToEven:
                return Call("$round", Argument(0), function.Arguments.Count > 1 ? Known(function.Arguments[1]) : 0);
            case ValueFunction.RoundAwayFromZero:
                return Rounded(number => Bind(Call("$trunc", number), whole => Call("$cond",
                    Call("$gte", Call("$abs", Call("$subtract", number, whole)), 0.5), Call("$add", whole, Call("$cmp", number, 0)), whole)));
            case ValueFunction.Floor:
                return Rounded(number => Call("$floor", number));
            case ValueFunction.Ceiling:
                return Rounded(number => Call("$ceil", number));
            case ValueFunction.Truncate:
                return Rounded(number => Call("$trunc", number));
            case ValueFunction.Min:
                return OfTwo((first, second) => Call("$cond", Call("$lte", first, second), first, second));
            case ValueFunction.Max:
                return OfTwo((first, second) => Call("$cond", Call("$gte", first, second), first, second));
            case ValueFunction.Sign:
                return Of(number => Call("$cmp", number, 0));
            case ValueFunction.Sqrt:
                // Below zero C# answers that it is not a number, which compares as a null does.
                return Bind(Argument(0), number => Call("$cond", Call("$gte", number, 0), Call("$sqrt", number), BsonNull.Value));
            case ValueFunction.Power:
                return OfTwo((number, exponent) => Call("$cond",
                    Call("$or", Call("$gt", number, 0), Call("$and", Call("$eq", exponent, Call("$floor", exponent)), Call("$or", Call("$ne", number, 0), Call("$gte", exponent, 0)))),
                    Call("$pow", number, exponent), BsonNull.Value));
            default:
                throw Unsupported($"'{function.Method ?? function.Function.ToString()}'");
        }
    }

    /// <summary>Whether a value may be null: the member may be, or what it is computed from.</summary>
    private bool CanBeNull(QueryValue value) => value switch
    {
        ConstantValue constant => constant.Value is null,
        ColumnValue column => CanBeNull(column.Path),
        NegatedValue negated => CanBeNull(negated.Operand),
        WidenedValue widened => CanBeNull(widened.Operand),
        TruncatedValue truncated => CanBeNull(truncated.Operand),
        ArithmeticValue arithmetic => CanBeNull(arithmetic.Left) || CanBeNull(arithmetic.Right),
        DefaultedValue defaulted => CanBeNull(defaulted.Value) && CanBeNull(defaulted.Other),
        ConditionalValue conditional => CanBeNull(conditional.WhenTrue) || CanBeNull(conditional.Otherwise),
        FunctionValue { Function: ValueFunction.Concat } => false,
        FunctionValue { Function: ValueFunction.Sqrt or ValueFunction.Power } => true,
        FunctionValue function => function.Arguments.Any(CanBeNull),
        _ => true,
    };

    /// <summary>
    ///     Whether a document may have no value for a member: a text or a nullable one, and any inside an embedded document,
    ///     which may itself be missing.
    /// </summary>
    private bool CanBeNull(string path) => path.Contains('.') || Member(path) is var member && (!member.Type.IsValueType || Nullable.GetUnderlyingType(member.Type) is not null);

    // ---------------------------------------------------------------- fields

    private MemberExpression Member(string path)
    {
        Expression current = Expression.Parameter(document, "document");
        foreach (var name in path.Split('.'))
        {
            var owner = Nullable.GetUnderlyingType(current.Type) is null ? current : Expression.Property(current, "Value");
            // ((Cruise)x).Boards: the driver knows a type its documents are taken for.
            var members = owner.Type.GetMember(name, MemberTypes.Property | MemberTypes.Field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            current = (Array.Find(members, member => member.DeclaringType == owner.Type) ?? members.FirstOrDefault()) is { } found
                ? Expression.MakeMemberAccess(owner, found)
                : throw Unsupported($"'{path}', which is no member of a '{document.Name}'");
        }

        return (MemberExpression)current;
    }

    private (string Name, IBsonSerializer Serializer) Field(string path)
    {
        var member = Member(path);
        Expression root = member;
        while (root is MemberExpression inner)
        {
            root = inner.Expression!;
        }

        return MongoStages.Field(document, Expression.Lambda(member, (ParameterExpression)root));
    }

    /// <summary>How the driver writes a member of the document; <see cref="BsonType.Undefined" /> when it does not say.</summary>
    internal static BsonType Representation(IBsonSerializer serializer) => serializer switch
    {
        IRepresentationConfigurable configurable => configurable.Representation,
        IMongoDateStorageSerializer => BsonType.DateTime,
        INullableSerializer nullable => Representation(nullable.ValueSerializer),
        IChildSerializerConfigurable child => Representation(child.ChildSerializer),
        _ => BsonType.Undefined,
    };

    /// <summary>Whether a member is an enum the document holds as its labels.</summary>
    private bool IsLabelled(ColumnValue column) => IsLabelled(column.Path);

    private bool IsLabelled(string path) => Unwrapped(Member(path).Type).IsEnum && HoldsLabels(Field(path).Serializer);

    /// <summary>Whether an enum's serializer writes labels: the library's own, or the driver's told to write a text.</summary>
    private static bool HoldsLabels(IBsonSerializer serializer) => serializer switch
    {
        IMongoEnumLabelSerializer => true,
        INullableSerializer nullable => HoldsLabels(nullable.ValueSerializer),
        _ => Representation(serializer) == BsonType.String,
    };

    /// <summary>Whether what the document holds is the value the member reads as, so that the server computes with it as C# would.</summary>
    private static bool IsNatural(Type type, IBsonSerializer serializer)
    {
        var stored = Representation(serializer);
        var value = Unwrapped(type);
        return value == typeof(string) ? stored == BsonType.String
            : value == typeof(bool) ? stored == BsonType.Boolean
            : value == typeof(DateTime) || value == typeof(DateTimeOffset) ? stored == BsonType.DateTime
            // An enum the driver was told nothing about is stored as the number it is.
            : value.IsEnum && stored == default ? true
            : value.IsEnum || ValueInterpreter.IsNumber(value) ? stored is BsonType.Int32 or BsonType.Int64 or BsonType.Double or BsonType.Decimal128
            : throw Unsupported($"a value of the type '{value.Name}'");
    }

    private static IBsonSerializer Ordered(ComparisonOperator op, IBsonSerializer serializer) =>
        EnumOrder.IsOrdered(op) && !IsNatural(serializer.ValueType, serializer)
            ? throw Unsupported("the order of what is not stored as the value it reads as")
            : serializer;

    /// <summary>What a date of the application's is beside a member: what that member's serializer takes it for.</summary>
    private Func<DateTime, DateTime>? Beside(QueryValue source) =>
        OwnDates.IsDay(source) ? OwnDates.Clock : source is ColumnValue column ? Taken(Field(column.Path).Serializer) : null;

    /// <summary>A date that is not stored as one is refused.</summary>
    private static bool NotHeldOtherwise(ColumnValue column) => false;

    private Func<DateTime, DateTime> Alone(params QueryValue[] values) =>
        values.SelectMany(OwnDates.Sources).Any(source => Beside(source) == OwnDates.Moment) ? OwnDates.Moment : ByTheDriver;

    private static BsonValue Serialized(IBsonSerializer serializer, object? value)
    {
        var type = Unwrapped(serializer.ValueType);
        var typed = value switch
        {
            null => null,
            // A date beside one with an offset: C# converts it by itself.
            DateTimeOffset moment when type == typeof(DateTime) => moment.UtcDateTime,
            DateTime moment when type == typeof(DateTimeOffset) => new DateTimeOffset(moment),
            _ when type.IsEnum && value.GetType() != type => Enum.ToObject(type, value),
            _ => value,
        };
        return typed is null || typed.GetType() == type ? serializer.ToBsonValue(typed) : Constant(typed);
    }

    private static BsonValue Constant(object? value) => value switch
    {
        null => BsonNull.Value,
        DateTime date => new BsonDateTime(ByTheDriver(date)),
        DateTimeOffset moment => new BsonDateTime(moment.UtcDateTime),
        string text => Literal(text),
        Enum member => BsonValue.Create(Convert.ChangeType(member, Enum.GetUnderlyingType(member.GetType()), System.Globalization.CultureInfo.InvariantCulture)),
        decimal number => new BsonDecimal128(number),
        ulong or uint => new BsonInt64(Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)),
        _ => BsonValue.Create(value),
    };

    /// <summary>A constant an expression does not take for a field or an operator.</summary>
    private static BsonValue Literal(BsonValue value) =>
        value is BsonString { Value: ['$', ..] } or BsonDocument or BsonArray ? new BsonDocument("$literal", value) : value;

    private static long Known(QueryValue value) => value is ConstantValue { Value: { } known }
        ? Convert.ToInt64(known, System.Globalization.CultureInfo.InvariantCulture)
        : throw Unsupported("a length known only to the document");

    // ---------------------------------------------------------------- expressions

    private static BsonDocument Call(string name, params BsonValue[] arguments) => new(name, arguments is [BsonDocument or BsonString] ? arguments[0] : new BsonArray(arguments));

    private static BsonDocument Length(BsonValue text) => Call("$strLenCP", text);

    private static BsonDocument Trimmed(string side, BsonValue text, string letters) =>
        Call(side, new BsonDocument { { "input", text }, { "chars", Literal(letters) } });

    /// <summary>
    ///     A text in one case. The server's own operator knows the 26 letters of ASCII alone, so a text that has any other
    ///     character (its bytes are more than its characters) goes letter by letter.
    /// </summary>
    private BsonValue Folded(BsonValue text, LetterCase letters)
    {
        var each = Bind(Call("$substrCP", text, "$$this", 1), letter => Bind(Call("$indexOfCP", letters.From, letter), at =>
            Call("$concat", "$$value", Call("$cond", Call("$gte", at, 0), Call("$substrCP", letters.To, at, 1), letter))));
        return Call("$cond", Call("$eq", Call("$strLenBytes", text), Length(text)), Call(letters.Operator, text),
            Call("$reduce", new BsonDocument { { "input", Call("$range", 0, Length(text)) }, { "initialValue", string.Empty }, { "in", each } }));
    }

    /// <summary>The letters that have another case, and that case of each, at the same position.</summary>
    private sealed class LetterCase
    {
        public static readonly LetterCase Lower = new("$toLower", Rune.ToLowerInvariant);
        public static readonly LetterCase Upper = new("$toUpper", Rune.ToUpperInvariant);

        private LetterCase(string name, Func<Rune, Rune> fold)
        {
            // Past the second plane no script has cases.
            var folded = Enumerable.Range(0, 0x20000).Where(Rune.IsValid).Select(code => new Rune(code)).Where(letter => fold(letter) != letter).ToList();
            (Operator, From, To) = (name, string.Concat(folded), string.Concat(folded.Select(fold)));
        }

        public string Operator { get; }

        public string From { get; }

        public string To { get; }
    }

    /// <summary>A null in place of a field that is not in the document.</summary>
    private static BsonValue Present(BsonValue value, bool nullable) => nullable && !value.IsBsonNull ? Call("$ifNull", value, BsonNull.Value) : value;

    /// <summary>Whether a value is null or its field is not in the document: nothing else orders so low.</summary>
    private static BsonDocument IsNull(BsonValue value) => Call("$lte", value, BsonNull.Value);

    /// <summary>What to answer when a value is null, where the operator would fail or take the null for a text or a number.</summary>
    private static BsonValue Unless(BsonValue[] values, bool[] nullable, BsonValue answer, BsonValue otherwise)
    {
        var nulls = values.Where((_, index) => nullable[index]).Select(IsNull).ToArray();
        return nulls.Length == 0 ? otherwise : Call("$cond", nulls.Length == 1 ? nulls[0] : Call("$or", [.. nulls]), answer, otherwise);
    }

    /// <summary>Names a value used more than once, so the server computes it once.</summary>
    private BsonValue Bind(BsonValue value, Func<BsonValue, BsonValue> body)
    {
        if (value is not BsonDocument)
        {
            return body(value);
        }

        var name = "v" + _bound++;
        return Call("$let", new BsonDocument { { "vars", new BsonDocument(name, value) }, { "in", body("$$" + name) } });
    }

    private static string Operator(ComparisonOperator op) => op switch
    {
        ComparisonOperator.Equal => "$eq",
        ComparisonOperator.NotEqual => "$ne",
        ComparisonOperator.GreaterThan => "$gt",
        ComparisonOperator.GreaterThanOrEqual => "$gte",
        ComparisonOperator.LessThan => "$lt",
        ComparisonOperator.LessThanOrEqual => "$lte",
        _ => throw Unsupported(op.ToString()),
    };

    private static Type Unwrapped(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    private static NotSupportedException Unsupported(string what) => new($"MongoDB has no expression here for {what}.");
}

/// <summary>A member the document holds in a form of its converter's, which the server would compute with as if it were the value.</summary>
/// <param name="path">The member's path.</param>
internal sealed class StoredOtherwiseException(string path)
    : NotSupportedException($"MongoDB has no expression here for '{path}', which is not stored as the value it reads as.");
