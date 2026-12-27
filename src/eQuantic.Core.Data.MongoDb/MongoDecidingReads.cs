using MongoDB.Driver;

namespace eQuantic.Core.Data.MongoDb;

/// <summary>
///     Where the provider reads what it decides a write by: which migrations ran, where a counter starts, which documents
///     a set-based write is for, which unique indexes a batch skips duplicates by. The application's read preference and
///     read concern are for the application's own reads. A secondary that lags, or a <c>majority</c> read of what no
///     majority has yet, misses writes the primary already answered for, and a write decided by that repeats a migration,
///     hands a number out twice or reaches the wrong documents.
/// </summary>
internal static class MongoDecidingReads
{
    /// <summary>
    ///     The collection read on the primary, at read concern <c>local</c>: every write the primary acknowledged. After a
    ///     failover the primary is the elected node, which holds every write a majority acknowledged; one acknowledged by
    ///     the old primary alone (<c>w: 1</c>) may be gone, along with whatever it said.
    /// </summary>
    /// <remarks>
    ///     <c>local</c> is asked for by name, since a cluster can default to another
    ///     (<c>setDefaultRWConcern</c>). <c>linearizable</c> would also refuse a primary that was cut off and does not know
    ///     it yet, but a standalone server has no such level, and it waits for a majority on every read. Inside a
    ///     transaction the transaction's own settings hold, and the driver passes over these.
    /// </remarks>
    /// <typeparam name="TDocument">The document type.</typeparam>
    /// <param name="collection">The collection, with the client's settings.</param>
    public static IMongoCollection<TDocument> OnPrimary<TDocument>(this IMongoCollection<TDocument> collection) =>
        collection.WithReadPreference(ReadPreference.Primary).WithReadConcern(ReadConcern.Local);
}
