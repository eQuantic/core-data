using eQuantic.Core.Data.MySql.Extensions;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>
///     A database's model composes from every contribution: a module's own, a second registration of the same database,
///     and none dropped without a word. No connection is opened: building the model needs none.
/// </summary>
[TestFixture]
public sealed class MySqlModelContributionTests
{
    private const string Connection = "Server=unused";

    private static IReadOnlyCollection<Type> Mapped(IServiceCollection services)
    {
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<RelationalModel>().Configurations.Keys.ToList();
    }

    [Test]
    public void A_second_registration_of_the_same_database_adds_its_model()
    {
        var services = new ServiceCollection()
            .AddMySqlDatabase(Connection, model => model.Entity<Appointment>(_ => { }))
            .AddMySqlDatabase(Connection, model => model.Entity<Ticket>(entity => entity.Key(x => x.Id, generated: true)));

        Assert.That(Mapped(services), Is.EquivalentTo(new[] { typeof(Appointment), typeof(Ticket) }));
    }

    [Test]
    public void A_contribution_before_the_database_and_one_after_it_both_compose()
    {
        var services = new ServiceCollection()
            .AddRelationalModel(model => model.Entity<Appointment>(_ => { }))
            .AddMySqlDatabase(Connection, model => model.Entity<Ticket>(entity => entity.Key(x => x.Id, generated: true)))
            .AddRelationalModel(model => model.Entity<SaleOrder>(entity => entity.Table("sale_orders")));

        Assert.That(Mapped(services), Is.EquivalentTo(new[] { typeof(Appointment), typeof(Ticket), typeof(SaleOrder) }));
    }

    [Test]
    public void Another_connection_string_is_refused_naming_the_database_already_there()
    {
        var services = new ServiceCollection().AddMySqlDatabase(Connection, model => model.Entity<Appointment>(_ => { }));

        Assert.That(() => services.AddMySqlDatabase(Connection + ";Timeout=5", model => model.Entity<Ticket>(_ => { })),
            Throws.InvalidOperationException.With.Message.Contain("already registered with another connection string"));
    }

    [Test]
    public void A_type_mapped_by_two_contributions_is_refused_naming_it()
    {
        var services = new ServiceCollection().AddMySqlDatabase(Connection, model => model.Entity<Appointment>(_ => { }));

        Assert.That(() => services.AddRelationalModel(model => model.Entity<Appointment>(_ => { })),
            Throws.InvalidOperationException.With.Message.Contain("'Appointment' is mapped more than once"));
        Assert.That(Mapped(services), Is.EquivalentTo(new[] { typeof(Appointment) }),
            "the refused contribution was not kept: the model still builds");
    }

    [Test]
    public void Another_engine_is_refused_naming_the_one_already_there()
    {
        var services = new ServiceCollection().AddMySqlDatabase(Connection, model => model.Entity<Appointment>(_ => { }));

        Assert.That(() => services.AddMariaDbDatabase(Connection, model => model.Entity<Ticket>(_ => { })),
            Throws.InvalidOperationException.With.Message.Contain("A MySQL database is already registered, so a MariaDB one"));
    }
}
