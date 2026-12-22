using System;

namespace eQuantic.Core.Data.Modeling;

/// <summary>
///     The store-neutral modeling vocabulary: <b>one</b> set of eQuantic-owned annotations that every provider
///     interprets — no driver attributes on entities (<c>[BsonElement]</c>, EF's <c>[Column]</c>…), no rewrite
///     when an entity moves between stores. The names are deliberately distinct from
///     <c>System.ComponentModel.DataAnnotations</c> so both can coexist without ambiguity.
///     <para>
///         Precedence is explicit and deterministic: <b>conventions &lt; annotations &lt; fluent</b> — the
///         annotations seed each provider's model builder, and fluent configuration overrides them. Each
///         provider honours the subset that maps to its store (the model's <c>Explain()</c> shows the outcome);
///         annotations outside a store's vocabulary are ignored, never errors.
///     </para>
/// </summary>
/// <remarks>Applies to the class: the storage name — table, collection or container.</remarks>
[AttributeUsage(AttributeTargets.Class)]
public sealed class EntityAttribute(string name) : Attribute
{
    /// <summary>The storage name.</summary>
    public string Name { get; } = name;

    /// <summary>The storage name declared for <paramref name="entityType" />, or <c>null</c>.</summary>
    public static string? NameFor(Type entityType) =>
        (GetCustomAttribute(entityType, typeof(EntityAttribute)) as EntityAttribute)?.Name;
}

/// <summary>Declares the entity's key member (a member named <c>Id</c> is the convention otherwise).</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class EntityKeyAttribute : Attribute
{
    /// <summary>Whether the store generates the key (identity): inserts omit it and read it back where supported.</summary>
    public bool Generated { get; set; }
}

/// <summary>
///     The member's stored name — a column (relational), a document field (MongoDB) — when the provider's
///     naming convention does not fit. On a member of an enum declared native (relational
///     <c>Enum&lt;TEnum&gt;(...)</c>), it is the label the enum type stores for that member.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class StoredAsAttribute(string name) : Attribute
{
    /// <summary>The stored name.</summary>
    public string Name { get; } = name;
}

/// <summary>Excludes the member from the mapping (navigations are excluded automatically; this is for the rest).</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class UnmappedAttribute : Attribute;

/// <summary>
///     The member's previous stored name, so a rename reads as a rename. A model comparison sees only that one
///     name is gone and another has appeared; without this it cannot tell a rename from a member dropped and
///     another added — and on a document store that difference is whether the data survives. Declaring the old
///     name makes the intent explicit and lets the change be generated as a rename, keeping the values.
///     <para>Name several when a member has been renamed more than once; the comparison accepts any of them.</para>
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = true)]
public sealed class PreviousNameAttribute(string name) : Attribute
{
    /// <summary>The stored name this member used to have.</summary>
    public string Name { get; } = name;
}

/// <summary>
///     The value existing records take when this member is added to a model that is already in production.
///     <para>
///         On a relational store the column arrives with it as its default; on a document store it is written
///         into the documents that predate the member. That second case is the one that bites: a document
///         without the element does not fail to load, it loads as <c>default(T)</c> — an enum becomes its first
///         value, a date becomes <c>0001-01-01</c> — so the data is quietly wrong rather than loudly missing.
///     </para>
///     <para>
///         The value belongs to the domain, not to the schema, which is why the engine will not invent one: a
///         member added without it produces a change that refuses to run until you say what the existing records
///         should hold.
///     </para>
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class DefaultValueAttribute(object value) : Attribute
{
    /// <summary>The value existing records take.</summary>
    public object Value { get; } = value;
}

/// <summary>
///     Declares the member part of the <b>partition key</b> — the access-pattern declaration: Cassandra's
///     partition key and Cosmos DB's partition key path (compose with <see cref="Order" /> — Cosmos builds a
///     hierarchical, multi-hash key from up to three members). Relational stores and MongoDB have no partition
///     concept and ignore it.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class PartitionKeyAttribute : Attribute
{
    /// <summary>The member's position in a composite partition key.</summary>
    public int Order { get; set; }
}

