using System;
using System.Collections.Generic;
using System.Linq;
using System.ComponentModel;

namespace eQuantic.Core.Data.Migration;

/// <summary>
///     The rule every runner applies to a baseline migration (<see cref="MigrationAttribute.Baseline" />) before it runs
///     any of its steps: a baseline describes a schema as it stands, so it holds only steps that ensure a collection or an
///     index. Shared by the providers' runners; not meant to be called directly.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class MigrationBaseline
{
    /// <summary>Refuses a baseline that holds a step other than ensuring a collection or an index.</summary>
    /// <param name="attribute">The migration's attribute.</param>
    /// <param name="operations">The steps its <c>Up</c> declared.</param>
    /// <exception cref="InvalidOperationException">The baseline holds another step.</exception>
    public static void Check(MigrationAttribute attribute, IReadOnlyList<MigrationOperation> operations)
    {
        if (!attribute.Baseline)
        {
            return;
        }

        var others = operations
            .Where(operation => operation is not (EnsureCollectionOperation or EnsureIndexOperation))
            .Select(operation => operation.GetType().Name.Replace("Operation", string.Empty, StringComparison.Ordinal))
            .Distinct()
            .ToList();
        if (others.Count > 0)
        {
            throw new InvalidOperationException(
                $"The baseline migration '{attribute.Id}' holds {string.Join(", ", others)}: a baseline describes a schema as " +
                "it stands, so it holds only EnsureCollection and EnsureIndex steps. Move the rest to a migration after it.");
        }
    }
}
