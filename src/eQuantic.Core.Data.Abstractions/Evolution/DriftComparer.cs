using System;
using System.Collections.Generic;
using System.Linq;

namespace eQuantic.Core.Data.Evolution;

/// <summary>
///     Compares what the model says a store should hold against what it does hold.
///     <para>
///         This is the check nothing else performs. A migration history says which changes <em>ran</em>; it cannot
///         say whether someone altered a column afterwards, whether a change was applied by hand on one
///         environment and not another, or whether a half-finished migration left the store between two states.
///         Only looking answers that.
///     </para>
///     <para>
///         The comparison itself is deliberately dull, because both sides arrive in the same vocabulary — the
///         provider that reads the database also renders the model through the same dialect. Everything difficult
///         about spelling a type happens before this point.
///     </para>
/// </summary>
public static class DriftComparer
{
    /// <summary>Compares the two descriptions.</summary>
    /// <param name="expected">What the model says.</param>
    /// <param name="observed">What the store holds.</param>
    /// <exception cref="InvalidOperationException">The descriptions belong to different stores.</exception>
    public static DriftReport Compare(DatabaseSnapshot expected, DatabaseSnapshot observed)
    {
        if (!string.Equals(expected.Provider, observed.Provider, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"The model describes '{expected.Provider}' and the database answered as '{observed.Provider}'.");
        }

        var findings = new List<DriftFinding>();

        foreach (var collection in expected.Collections)
        {
            var actual = observed.For(collection.Name);
            if (actual is null)
            {
                findings.Add(new DriftFinding(DriftKind.MissingCollection, collection.EntityType, collection.Name));
                continue;
            }

            if (!collection.PartitionKeys.SequenceEqual(actual.PartitionKeys, StringComparer.OrdinalIgnoreCase))
            {
                findings.Add(new DriftFinding(DriftKind.PartitionKeyDiffers, collection.EntityType, collection.Name)
                {
                    Expected = Join(collection.PartitionKeys),
                    Found = Join(actual.PartitionKeys),
                });
            }

            CompareFields(collection, actual, findings);
            CompareIndexes(collection, actual, findings);
        }

        return new DriftReport(expected.Provider, findings);
    }

    private static void CompareIndexes(DatabaseCollection expected, DatabaseCollection observed,
        List<DriftFinding> findings)
    {
        foreach (var index in expected.Indexes)
        {
            var actual = observed.Index(index.Name);
            if (actual is null)
            {
                findings.Add(new DriftFinding(DriftKind.MissingIndex, expected.EntityType, expected.Name)
                {
                    Field = index.Name,
                    Expected = index.Keys,
                    ExpiresDocuments = index.ExpiresDocuments,
                });
                continue;
            }

            if (!string.Equals(index.Keys, actual.Keys, StringComparison.Ordinal))
            {
                findings.Add(new DriftFinding(DriftKind.IndexDiffers, expected.EntityType, expected.Name)
                {
                    Field = index.Name,
                    Expected = index.Keys,
                    Found = actual.Keys,
                    ExpiresDocuments = index.ExpiresDocuments,
                });
            }
        }

        var declared = expected.Indexes.Select(index => index.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var index in observed.Indexes.Where(index => !declared.Contains(index.Name)))
        {
            findings.Add(new DriftFinding(DriftKind.UnexpectedIndex, expected.EntityType, expected.Name)
            {
                Field = index.Name,
                Found = index.Keys,
            });
        }
    }

    private static string Type(DatabaseField field, bool collates) =>
        collates && field.Collation is { } collation ? $"{field.StoredType} collate {collation}" : field.StoredType;

    private static string Join(IReadOnlyList<string> keys) =>
        keys.Count == 0 ? "no partition key" : string.Join(", ", keys);

    private static void CompareFields(DatabaseCollection expected, DatabaseCollection observed,
        List<DriftFinding> findings)
    {
        foreach (var field in expected.Fields)
        {
            var actual = observed.Field(field.Name);
            if (actual is null)
            {
                findings.Add(new DriftFinding(DriftKind.MissingField, expected.EntityType, expected.Name)
                {
                    Field = field.Name,
                    Expected = field.StoredType,
                });
                continue;
            }

            // How text compares decides which rows a filter finds and which a unique index refuses, so another collation is
            // another type, where the model asked for one.
            var collates = field.Collation is not null;
            if (!string.Equals(field.StoredType, actual.StoredType, StringComparison.Ordinal)
                || (collates && !string.Equals(field.Collation, actual.Collation, StringComparison.OrdinalIgnoreCase)))
            {
                findings.Add(new DriftFinding(DriftKind.TypeDiffers, expected.EntityType, expected.Name)
                {
                    Field = field.Name,
                    Expected = Type(field, collates),
                    Found = Type(actual, collates),
                });
            }

            if (field.Nullable != actual.Nullable)
            {
                findings.Add(new DriftFinding(DriftKind.NullabilityDiffers, expected.EntityType, expected.Name)
                {
                    Field = field.Name,
                    Expected = field.Nullable ? "null allowed" : "not null",
                    Found = actual.Nullable ? "null allowed" : "not null",
                });
            }
        }

        var mapped = expected.Fields.Select(field => field.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var field in observed.Fields.Where(field => !mapped.Contains(field.Name)))
        {
            findings.Add(new DriftFinding(DriftKind.UnexpectedField, expected.EntityType, expected.Name)
            {
                Field = field.Name,
                Found = field.StoredType,
            });
        }
    }
}