/// <summary>
///     Declares an ordered-read member — "I read this sorted, within the key" — and each store materializes the
///     declaration as well as it can: Cassandra as a real clustering key (rows physically ordered in the
///     partition), relational stores and MongoDB as a multi-column index with the declared directions, Cosmos DB
///     as a composite index on the container's policy (two or more members). The semantics of queries never
///     change; only the plan does.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ClusteringKeyAttribute : Attribute
{
    /// <summary>The member's position among the clustering keys.</summary>
    public int Order { get; set; }

    /// <summary>Whether the clustering order is descending.</summary>
    public bool Descending { get; set; }
}

/// <summary>
///     How a store compares a text member: in a filter, in a unique index, in a join. PostgreSQL, MongoDB, Cosmos DB and
///     Cassandra tell apart every two texts that differ, whatever is declared. SQL Server, MySQL and MariaDB compare by the
///     column's collation, and the one a database has by default takes <c>abc</c> and <c>ABC</c> for the same text (and
///     <c>résumé</c> and <c>resume</c>, on MySQL and MariaDB): there the declaration gives the column a collation that
///     does not.
/// </summary>
public enum TextComparison
{
    /// <summary>As the database compares: the column takes its collation.</summary>
    Store = 0,

    /// <summary>
    ///     Case and accents tell two texts apart, and text sorts as a person reads it (<c>apple</c>, <c>Banana</c>,
    ///     <c>cherry</c>): for names and titles. It compares as language does, so texts that read the same may be the
    ///     same: an accent apart from its letter, or an invisible character inside (all of them on MySQL and MariaDB,
    ///     some on SQL Server). What identifies something takes <see cref="Ordinal" />.
    /// </summary>
    CaseSensitive = 1,

    /// <summary>
    ///     Two texts are the same only when their characters are, and text sorts by their code points (<c>Banana</c>,
    ///     <c>apple</c>, <c>cherry</c>): for whatever identifies something, a login, a token or a code. What PostgreSQL
    ///     answers for every text. SQL Server still ignores trailing spaces, as it does under every collation.
    /// </summary>
    Ordinal = 2,
}

/// <summary>
///     Declares storage facets for a member — a maximum <see cref="Length" /> for text or bytes, a
///     <see cref="Precision" />/<see cref="Scale" /> for decimals, how text compares (<see cref="Comparison" />), and
///     whether the store must hold a value (<see cref="Required" />). Relational DDL sizes the column with them
///     (<c>varchar(n)</c>, <c>varbinary(n)</c>, <c>numeric(p,s)</c>, <c>NOT NULL</c>); stores without sized types or column nullability ignore them, and <c>Explain()</c> says so.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class FacetAttribute : Attribute
{
    /// <summary>
    ///     The <see cref="Length" /> of a member with no limit of its own: the store's unbounded text or bytes
    ///     (<c>text</c>, <c>nvarchar(max)</c>, <c>longtext</c>), which no index can hold.
    /// </summary>
    public const int Unbounded = int.MaxValue;

    /// <summary>
    ///     The maximum length of text, or of a <c>byte[]</c>. 0 keeps the store's default, which is unbounded on
    ///     PostgreSQL and short enough to index on SQL Server (450 characters), MySQL and MariaDB (255). A length over what
    ///     the store sizes, <see cref="Unbounded" /> included, is its unbounded type.
    /// </summary>
    public int Length { get; set; }

    /// <summary>The total number of significant digits (0 = the store's default).</summary>
    public int Precision { get; set; }

    /// <summary>The number of digits after the decimal point.</summary>
    public int Scale { get; set; }

    /// <summary>
    ///     How the store compares the member's text: <see cref="TextComparison.Store" /> leaves it to the database, which
    ///     ignores case by default on SQL Server, MySQL and MariaDB.
    /// </summary>
    public TextComparison Comparison { get; set; }

    /// <summary>
    ///     Whether the store must hold a value for the member: the relational stores create the column
    ///     <c>NOT NULL</c> and refuse a row that leaves it null, and the drift check expects it so. MongoDB, Cosmos DB
    ///     and Cassandra have no column nullability and ignore it. A key is required with or without it. Adding a
    ///     required column to a table that has rows needs the value those rows take (<see cref="DefaultValueAttribute" />).
    /// </summary>
    public bool Required { get; set; }
}

