using eQuantic.Core.Data.PostgreSql.Extensions;
using eQuantic.Core.Data.Relational;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>A foreign key or a check the model cannot honour is refused when the model is built, naming it. No database.</summary>
[TestFixture]
public sealed class ConstraintModelTests
{
    private static RelationalModel Build(Action<RelationalModelBuilder> model) =>
        new ServiceCollection().AddPostgreSqlDatabase("Host=localhost", model).BuildServiceProvider()
            .GetRequiredService<RelationalModel>();

    [Test]
    public void A_foreign_key_to_an_unmapped_entity_is_refused() =>
        Assert.That(() => Build(model => model.Entity<Loan>(loan => loan.ForeignKey<Patron>(x => x.PatronId))),
            Throws.InvalidOperationException.With.Message.Contain("Loan.PatronId").And.Message.Contain("does not map"));

    [Test]
    public void A_foreign_key_of_another_type_is_refused() =>
        Assert.That(() => Build(model => model
                .Entity<Patron>(_ => { })
                .Entity<Shelf>(shelf => shelf.ForeignKey<Patron>(x => x.Aisle))),
            Throws.InvalidOperationException.With.Message.Contain("Shelf.Aisle").And.Message.Contain("holds the key it references"));

    [Test]
    public void Set_null_on_a_required_member_is_refused() =>
        Assert.That(() => Build(model => model
                .Entity<Patron>(_ => { })
                .Entity<Loan>(loan => loan.Required(x => x.PatronId).ForeignKey<Patron>(x => x.PatronId, OnDelete.SetNull))),
            Throws.InvalidOperationException.With.Message.Contain("Loan.PatronId").And.Message.Contain("required"));

    [Test]
    public void A_foreign_key_name_longer_than_the_engine_keeps_is_refused() =>
        Assert.That(() => Build(model => model
                .Entity<Patron>(_ => { })
                .Entity<Loan>(loan => loan.ForeignKey<Patron>(x => x.PatronId, name: new string('f', 64)))),
            Throws.InvalidOperationException.With.Message.Contain("63 characters"));

    [Test]
    public void A_check_that_cannot_be_rendered_is_refused() =>
        Assert.That(() => Build(model => model.Entity<Shelf>(shelf => shelf.Check("ck_odd", x => x.Aisle.GetHashCode() > 0))),
            Throws.TypeOf<NotSupportedException>().With.Message.Contain("ck_odd"));

    [Test]
    public void A_foreign_key_takes_the_name_entity_framework_gives_it()
    {
        var model = Build(model => model
            .Entity<Patron>(_ => { })
            .Entity<Loan>(loan => loan.ForeignKey<Patron>(x => x.PatronId, OnDelete.Cascade)));
        var loans = model.For(typeof(Loan));

        Assert.That(loans.ForeignKeyName(loans.ForeignKeys.Single(), model.For(typeof(Patron))), Is.EqualTo("fk_loan_patron_patron_id"));
    }
}
