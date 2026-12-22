using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq.Expressions;
using eQuantic.Linq.Expressions;

namespace eQuantic.Core.Data.Query;

/// <summary>What of an entity a projection or a client-side filter reads, so a store sends those members alone.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class EntityReads
{
    /// <summary>
    ///     The entity's members the lambdas read (the first of each path: <c>Customer</c> for <c>x.Customer.Name</c>), or
    ///     <c>null</c> when one of them uses the entity whole: hands it to a method, returns it, calls one of its own.
    /// </summary>
    /// <param name="lambdas">Lambdas whose first parameter is the entity.</param>
    public static HashSet<string>? Members(params IEnumerable<LambdaExpression> lambdas)
    {
        var members = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lambda in lambdas)
        {
            if (Members(lambda.Body, lambda.Parameters[0]) is not { } read)
            {
                return null;
            }

            members.UnionWith(read);
        }

        return members;
    }

    /// <summary>The entity's members an expression reads, or <c>null</c> when it uses the entity whole.</summary>
    /// <param name="body">The expression.</param>
    /// <param name="entity">The entity's parameter.</param>
    public static HashSet<string>? Members(Expression body, ParameterExpression entity)
    {
        var reads = body.GetMemberReads(entity);
        if (reads.ReadsWhole)
        {
            return null;
        }

        var members = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var read in reads)
        {
            // An interface's member may be implemented by one of another name, which only the entity itself knows.
            if (read.Root.DeclaringType is { IsInterface: true })
            {
                return null;
            }

            members.Add(read.Root.Name);
        }

        return members;
    }
}
