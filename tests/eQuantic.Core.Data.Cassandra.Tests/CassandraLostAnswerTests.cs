using System.Net.Sockets;
using eQuantic.Core.Data.Cassandra.Repository;
using eQuantic.Core.Data.Repository;
using Microsoft.Extensions.DependencyInjection;
using global::Cassandra;

namespace eQuantic.Core.Data.Cassandra.Tests;

/// <summary>
///     Leases and sequences against a real Cassandra whose answers are lost: the server's container is paused, so the
///     statements it receives meanwhile run once it resumes, after the client gave their answers up. The driver keeps its
///     defaults, but for how long it waits.
/// </summary>
[TestFixture]
public sealed class CassandraLostAnswerTests : CassandraIntegrationTest
{
    private const string Insert = "INSERT INTO " + CassandraNamedLocks.TableName;

    /// <summary>How long the client waits for an answer.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(2);

    /// <summary>How long the server answers nothing: longer than the client waits, and shorter than it waits twice.</summary>
    private static readonly TimeSpan Outage = TimeSpan.FromSeconds(3);

    [Test]
    public async Task A_lease_whose_answer_did_not_come_in_time_is_held()
    {
        using var db = NewDatabase();
        using var client = new ImpatientSession(db.Keyspace, Patience);

        await TheLeaseIsHeldAsync(db, client, sentAfter: TimeSpan.Zero);

        Assert.That(client.Sent.Failures(Insert), Has.One.InstanceOf<OperationTimedOutException>());
    }

    [Test]
    public async Task A_lease_whose_answer_was_lost_to_a_driver_that_never_retries_is_held()
    {
        using var db = NewDatabase();
        using var client = new ImpatientSession(db.Keyspace, Patience, retries: FallthroughRetryPolicy.Instance);

        await TheLeaseIsHeldAsync(db, client, sentAfter: TimeSpan.Zero); // The timeout itself, not wrapped in what every node met.

        Assert.That(client.Sent.Failures(Insert), Has.One.InstanceOf<OperationTimedOutException>());
    }

    [Test]
    public async Task A_lease_whose_connection_closed_before_the_answer_is_held()
    {
        using var db = NewDatabase();
        using var client = new ImpatientSession(db.Keyspace, Patience, heartbeat: TimeSpan.FromMilliseconds(200));

        // A heartbeat sent before the insert is not answered either: once its time is up, the driver closes the connection.
        await TheLeaseIsHeldAsync(db, client, sentAfter: TimeSpan.FromMilliseconds(700));

        Assert.That(client.Sent.Failures(Insert), Has.One.InstanceOf<SocketException>());
    }

    [Test]
    public async Task A_lease_that_took_longer_to_settle_than_it_lasts_is_held_all_the_same()
    {
        var lease = TimeSpan.FromSeconds(2); // Its term counts from before the insert was sent, and the outage is longer.
        using var db = CassandraTestServer.NewDatabase(services => services.AddSingleton(new NamedLockOptions { LeaseDuration = lease }));
        using var client = new ImpatientSession(db.Keyspace, Patience);

        await TheLeaseIsHeldAsync(db, client, sentAfter: TimeSpan.Zero, heldFor: lease * 2);
    }

    [Test]
    public async Task A_lease_answered_late_is_renewed_before_its_term_ends()
    {
        // Answered after 1.5 seconds, renewed every 3 and lost at 3.6: a renewal counted from the answer would come too late.
        var options = new NamedLockOptions { LeaseDuration = TimeSpan.FromSeconds(4), RenewalInterval = TimeSpan.FromSeconds(3) };
        using var db = CassandraTestServer.NewDatabase(services => services.AddSingleton(options));
        using var client = new ImpatientSession(db.Keyspace, TimeSpan.FromSeconds(12));

        await TheLeaseIsHeldAsync(db, client, sentAfter: TimeSpan.Zero, heldFor: TimeSpan.FromSeconds(5), outage: TimeSpan.FromSeconds(1.5));

        Assert.That(client.Sent.Failures(Insert), Is.Empty);
    }

    [Test]
    public async Task An_acquisition_that_gave_up_does_not_send_its_lease_to_another_node()
    {
        using var db = NewDatabase();
        using var client = new ImpatientSession(db.Keyspace, Patience, visits: 2);
        using var holder = Holder(db, client);
        await WarmUpAsync(holder);
        var before = client.Sent.Count(Insert);

        await using (await CassandraTestServer.StallAsync(Outage))
        {
            Assert.That(() => holder.AcquireLockAsync("tenant", TimeSpan.FromSeconds(1)), Throws.InstanceOf<TimeoutException>());
        }

        await Task.Delay(Patience);
        Assert.That(client.Sent.Count(Insert) - before, Is.EqualTo(1),
            "sent again after the acquisition deleted what it may have left, it would hold the name for nobody");
    }

