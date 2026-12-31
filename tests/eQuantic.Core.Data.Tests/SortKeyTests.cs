using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Linq.Expressions;

namespace eQuantic.Core.Data.Tests;

/// <summary>What the key of an order is read as: a member, a referenced row's member, a value the store computes, or nothing of the row.</summary>
[TestFixture]
public sealed class SortKeyTests
{
    private enum Rank
    {
        Low,
        High,
    }

    private sealed class Order
    {
        public int Id { get; set; }

        public decimal Total { get; set; }

        public decimal? Discount { get; set; }

        public int Quantity { get; set; }

        public string? Name { get; set; }

        public Rank Rank { get; set; }

        public char Grade { get; set; }

        public double Weight { get; set; }

        public DateTime PlacedAt { get; set; }

        public DateTime? ShippedAt { get; set; }

        public int? CustomerId { get; set; }

        public Customer? Customer { get; set; }
    }

    private sealed class Customer
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";

        public decimal Credit { get; set; }
    }

    private static readonly ValueRelations Relations = new(Navigation, Navigation);

    private static RelationNavigation? Navigation(Type owner, PropertyInfo member) => member.Name == nameof(Order.Customer) && owner == typeof(Order)
        ? new RelationNavigation(owner, member, typeof(Customer), isCollection: false, owner.GetProperty(nameof(Order.CustomerId))!, typeof(Customer).GetProperty(nameof(Customer.Id))!)
        : null;

    private static QueryValue? Read<TKey>(Expression<Func<Order, TKey>> key, ValueRelations? relations = null) => SortKey.Read(key, relations);

    private static LambdaExpression Key<TKey>(Expression<Func<Order, TKey>> key) => key;

    /// <summary>Members, however the key is typed.</summary>
    public static IEnumerable<TestCaseData> Members()
    {
        yield return Of("a member", Key(x => x.Total), "Total");
        yield return Of("a member as an object", Key(x => (object)x.Total), "Total");
        yield return Of("a member as an interface", Key(x => (IComparable)x.Quantity), "Quantity");
        yield return Of("a wider number", Key(x => (long)x.Quantity), "Quantity");
        yield return Of("a number made nullable", Key(x => (decimal?)x.Total), "Total");
        yield return Of("an enum's number", Key(x => (int)x.Rank), "Rank");
        yield return Of("a nullable's value", Key(x => x.ShippedAt!.Value), "ShippedAt");

        static TestCaseData Of(string text, LambdaExpression key, string path) => new TestCaseData(key, path).SetArgDisplayNames(text);
    }

    [TestCaseSource(nameof(Members))]
    public void A_member_is_a_member_whatever_the_key_is_typed_as(LambdaExpression key, string path)
    {
        Assert.That(SortKey.Read(key), Is.TypeOf<ColumnValue>().With.Property(nameof(ColumnValue.Path)).EqualTo(path));
        Assert.That(SortKey.Member(key), Is.EqualTo(path));
        Assert.That(SortKey.OrdersNothing(key), Is.False);
    }

    /// <summary>Keys a store computes for each row.</summary>
    public static IEnumerable<TestCaseData> Values()
    {
        yield return Of("a product", Key(x => x.Total * x.Quantity), typeof(ArithmeticValue));
        yield return Of("a product as an object", Key(x => (object)(x.Total * x.Quantity)), typeof(ArithmeticValue));
        yield return Of("a negation", Key(x => -x.Quantity), typeof(NegatedValue));
        yield return Of("a cast that drops a fraction", Key(x => (int)x.Total), typeof(TruncatedValue));
        yield return Of("a default", Key(x => x.Discount ?? 0), typeof(DefaultedValue));
        yield return Of("a choice", Key(x => x.Total > 1 ? 1 : 0), typeof(ConditionalValue));
        yield return Of("a part of a date", Key(x => x.PlacedAt.Year), typeof(FunctionValue));
        yield return Of("a text's length", Key(x => x.Name!.Length), typeof(FunctionValue));

        static TestCaseData Of(string text, LambdaExpression key, Type value) => new TestCaseData(key, value).SetArgDisplayNames(text);
    }

    [TestCaseSource(nameof(Values))]
    public void What_is_computed_from_the_row_is_a_value_and_no_member(LambdaExpression key, Type value)
    {
        Assert.That(SortKey.Read(key), Is.TypeOf(value));
        Assert.That(SortKey.Member(key), Is.Null);
        Assert.That(SortKey.OrdersNothing(key), Is.False);
    }

    [Test]
    public void A_cast_that_may_change_the_number_is_part_of_the_key()
    {
        Assert.That(Read(x => (double)x.Total), Is.TypeOf<WidenedValue>());
        Assert.That(SortKey.Member(Key(x => (double)x.Total)), Is.Null);
    }

    [Test]
    public void Where_every_number_is_a_double_a_cast_to_one_is_the_member_and_one_that_changes_it_is_not()
    {
        Assert.That(SortKey.Member(Key(x => (double)x.Total), asDoubles: true), Is.EqualTo("Total"));
        Assert.That(SortKey.Member(Key(x => (double?)x.Discount), asDoubles: true), Is.EqualTo("Discount"));
        Assert.That(SortKey.Member(Key(x => (decimal)x.Quantity), asDoubles: true), Is.EqualTo("Quantity"));
        Assert.That(SortKey.Member(Key(x => (float)x.Total), asDoubles: true), Is.Null);
        Assert.That(SortKey.Member(Key(x => (int)x.Total), asDoubles: true), Is.Null);
        Assert.That(SortKey.Member(Key(x => (double)(x.Total * 2)), asDoubles: true), Is.Null);
    }

    private static string? Settled<TKey>(Expression<Func<Order, TKey>> key) => SortKey.Settled(key) is { } settled ? SortKey.Member(settled) ?? settled.Body.ToString() : null;

    [Test]
    public void What_the_application_decides_in_a_key_is_decided()
    {
        var (byName, urgent, nothing, given) = (true, false, (string?)null, (string?)"given");
        Assert.Multiple(() =>
        {
            Assert.That(Settled(x => byName ? x.Name : x.Customer!.Name), Is.EqualTo("Name"));
            Assert.That(Settled(x => urgent ? x.Total : x.Discount), Is.EqualTo("Discount"));
            Assert.That(Settled(x => urgent ? x.Total : byName ? x.Quantity : 0), Is.EqualTo("Quantity"), "a choice inside a choice");
            Assert.That(Settled(x => nothing ?? x.Name), Is.EqualTo("Name"));
            Assert.That(Settled(x => (object)(byName ? x.Quantity : x.Id)), Is.EqualTo("Quantity"));
        });
        Assert.Multiple(() =>
        {
            Assert.That(Settled(x => given ?? x.Name), Is.Null);
            Assert.That(Settled(x => urgent ? x.Total : 0), Is.Null);
            Assert.That(Settled(x => urgent && x.Quantity > 1), Is.Null);
            Assert.That(Settled(x => byName || x.Quantity > 1), Is.Null);
            Assert.That(Settled(x => urgent && x.Quantity > 1 ? 1 : 0), Is.Null);
        });

        // What the row decides is left as it is written.
        Expression<Func<Order, int>> own = x => x.Quantity > 1 ? 1 : 0;
        Expression<Func<Order, bool>> both = x => byName && x.Quantity > 1;
        Assert.That(SortKey.Settled(own), Is.SameAs(own));
        Assert.That(SortKey.Settled(both), Is.SameAs(both));
    }

    [Test]
    public void What_decides_a_key_is_asked_for_at_each_read()
    {
        var byName = true;
        Expression<Func<Order, object?>> key = x => byName ? x.Name : x.Quantity;

        Assert.That(SortKey.Member(SortKey.Settled(key)!), Is.EqualTo("Name"));
        byName = false;
        Assert.That(SortKey.Member(SortKey.Settled(key)!), Is.EqualTo("Quantity"));
    }

    private static IEnumerable<string> KeysOf(QueryOptions<Order> options) => ReadShapes.Sorts(options).Select(sort => sort.Key.Body.ToString());

    [Test]
    public void The_last_order_needs_no_cast_and_one_before_another_keeps_its_own()
    {
        Assert.Multiple(() =>
        {
            Assert.That(KeysOf(new QueryOptions<Order>().OrderBy(x => (int)x.Total)), Is.EqualTo(new[] { "x.Total" }));
            Assert.That(KeysOf(new QueryOptions<Order>().OrderBy(x => (double?)x.Discount).ThenBy(x => 1)), Is.EqualTo(new[] { "x.Discount" }), "a key that is one for every row follows nothing");
            Assert.That(KeysOf(new QueryOptions<Order>().OrderBy(x => (int)x.Total).ThenBy(x => (float)x.Total)), Is.EqualTo(new[] { "Convert(x.Total, Int32)", "x.Total" }));
            Assert.That(KeysOf(new QueryOptions<Order>().OrderBy(x => (object)(decimal)x.Weight)), Is.EqualTo(new[] { "x.Weight" }));
            Assert.That(KeysOf(new QueryOptions<Order>().OrderBy(x => (int)x.Rank)), Is.EqualTo(new[] { "x.Rank" }));
            Assert.That(KeysOf(new QueryOptions<Order>().OrderBy(x => (int)x.Grade)), Is.EqualTo(new[] { "Convert(x.Grade, Int32)" }), "the store orders a letter as a text");
            Assert.That(KeysOf(new QueryOptions<Order>().OrderBy(x => (int)(x.Total * 2))), Is.EqualTo(new[] { "Convert((x.Total * 2), Int32)" }), "only a member has an index to serve it");
            Assert.That(KeysOf(new QueryOptions<Order>().OrderBy(x => (int)x.Total).WithAfterCustomization(set => ((IOrderedQueryable<Order>)set).ThenBy(x => x.Id))),
                Is.EqualTo(new[] { "Convert(x.Total, Int32)" }), "a customization may order by more");
        });
    }

    [Test]
    public void A_test_is_a_choice_between_true_and_false() =>
        Assert.That(Read(x => x.Total > 1 && x.Name != null), Is.Not.Null.And.Not.TypeOf<ColumnValue>());

    [Test]
    public void A_referenced_rows_member_is_one_where_the_store_reads_it_and_refused_elsewhere()
    {
        var name = (RelatedValue)Read(x => x.Customer!.Name, Relations)!;
        Assert.That(name.Member.Text, Is.EqualTo("Customer.Name"));

        var left = (ArithmeticValue)Read(x => x.Customer!.Credit - x.Total, Relations)!;
        Assert.That(left.Left, Is.TypeOf<RelatedValue>());
        Assert.That(left.Right, Is.TypeOf<ColumnValue>());
    }

    [Test]
    public void A_key_that_reads_nothing_of_the_row_is_nothing()
    {
        var captured = 3;
        foreach (var key in new LambdaExpression[] { Key(x => 1), Key(x => captured * 2), Key(x => "same"), Key(x => DateTime.UtcNow), Key(x => (string?)null) })
        {
            Assert.That(SortKey.Read(key), Is.Null, key.ToString());
            Assert.That(SortKey.OrdersNothing(key), Is.True, key.ToString());
        }
    }

    /// <summary>Keys that are another value each time they are asked for.</summary>
    public static IEnumerable<TestCaseData> Drawn()
    {
        var random = new Random(1);
        yield return Of("Guid.NewGuid", Key(x => Guid.NewGuid()));
        yield return Of("Guid.NewGuid", Key(x => (object)Guid.NewGuid()));
        yield return Of("Random.Next", Key(x => random.Next()));
        yield return Of("Random.Next", Key(x => x.Quantity + random.Next(3)));

        static TestCaseData Of(string named, LambdaExpression key) => new TestCaseData(key, named).SetArgDisplayNames(key.Body.ToString());
    }

    [TestCaseSource(nameof(Drawn))]
    public void A_key_drawn_anew_is_refused_by_name_and_never_taken_for_one_value(LambdaExpression key, string named)
    {
        Assert.That(() => SortKey.Read(key), Throws.TypeOf<NotSupportedException>().With.Message.Contains(named));
        Assert.That(SortKey.OrdersNothing(key), Is.False);
        Assert.That(SortKey.Member(key), Is.Null);
    }

    [Test]
    public void A_recorded_order_still_says_what_its_key_draws()
    {
        var orders = Array.Empty<Order>().AsQueryable();
        var nothing = Guid.NewGuid();

        var kept = SortKey.KeepDrawn(orders.Where(x => x.Name != Guid.NewGuid().ToString()).OrderBy(x => x.Id).ThenBy(x => Guid.NewGuid()).ThenBy(x => nothing).Take(2).Expression);

        var steps = Steps(kept);
        Assert.That(steps.Select(step => step.Method.Name), Is.EqualTo(new[] { "Take", "ThenBy", "ThenBy", "OrderBy", "Where" }));
        Assert.That(KeyOf(steps[2]).Body.ReadsParameter(), Is.True, "read as a value of the application's, it would be one for every row");
        Assert.That(() => SortKey.Read(KeyOf(steps[2])), Throws.TypeOf<NotSupportedException>().With.Message.Contains("Guid.NewGuid"));
        Assert.That(KeyOf(steps[1]).Body.ReadsParameter(), Is.False);
        Assert.That(KeyOf(steps[4]).ToString(), Does.Contain("NewGuid()"), "a filter asks for one value, as it always did");

        static LambdaExpression KeyOf(MethodCallExpression step) => (LambdaExpression)((UnaryExpression)step.Arguments[1]).Operand;

        static List<MethodCallExpression> Steps(Expression expression)
        {
            var steps = new List<MethodCallExpression>();
            for (; expression is MethodCallExpression call; expression = call.Arguments[0])
            {
                steps.Add(call);
            }

            return steps;
        }
    }

    /// <summary>The application may have mapped it to a function of the database, so whether one computes it is for the store to say.</summary>
    [Test]
    public void A_method_of_the_application_is_read_by_its_name()
    {
        var rated = (FunctionValue)Read(x => Rated(x.Name))!;

        Assert.That((rated.Function, rated.Method), Is.EqualTo((ValueFunction.Named, nameof(Rated))));
        Assert.That(SortKey.Member(Key(x => Rated(x.Name))), Is.Null);
    }

    private static int Rated(string? name) => name?.Length ?? 0;
}
