using System;
using System.Collections.Concurrent;
using System.Reflection;

namespace eQuantic.Core.Data.Query;

/// <summary>Whether a member can hold null, as its declaration says.</summary>
internal static class MemberNullability
{
    private static readonly ConcurrentDictionary<PropertyInfo, bool> Cache = new();

    /// <summary>
    ///     Whether <paramref name="property" /> can hold null: a nullable value type, or a reference type its declaration
    ///     does not promise is non-null. A test needs a store's null-safe form only then, since the plain form is the one an
    ///     index serves.
    /// </summary>
    /// <param name="property">The member.</param>
    public static bool CanBeNull(PropertyInfo property) =>
        Cache.GetOrAdd(property, static member =>
        {
            var type = member.PropertyType;
            return type.IsValueType
                ? Nullable.GetUnderlyingType(type) is not null
                : new NullabilityInfoContext().Create(member).ReadState != NullabilityState.NotNull;
        });
}