/// <summary>
///     Declares how a date member (<c>DateTime</c> or <c>DateTimeOffset</c>) is stored: without its time zone, as the
///     UTC wall time, and to how many fractional digits of a second. A value is converted to UTC before it is written
///     (a <c>Local</c> <c>DateTime</c> by its zone, an <c>Unspecified</c> one taken as UTC, a <c>DateTimeOffset</c> by
///     its offset), rounded to the precision, and read back as UTC — whatever the time zone of the store's session.
///     <para>
///         The stored form: <c>timestamp(p) without time zone</c> on PostgreSQL, <c>datetime(p)</c> on MySQL and
///         MariaDB, <c>datetime2(p)</c> on SQL Server, each with the store's default precision when none is
///         declared; MongoDB, Cosmos DB and Cassandra store the instant as they always do, and round it the same way.
///     </para>
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class DateStorageAttribute : Attribute
{
    /// <summary>
    ///     Whether the store holds the UTC wall time with no zone attached (PostgreSQL's
    ///     <c>timestamp without time zone</c>) instead of the store's zoned type. Every store reads it back as UTC.
    /// </summary>
    public bool WithoutZone { get; set; }

    /// <summary>
    ///     The fractional digits of a second kept, from 0 to 6; <c>-1</c> (the default) keeps the store's own. The value
    ///     is rounded to it, half away from zero, before it is written. MongoDB and Cassandra keep milliseconds, so a
    ///     precision above 3 is refused there.
    /// </summary>
    public int Precision { get; set; } = -1;
}

/// <summary>
///     Declares the optimistic-concurrency token: the versioned column on relational stores
///     (<c>WHERE … AND version = @old</c>, bumped on every write), the <c>_etag</c> member on Cosmos DB
///     (conditional <c>If-Match</c> replace).
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ConcurrencyTokenAttribute : Attribute;

/// <summary>Declares a Cassandra <c>counter</c> column (the table mutates through increments, never inserts).</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class CounterAttribute : Attribute;

/// <summary>What a search index can match — and therefore which <c>LIKE</c> shapes push down.</summary>
public enum SearchMode
{
    /// <summary>Substring matching (<c>StartsWith</c>, <c>EndsWith</c>, <c>Contains</c> and any pattern).</summary>
    Contains,

    /// <summary>Prefix matching only (<c>StartsWith</c>).</summary>
    Prefix,
}

/// <summary>
///     Declares a search-indexed text member: <c>StartsWith</c>/<c>EndsWith</c>/<c>Contains</c> and
///     <c>Db.Like</c> push down natively on it (Cassandra SASI; the migration creates the index).
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SearchIndexAttribute : Attribute
{
    /// <summary>The matching mode (<see cref="SearchMode.Contains" /> by default).</summary>
    public SearchMode Mode { get; set; } = SearchMode.Contains;

    /// <summary>
    ///     Whether the index matches without regard to case (<c>false</c> by default): text tests that ignore case
    ///     (<c>string.Equals(x.Name, v, StringComparison.OrdinalIgnoreCase)</c>, <c>Contains(v, …IgnoreCase)</c>,
    ///     <c>x.Name.ToLower() == v</c>) push down on it (Cassandra SASI with a non-tokenizing, case-insensitive analyzer).
    /// </summary>
    public bool CaseInsensitive { get; set; }
}

/// <summary>Declares the entity's default time-to-live (Cosmos DB container TTL).</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class TimeToLiveAttribute(int seconds) : Attribute
{
    /// <summary>The default TTL, in seconds.</summary>
    public int Seconds { get; } = seconds;
}
