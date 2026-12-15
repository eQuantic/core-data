using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>An appointment held as instants: a <see cref="DateTimeOffset" /> and a nullable one, with no date storage rule.</summary>
public sealed class Appointment : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Title { get; set; } = "";

    public DateTimeOffset StartsAt { get; set; }

    public DateTimeOffset? EndsAt { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>The appointments' table, the same on every engine.</summary>
internal static class MomentSchema
{
    public static RelationalModelBuilder Configure(RelationalModelBuilder builder) => builder
        .Entity<Appointment>(entity => entity.Required(x => x.StartsAt));

    public static void Migrate(IMigrationBuilder migration) => migration
        .For<Appointment>(appointment => appointment.EnsureCollection());
}

/// <summary>
///     A <see cref="DateTimeOffset" /> member round-trips: written, read back as the same instant, filtered and ordered
///     on, the nullable one as null and as a value. The same on every engine.
/// </summary>
internal static class MomentScenarios
{
    private static readonly DateTimeOffset Lisbon = new(2026, 12, 15, 10, 30, 0, TimeSpan.FromHours(1));
    private static readonly DateTimeOffset Utc = new(2026, 12, 15, 8, 0, 0, TimeSpan.Zero);

    public static async Task ADateTimeOffsetRoundTrips(Func<IServiceScope> newScope)
    {
        var early = new Appointment { Title = "early", StartsAt = Utc };
        var late = new Appointment { Title = "late", StartsAt = Lisbon, EndsAt = Lisbon.AddHours(1) };

        using (var scope = newScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IAsyncRepository<Appointment, Guid>>();
            await repo.AddAsync(late);
            await repo.AddAsync(early);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        using (var scope = newScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IAsyncRepository<Appointment, Guid>>();

            var read = await repo.GetAsync(late.Id);
            Assert.That(read, Is.Not.Null);
            Assert.That(read!.StartsAt.UtcDateTime, Is.EqualTo(Lisbon.UtcDateTime), "the same instant comes back");
            Assert.That(read.EndsAt?.UtcDateTime, Is.EqualTo(Lisbon.AddHours(1).UtcDateTime), "a nullable one holding a value");
            Assert.That((await repo.GetAsync(early.Id))!.EndsAt, Is.Null, "a nullable one holding none");

            var after = await repo.GetAllAsync(new QueryOptions<Appointment>()
                .Where(x => x.StartsAt > Utc.AddMinutes(30)));
            Assert.That(after.Select(x => x.Title), Is.EqualTo(new[] { "late" }), "a filter compares instants");

            var ordered = await repo.GetAllAsync(new QueryOptions<Appointment>().OrderBy(x => x.StartsAt));
            Assert.That(ordered.Select(x => x.Title), Is.EqualTo(new[] { "early", "late" }), "an order follows the instants");
        }
    }
}