    [Test]
    public async Task An_acquisition_that_gave_up_before_its_lease_was_sent_does_not_send_it()
    {
        using var db = NewDatabase();
        await WarmUpAsync(db.Resolve<ILockingUnitOfWork>());
        using var client = new ImpatientSession(db.Keyspace, TimeSpan.FromSeconds(12));
        using var holder = Holder(db, client);
        await CassandraNamedLocks.EnsureTableAsync(client.Session, null); // What is left to do is to prepare the insert, and send it.

        await using (await CassandraTestServer.StallAsync(Outage))
        {
            Assert.That(() => holder.AcquireLockAsync("tenant", TimeSpan.FromSeconds(1)), Throws.InstanceOf<TimeoutException>());
        }

        await Task.Delay(Patience);
        Assert.That(client.Sent.Count(Insert), Is.Zero, "the insert was prepared once the server resumed, and nobody wanted it any more");
    }

    [Test]
    public async Task A_sequence_advanced_twice_by_the_driver_hands_no_number_out_twice()
    {
        using var db = NewDatabase();
        using var client = new ImpatientSession(db.Keyspace, Patience, visits: 2);
        const string advance = "UPDATE " + CassandraSequences.TableName;
        var numbers = new List<long>();
        for (var i = 0; i < 4; i++)
        {
            numbers.Add(await NextAsync(client.Session));
        }

        // The server stops between the read of the sequence and the compare-and-set that advances it.
        IAsyncDisposable? stall = null;
        client.Sent.Answered = async cql =>
        {
            if (stall is null && cql.StartsWith("SELECT value", StringComparison.Ordinal))
            {
                stall = await CassandraTestServer.StallAsync(Outage);
            }
        };
        var before = client.Sent.Count(advance);
        numbers.Add(await NextAsync(client.Session));
        await stall!.DisposeAsync();
        Assert.That(client.Sent.Count(advance) - before, Is.GreaterThanOrEqualTo(2), "the driver sent the compare-and-set again");
        await Task.Delay(Patience);
        numbers.Add(await NextAsync(client.Session));
        numbers.Add(await NextAsync(db.Session));

        Assert.That(numbers, Is.Unique.And.Ordered);

        static Task<long> NextAsync(ISession session) => CassandraSequences.AdvanceAsync(session, "dockets.number", 1, null, false, null);
    }

    /// <summary>
    ///     The insert lands once the server resumes, after the client stopped waiting for its answer: the acquisition finds
    ///     its own lease there and holds it, and it is a lease like any other.
    /// </summary>
    private static async Task TheLeaseIsHeldAsync(CassandraTestDatabase db, ImpatientSession client, TimeSpan sentAfter,
        TimeSpan heldFor = default, TimeSpan? outage = null)
    {
        using var holder = Holder(db, client);
        await WarmUpAsync(holder);
        var other = db.Resolve<ILockingUnitOfWork>();

        INamedLock held;
        await using (await CassandraTestServer.StallAsync(outage ?? Outage))
        {
            await Task.Delay(sentAfter);
            held = await holder.AcquireLockAsync("tenant", TimeSpan.FromSeconds(30));
        }

        await using (held)
        {
            await Task.Delay(heldFor);
            Assert.That(held.Lost.IsCancellationRequested, Is.False);
            Assert.That(() => other.AcquireLockAsync("tenant", TimeSpan.Zero), Throws.InstanceOf<TimeoutException>());
        }

        await using (await other.AcquireLockAsync("tenant", TimeSpan.Zero))
        {
        }
    }

    /// <summary>A unit of work of its own over the client's session.</summary>
    private static CassandraDefaultUnitOfWork Holder(CassandraTestDatabase db, ImpatientSession client) =>
        new(db.Resolve<IServiceProvider>(), client.Session, db.Resolve<CassandraModel>());

    /// <summary>The leases' table is there, their statements are prepared, and every connection is in the keyspace.</summary>
    private static async Task WarmUpAsync(ILockingUnitOfWork holder)
    {
        for (var i = 0; i < 4; i++)
        {
            await using (await holder.AcquireLockAsync($"warm-up {i}", TimeSpan.FromSeconds(30)))
            {
            }
        }
    }
}
