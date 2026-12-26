using System.Linq.Expressions;
using eQuantic.Core.Data.ComputedFilters.Contract;
using Microsoft.Azure.Cosmos.Linq;

namespace eQuantic.Core.Data.CosmosDb.Tests;

/// <summary>A test in Cosmos DB's own SQL goes through the SDK's translator as a call, and takes its place in the text that comes out.</summary>
[TestFixture]
public sealed class CosmosMarkerTests
{
    private static string Carried(string test, params string[] members) =>
        $"RegexMatch([{System.Text.Json.JsonSerializer.Serialize("\u0001eq:" + test)}{string.Concat(members.Select(member => ", " + member))}], \"(\")";

    [Test]
    public void Each_test_takes_the_place_of_its_call_and_reads_the_members_the_SDK_named()
    {
        var first = Carried($"({CosmosMarker.Member(0)} * {CosmosMarker.Member(1)} > 100)", "root[\"to,tal\"]", "root[\"a]b\\\"[\"][\"(\"]");
        var second = Carried($"({CosmosMarker.Member(0)} = \"RegexMatch([\\\"\u00e9\\\"\")", "line0[\"port\"]");

        Assert.That(CosmosMarker.Resolve($"SELECT VALUE root FROM root WHERE (({first} AND (root[\"x\"] = \"RegexMatch([1], \\\"(\\\")\")) OR (NOT {second})) ORDER BY root[\"id\"] ASC"),
            Is.EqualTo("SELECT VALUE root FROM root WHERE (((root[\"to,tal\"] * root[\"a]b\\\"[\"][\"(\"] > 100) AND (root[\"x\"] = \"RegexMatch([1], \\\"(\\\")\")) " +
                       "OR (NOT (line0[\"port\"] = \"RegexMatch([\\\"\u00e9\\\"\"))) ORDER BY root[\"id\"] ASC"));
    }

    [Test]
    public void A_test_that_reads_no_member_is_a_call_of_its_text_alone() =>
        Assert.That(CosmosMarker.Resolve($"WHERE {Carried("true")}"), Is.EqualTo("WHERE true"));

    /// <summary>An SDK that writes the call some other way would otherwise send a filter that finds nothing, and says nothing.</summary>
    [Test]
    public void A_test_the_SDK_wrote_some_other_way_fails_loudly()
    {
        Assert.That(() => CosmosMarker.Resolve("SELECT VALUE root FROM root WHERE true"), Throws.InvalidOperationException);
        Assert.That(() => CosmosMarker.Resolve("WHERE " + Carried("true").Replace("RegexMatch(", "REGEXMATCH(")), Throws.InvalidOperationException);
        Assert.That(() => CosmosMarker.Resolve($"WHERE {Carried("true")} AND {Carried("true").Replace("RegexMatch([", "RegexMatch( [")}"), Throws.InvalidOperationException);
        Assert.That(() => CosmosMarker.Resolve($"WHERE {Carried("true")} AND (root[\"code\"] = \"eq:1\")"), Throws.Nothing, "a text of the application's own");
    }

    [Test]
    public void A_filter_says_whether_it_carries_a_test_and_whether_that_compares_and_does_no_more()
    {
        Expression<Func<Shipment, bool>> plain = x => x.Total > 1 && x.Name.RegexMatch("o");
        Expression<Func<Shipment, DateTime>> placed = x => x.PlacedAt;
        Expression Marked(string test) => CosmosMarker.Create(test, [placed.Body]);

        Assert.That((CosmosMarker.IsIn(plain), CosmosMarker.OnlyCompares(plain)), Is.EqualTo((false, true)));
        Assert.That(CosmosMarker.IsIn(Marked("true")));
        Assert.That(CosmosMarker.OnlyCompares(Marked($"({CosmosMarker.Member(0)} >= \"2026-01-01T00:00:00\" AND {CosmosMarker.Member(0)} NOT IN (\"LEFT(\\\"\", -1.5E+3, null))")), Is.True);
        Assert.That(CosmosMarker.OnlyCompares(Marked($"(LENGTH({CosmosMarker.Member(0)}) = 1)")), Is.False);
        Assert.That(CosmosMarker.OnlyCompares(Marked($"({CosmosMarker.Member(0)} + 1 = 2)")), Is.False);
        Assert.That(CosmosMarker.OnlyCompares(Marked($"(({CosmosMarker.Member(0)} = 1) ?? false)")), Is.False);

        // Many digits before what makes it compute are read once.
        var keys = string.Join(", ", Enumerable.Range(10_000, 200));
        Assert.That(Task.Run(() => CosmosMarker.OnlyCompares(Marked($"(({CosmosMarker.Member(0)} IN ({keys})) OR ({CosmosMarker.Member(0)} * 2 > 0.3333333333333333333333333333))"))).Wait(TimeSpan.FromSeconds(10)), "a long list takes too long");
        Assert.That(CosmosMarker.OnlyCompares(Expression.AndAlso(Marked("true"), Marked("(ABS(1) = 1)"))), Is.False);
    }
}
