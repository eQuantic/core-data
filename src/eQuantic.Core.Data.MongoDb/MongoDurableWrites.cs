using MongoDB.Driver;

namespace eQuantic.Core.Data.MongoDb;

/// <summary>
///     How a migration writes what a failover must not take back. A write the primary alone acknowledged (<c>w: 1</c>) is
///     gone when a node that never had it is elected. A migration is two such writes, its steps and its record, and one
///     that goes without the other is worse than losing both: the record alone means the steps never run again.
/// </summary>
internal static class MongoDurableWrites
{
    /// <summary>
    ///     The database with every write acknowledged by a majority of the replica set, its collections' and its commands'
    ///     (<c>create</c>, <c>createIndexes</c>, <c>renameCollection</c>, <c>drop</c>) alike, whatever number the client asks
    ///     for: no number is a majority of every set. The client's <c>wtimeout</c> still bounds the wait, and its
    ///     <c>journal=true</c> still holds. Its <c>journal=false</c> does not: the majority would have the write in memory
    ///     alone. A standalone server takes the same write concern, and acknowledges by itself.
    /// </summary>
    /// <remarks>
    ///     A transaction does not take it (it commits with the write concern of its own options, or the client's), and
    ///     neither does a raw command.
    /// </remarks>
    /// <param name="database">The database, with the client's settings.</param>
    public static IMongoDatabase OnMajority(this IMongoDatabase database)
    {
        var asked = database.Settings.WriteConcern;
        return database.WithWriteConcern(WriteConcern.WMajority.With(
            wTimeout: asked.WTimeout, journal: asked.Journal is true ? true : null));
    }
}
