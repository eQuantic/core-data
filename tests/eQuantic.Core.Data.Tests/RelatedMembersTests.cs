using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Core.Data.Query;

namespace eQuantic.Core.Data.Tests;

/// <summary>What a sort and a projection read across a reference, found without a store.</summary>
[TestFixture]
public sealed class RelatedMembersTests
{
    public sealed class Trip
    {
        public Guid Id { get; set; }

        public string Name { get; set; } = "";

        public Guid DriverId { get; set; }

        public Driver? Driver { get; set; }

        public List<Stop> Stops { get; set; } = [];
    }

    public sealed class Driver
    {
        public Guid Id { get; set; }

        public string Name { get; set; } = "";

        public decimal Rate { get; set; }

        public Guid DepotId { get; set; }

        public Depot? Depot { get; set; }
    }

    public sealed class Depot
    {
        public Guid Id { get; set; }

        public string Name { get; set; } = "";
    }

    public sealed class Stop
    {
        public Guid TripId { get; set; }
    }

    private static RelationNavigation? Navigation(Type owner, PropertyInfo member) => member.Name switch
    {
        "Driver" or "Depot" => new RelationNavigation(owner, member, member.PropertyType, false,
            owner.GetProperty(member.Name + "Id")!, member.PropertyType.GetProperty("Id")!),
        "Stops" => new RelationNavigation(owner, member, typeof(Stop), true, owner.GetProperty("Id")!, typeof(Stop).GetProperty("TripId")!),
        _ => null,
    };

    private static RelatedMember? Of<TKey>(Expression<Func<Trip, TKey>> selector) => RelatedMembers.Of(selector, Navigation);

    private static (RelatedMemberProjection? Found, Func<Trip, object?[], TResult> Run) Extract<TResult>(Expression<Func<Trip, TResult>> map)
    {
        var found = RelatedMembers.Extract(map.Body, map.Parameters[0], Navigation);
        var values = found?.Values ?? Expression.Parameter(typeof(object[]));
        return (found, Expression.Lambda<Func<Trip, object?[], TResult>>(found?.Body ?? map.Body, map.Parameters[0], values).Compile());
    }

    [Test]
    public void The_entitys_own_member_is_no_related_one()
    {
        Assert.That(Of(x => x.Name), Is.Null);
        Assert.That(Extract(x => new { x.Name, x.DriverId }).Found, Is.Null);
    }

    [Test]
    public void A_path_names_every_reference_it_crosses()
    {
        var related = Of(x => x.Driver!.Depot!.Name)!;

        Assert.That(related.References.Select(reference => reference.Member.Name), Is.EqualTo(new[] { "Driver", "Depot" }));
        Assert.That(related.Member.DeclaringType, Is.EqualTo(typeof(Depot)));
        Assert.That(related.Text, Is.EqualTo("Driver.Depot.Name"));
    }

    [Test]
    public void A_boxed_selector_is_read_through()
    {
        Assert.That(Of<object>(x => x.Driver!.Rate)!.Member.Name, Is.EqualTo("Rate"));
    }

    [Test]
    public void A_projection_reads_each_related_member_once_and_computes_over_it()
    {
        var (found, run) = Extract(x => x.Name + x.Driver!.Name + x.Driver.Name.Length);

        Assert.That(found!.Members.Select(member => member.Text), Is.EqualTo(new[] { "Driver.Name" }));
        Assert.That(run(new Trip { Name = "t-" }, ["ana"]), Is.EqualTo("t-ana3"));
    }

    [Test]
    public void A_null_test_reads_the_related_key_and_a_missing_value_type_reads_as_its_default()
    {
        var (found, run) = Extract(x => x.Driver == null ? -1m : x.Driver.Rate);

        Assert.That(found!.Members.Select(member => member.Member.Name), Is.EqualTo(new[] { "Id", "Rate" }));
        Assert.That(run(new Trip(), [null, null]), Is.EqualTo(-1m));
        Assert.That(run(new Trip(), [Guid.NewGuid(), 2.5m]), Is.EqualTo(2.5m));
        Assert.That(run(new Trip(), [Guid.NewGuid(), null]), Is.EqualTo(0m));
    }

    [Test]
    public void A_relation_taken_whole_is_refused_by_name()
    {
        Assert.That(() => Of(x => x.Driver), Throws.TypeOf<NotSupportedException>().With.Message.Contains("'Driver'"));
        Assert.That(() => Extract(x => new { x.Driver }), Throws.TypeOf<NotSupportedException>().With.Message.Contains("Driver.Id"));
        Assert.That(() => Extract(x => new { x.Driver!.Depot }), Throws.TypeOf<NotSupportedException>().With.Message.Contains("Driver.Depot"));
        Assert.That(() => Extract(x => x.Stops.Select(stop => stop.TripId).ToList()),
            Throws.TypeOf<NotSupportedException>().With.Message.Contains("'Stops'"));
    }

    [Test]
    public void The_entitys_own_collection_tested_against_null_is_left_to_the_entity()
    {
        Assert.That(Extract(x => new { x.Name, Loaded = x.Stops != null }).Found, Is.Null);

        var (found, run) = Extract(x => x.Stops == null ? "none" : x.Driver!.Name);

        Assert.That(found!.Members.Select(member => member.Text), Is.EqualTo(new[] { "Driver.Name" }));
        Assert.That(run(new Trip(), ["ana"]), Is.EqualTo("ana"));
    }

    [Test]
    public void A_relations_test_is_a_count_above_zero()
    {
        var counted = RelationCountInterpreter.Interpret<Trip, bool>(x => !x.Stops.Any(stop => stop.TripId != Guid.Empty),
            property => property.Name == "Stops")!;
        var run = counted.Projection.Compile();

        Assert.That(counted.Counts.Single().Predicate, Is.Not.Null);
        Assert.That(run(new Trip(), [0L]), Is.True);
        Assert.That(run(new Trip(), [2L]), Is.False);
    }
}
