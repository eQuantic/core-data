using System.Collections.Generic;
using System.Linq;

namespace eQuantic.Core.Data.Evolution;

/// <summary>
///     A store described in its own vocabulary — the names and types the database itself uses, not the CLR ones.
///     <para>
///         This is deliberately not a <see cref="ModelSnapshot" />. A snapshot records the model, in CLR terms, so
///         two versions of the model can be compared. This records the database, so what the engine would create
///         can be compared against what is actually there — and the only way that comparison is trustworthy is if
///         both sides are spelled the same way. Producing both is one provider's job for exactly that reason.
///     </para>
/// </summary>
/// <param name="Provider">The store.</param>
/// <param name="Collections">The collections described, in no particular order.</param>
public sealed record DatabaseSnapshot(string Provider, IReadOnlyList<DatabaseCollection> Collections)
{
    /// <summary>The collection stored under the given name, or <c>null</c>.</summary>
    /// <param name="name">The stored name.</param>
    public DatabaseCollection? For(string name) =>
        Collections.FirstOrDefault(collection => collection.Name == name);
}

/// <summary>One table, collection or container.</summary>
/// <param name="Name">The name it is stored under.</param>
/// <param name="EntityType">The CLR type mapped to it, so a finding can name something the reader recognises.</param>
/// <param name="Fields">Its fields.</param>
public sealed record DatabaseCollection(string Name, string EntityType, IReadOnlyList<DatabaseField> Fields)
{
    /// <summary>
    ///     What the store distributes the rows or documents by, in order, where it has such a thing. Empty for the
    ///     relational stores, which do not.
    ///     <para>
    ///         Worth comparing above everything else: a partition key is fixed when the table or container is
    ///         created, so finding a different one means the store cannot be brought to the model at all — no
    ///         migration relocates what is already written. That is a thing to learn from a check rather than from
    ///         a deployment.
    ///     </para>
    /// </summary>
    public IReadOnlyList<string> PartitionKeys { get; init; } = [];

    /// <summary>
    ///     The indexes the collection is expected to carry, or does. Empty where a store's drift check does not
    ///     look at them.
    ///     <para>
    ///         Worth its own list because an index is the one thing a schemaless store still declares. A MongoDB
    ///         collection has no shape to compare, but it does have the indexes the model asked for — and one of
    ///         them decides whether documents expire at all.
    ///     </para>
    /// </summary>
    public IReadOnlyList<DatabaseIndex> Indexes { get; init; } = [];

    /// <summary>The field stored under the given name, or <c>null</c>.</summary>
    /// <param name="name">The stored name.</param>
    public DatabaseField? Field(string name) =>
        Fields.FirstOrDefault(field => field.Name == name);

    /// <summary>The index stored under the given name, or <c>null</c>.</summary>
    /// <param name="name">The index's name.</param>
    public DatabaseIndex? Index(string name) =>
        Indexes.FirstOrDefault(index => index.Name == name);
}

/// <summary>One index.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Keys">The members it is built on, in order, canonicalized so the two sides compare.</param>
public sealed record DatabaseIndex(string Name, string Keys)
{
    /// <summary>
    ///     Whether this index is what deletes documents when their time is up. Absent, nothing else does — so
    ///     unlike every other index, its absence changes what the store holds rather than how fast it is read.
    /// </summary>
    public bool ExpiresDocuments { get; init; }
}

/// <summary>One column or field.</summary>
/// <param name="Name">The name it is stored under.</param>
/// <param name="StoredType">Its type, canonicalized so the two sides of a comparison are spelled alike.</param>
/// <param name="Nullable">Whether the store accepts no value for it.</param>
public sealed record DatabaseField(string Name, string StoredType, bool Nullable)
{
    /// <summary>
    ///     The collation its text compares by: the one the model's declaration gives it, on the expected side, and the one it
    ///     has, on the observed one. <c>null</c> on the expected side asks nothing of it.
    /// </summary>
    public string? Collation { get; init; }
}
