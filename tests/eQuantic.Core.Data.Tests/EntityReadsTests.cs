using System.Linq.Expressions;
using eQuantic.Core.Data.Query;

namespace eQuantic.Core.Data.Tests;

/// <summary>Unit tests for <see cref="EntityReads" />: the members a store sends for a projection or a client-side filter.</summary>
[TestFixture]
public sealed class EntityReadsTests
{
    private interface INamed
    {
        string Label { get; }
    }

    private class Line
    {
        public int Number { get; set; }
    }

    private sealed class Row : Line, INamed
    {
        public string Name { get; set; } = "";

        public Row? Parent { get; set; }

        public List<string> Tags { get; set; } = [];

        string INamed.Label => Name;

        public bool IsLate() => Number > 3;
    }

    private static string? Of<T>(Expression<Func<Row, T>> lambda) =>
        EntityReads.Members(lambda) is { } members ? string.Join(",", members.Order()) : null;

    [Test]
    public void The_first_member_of_each_path()
    {
        Assert.That(Of(x => new { x.Name, Up = x.Parent!.Name, x.Parent.Number }), Is.EqualTo("Name,Parent"));
        Assert.That(Of(x => x.Tags.Any(tag => tag == x.Name)), Is.EqualTo("Name,Tags"));
        Assert.That(Of(x => ((Line)x).Number), Is.EqualTo("Number"), "a cast to its base reads the member all the same");
        Assert.That(Of(x => 1), Is.EqualTo(""), "nothing is read");
    }

    [Test]
    public void The_entity_whole()
    {
        Assert.That(Of(x => x), Is.Null);
        Assert.That(Of(x => x.IsLate()), Is.Null, "a method of its own may read any member");
        Assert.That(Of(x => x.Name + ((INamed)x).Label), Is.Null, "what implements an interface's member may have another name");
    }

    [Test]
    public void Several_lambdas_read_what_each_reads()
    {
        Expression<Func<Row, bool>> name = x => x.Name == "a";
        Expression<Func<Row, bool>> number = x => x.Number > 1;
        Expression<Func<Row, bool>> late = x => x.IsLate();

        Assert.That(EntityReads.Members(name, number), Is.EquivalentTo(new[] { "Name", "Number" }));
        Assert.That(EntityReads.Members(name, late), Is.Null);
    }
}
