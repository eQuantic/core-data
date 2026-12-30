using eQuantic.Core.Data.Migration;
using MongoDB.Driver;

namespace eQuantic.Core.Data.MongoDb.Migration;

/// <summary>
///     The MongoDB execution context handed to a <see cref="IMigrationBuilder.Run" /> escape hatch: it exposes
///     the target <see cref="IMongoDatabase" /> so a migration can do anything the driver allows when the fluent
///     operations are not enough.
/// </summary>
/// <remarks>
///     The database the runner gives asks for a majority of the replica set to acknowledge every write, whatever the
///     client's write concern, as the migration's other steps and its record do: a failover then never leaves the record
///     without what the step wrote. A transaction (which commits with its own options or the client's), a raw command and a
///     client of the step's own do not take it from here, and have to ask for it. Reads follow the client's read preference.
/// </remarks>
/// <param name="database">The target database.</param>
public sealed class MongoMigrationExecutionContext(IMongoDatabase database) : IMigrationExecutionContext
{
    /// <summary>The target database; its writes wait for a majority in a migration run (see the type's remarks).</summary>
    public IMongoDatabase Database { get; } = database;
}

/// <summary>Convenience access to the MongoDB handle from the provider-agnostic <see cref="IMigrationExecutionContext" />.</summary>
public static class MongoMigrationExecutionContextExtensions
{
    /// <summary>Narrows the context to MongoDB (e.g. <c>ctx.AsMongo().Database</c>).</summary>
    /// <param name="context">The provider-agnostic context.</param>
    /// <returns>The MongoDB context.</returns>
    public static MongoMigrationExecutionContext AsMongo(this IMigrationExecutionContext context) =>
        (MongoMigrationExecutionContext)context;
}
