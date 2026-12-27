namespace eQuantic.Core.Data.Relational.Migration;

/// <summary>
///     How a migration runs again on an engine that keeps the steps of one that failed (MySQL, MariaDB): each step has to
///     find what an earlier run left and go on from it, also when the server finished a step after the client gave up.
/// </summary>
internal abstract class SqlRepeatableSteps
{
    /// <summary>Whether the table already has the very index a step is about to create, under the same name.</summary>
    /// <param name="context">The migration's context, whose commands take its timeout.</param>
    /// <param name="table">The table's name.</param>
    /// <param name="name">The index's name.</param>
    /// <param name="createIndex">The statement creating the index on the table it is given, quoted.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public abstract Task<bool> HasIndexAsync(RelationalMigrationExecutionContext context, string table, string name,
        Func<string, string> createIndex, CancellationToken cancellationToken);

    /// <summary>Creates a table that references one that is not there yet.</summary>
    /// <param name="context">The migration's context.</param>
    /// <param name="createTable">The table's statement, its foreign keys included.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public abstract Task CreateReferencingTableAsync(RelationalMigrationExecutionContext context, string createTable,
        CancellationToken cancellationToken);

    /// <summary>The foreign keys of the schema in use whose referenced table does not exist: the table, and the one it references.</summary>
    /// <param name="context">The migration's context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public abstract Task<IReadOnlyList<(string Table, string Principal)>> DanglingReferencesAsync(
        RelationalMigrationExecutionContext context, CancellationToken cancellationToken);
}
