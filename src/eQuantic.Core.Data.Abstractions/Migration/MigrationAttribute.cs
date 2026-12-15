using System;

namespace eQuantic.Core.Data.Migration;

/// <summary>
/// Marks a class as a data migration and records its title and timestamp.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public class MigrationAttribute : Attribute
{
    /// <summary>
    /// Gets the migration title.
    /// </summary>
    public string Title { get; private set; }

    /// <summary>
    /// Gets the migration timestamp.
    /// </summary>
    public DateTime Date { get; private set; }

    /// <summary>
    /// Gets the stable, ordered identifier of the migration — the timestamp (for ordering and uniqueness)
    /// joined with the title. This is what the migration history records.
    /// </summary>
    public string Id => $"{Date:yyyyMMddHHmmss}_{Title}";

    /// <summary>
    /// Gets or sets whether the migration is a baseline: it describes a schema as it stands, so a database that already
    /// holds it adopts it rather than applies it. A baseline holds only steps that ensure a collection or an index. On
    /// the relational engines, a pending baseline whose tables all exist is recorded without running; one whose tables
    /// do not exist runs as any migration; one whose tables only partly exist is refused. On MongoDB, Cosmos DB and
    /// Cassandra, whose ensures create only what is missing, it runs as any migration does.
    /// </summary>
    public bool Baseline { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="MigrationAttribute"/> class.
    /// </summary>
    /// <param name="title">The migration title.</param>
    /// <param name="year">The year component of the migration timestamp.</param>
    /// <param name="month">The month component of the migration timestamp.</param>
    /// <param name="day">The day component of the migration timestamp.</param>
    /// <param name="hour">The hour component of the migration timestamp.</param>
    /// <param name="minute">The minute component of the migration timestamp.</param>
    /// <param name="second">The second component of the migration timestamp.</param>
    public MigrationAttribute(string title, int year, int month, int day, int hour, int minute, int second)
    {
        Title = title;
        Date = new DateTime(year, month, day, hour, minute, second);
    }
}
