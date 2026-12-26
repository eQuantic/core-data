using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Azure.Cosmos.Linq;

namespace eQuantic.Core.Data.CosmosDb;

/// <summary>
///     A test in Cosmos DB's own SQL inside a LINQ query. The SDK's translator renders the calls it knows and has no way in
///     for a text of ours, so the test goes through it as a call it does render, <c>RegexMatch(["…", root["placedAt"], …],
///     "(")</c>, whose first element is the test's text and whose others are the members it reads, under the names and the
///     alias the SDK gives them. <see cref="Resolve(string)" /> then puts the test in the call's place.
///     <para>
///         A query sent with a marker still in it finds nothing, plain or negated: a pattern has no answer for a list. So a
///         path that forgot to resolve it reads or writes no document, and never every document.
///     </para>
/// </summary>
internal static class CosmosMarker
{
    // A control character is always escaped inside a JSON text, so these are in no value a test writes out.
    private const char Start = '\u0001';
    private const char End = '\u0002';

    private const string Prefix = "\u0001eq:";
    private const string Rendered = "\"\\u0001eq:";
    private const string Opening = "RegexMatch([" + Rendered;

    private static readonly MethodInfo RegexMatch = typeof(CosmosLinqExtensions).GetMethod(nameof(CosmosLinqExtensions.RegexMatch), [typeof(object), typeof(string)])!;

    // Read once whatever a test holds: a list of values is as long as the application makes it.
    private static readonly Regex Compares = new(
        "^(?:\"(?:[^\"\\\\]|\\\\.)*\"|" + Start + "\\d+" + End + "|-?\\d[\\d.eE+-]*|\\b(?:true|false|null|AND|OR|NOT|IN)\\b|[\\s(),=<>!])*$", RegexOptions.NonBacktracking);

    /// <summary>What stands for a member in a test's text.</summary>
    /// <param name="index">The member's position among those the test reads.</param>
    public static string Member(int index) => string.Create(CultureInfo.InvariantCulture, $"{Start}{index}{End}");

    /// <summary>The call that carries a test through the SDK's translator.</summary>
    /// <param name="sql">The test, with <see cref="Member" /> where it reads a member.</param>
    /// <param name="members">The members.</param>
    public static Expression Create(string sql, IReadOnlyList<Expression> members) => Expression.Call(RegexMatch,
        Expression.Convert(Expression.NewArrayInit(typeof(object),
            [Expression.Constant(Prefix + sql, typeof(object)), .. members.Select(member => Expression.Convert(member, typeof(object)))]), typeof(object)),
        Expression.Constant("("));

    /// <summary>Whether an expression carries a test.</summary>
    /// <param name="expression">A query, or a predicate.</param>
    public static bool IsIn(Expression expression) => Tests(expression).Count > 0;

    /// <summary>Whether each test an expression carries, if it carries any, compares members with values and does no more.</summary>
    /// <param name="expression">A query, or a predicate.</param>
    public static bool OnlyCompares(Expression expression) => Tests(expression).TrueForAll(Compares.IsMatch);

    private static List<string> Tests(Expression expression)
    {
        var finder = new Finder();
        finder.Visit(expression);
        return finder.Found;
    }

    /// <summary>A query the SDK rendered, with each test in the place of the call that carried it.</summary>
    /// <param name="query">The query's text.</param>
    /// <exception cref="InvalidOperationException">A test is in it otherwise than as the call it was given in.</exception>
    public static string Resolve(string query)
    {
        var found = 0;
        var resolved = new StringBuilder(query.Length);
        for (var position = 0; position < query.Length;)
        {
            if (query[position] == '"')
            {
                var end = Text(query, position);
                resolved.Append(query, position, end - position);
                position = end;
            }
            else if (string.CompareOrdinal(query, position, Opening, 0, Opening.Length) == 0)
            {
                position = Resolve(query, position, resolved);
                found++;
            }
            else
            {
                resolved.Append(query[position++]);
            }
        }

        // The text of a test left as it was given would find nothing, and say nothing.
        var text = resolved.ToString();
        return found > 0 && !text.Contains(Rendered, StringComparison.Ordinal)
            ? text
            : throw new InvalidOperationException($"The SDK translated a filter that computes as '{query}', which this provider does not recognise.");
    }

    private static int Resolve(string query, int position, StringBuilder resolved)
    {
        // The elements of the list the call starts with, up to the bracket that closes it.
        var elements = new List<string>();
        var start = query.IndexOf('[', position) + 1;
        var depth = 0;
        var at = start;
        for (; ; at++)
        {
            switch (query[at])
            {
                case '"':
                    at = Text(query, at) - 1;
                    continue;
                case '[' or '(' or '{':
                    depth++;
                    continue;
                case ',' when depth == 0:
                    elements.Add(query[start..at].Trim());
                    start = at + 1;
                    continue;
                case ']' or ')' or '}' when depth > 0:
                    depth--;
                    continue;
                case ']':
                    elements.Add(query[start..at].Trim());
                    break;
                default:
                    continue;
            }

            break;
        }

        var sql = JsonSerializer.Deserialize<string>(elements[0])!;
        for (var index = Prefix.Length; index < sql.Length; index++)
        {
            if (sql[index] != Start)
            {
                resolved.Append(sql[index]);
                continue;
            }

            var end = sql.IndexOf(End, index);
            resolved.Append(elements[int.Parse(sql.AsSpan(index + 1, end - index - 1), CultureInfo.InvariantCulture) + 1]);
            index = end;
        }

        // Past the pattern, and the parenthesis that closes the call.
        return query.IndexOf(')', Text(query, query.IndexOf('"', at))) + 1;
    }

    /// <summary>The position after a text that starts at another.</summary>
    private static int Text(string query, int position)
    {
        for (position++; query[position] != '"'; position++)
        {
            if (query[position] == '\\')
            {
                position++;
            }
        }

        return position + 1;
    }

    private sealed class Finder : ExpressionVisitor
    {
        public List<string> Found { get; } = [];

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method == RegexMatch
                && node.Arguments[0] is UnaryExpression { Operand: NewArrayExpression { Expressions: [ConstantExpression { Value: string sql }, ..] } }
                && sql.StartsWith(Prefix, StringComparison.Ordinal))
            {
                Found.Add(sql[Prefix.Length..]);
            }

            return base.VisitMethodCall(node);
        }
    }
}
