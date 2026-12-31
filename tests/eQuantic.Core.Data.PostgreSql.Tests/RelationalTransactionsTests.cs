using System.Data;
using System.Data.Common;
using eQuantic.Core.Data.Relational;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>
///     A transaction whose connection was lost ends without a word. SqlClient answers the rollback its disposal asks for with
///     "The connection is closed", which would take the place of the failure that says what happened. Whether the driver has
///     noticed by then is a race no test on a server wins each time, so this one stands in for the transaction.
/// </summary>
[TestFixture]
public sealed class RelationalTransactionsTests
{
    [Test]
    public async Task A_transaction_whose_connection_is_lost_ends_without_hiding_what_happened()
    {
        var lost = new LostTransaction();

        var failure = Assert.ThrowsAsync<TimeoutException>(async () =>
        {
            try
            {
                await Task.Yield();
                throw new TimeoutException("what happened");
            }
            finally
            {
                await lost.EndAsync();
            }
        });

        Assert.That(failure!.Message, Is.EqualTo("what happened"));
        Assert.That(lost.Disposals, Is.EqualTo(1));
        await ((DbTransaction?)null).EndAsync();
    }

    private sealed class LostTransaction : DbTransaction
    {
        public int Disposals { get; private set; }

        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection? DbConnection => null;

        public override void Commit() => throw new InvalidOperationException("Invalid operation. The connection is closed.");

        public override void Rollback() => throw new InvalidOperationException("Invalid operation. The connection is closed.");

        protected override void Dispose(bool disposing)
        {
            Disposals++;
            Rollback();
        }
    }
}
