using System.Data.Common;

namespace eQuantic.Core.Data.Relational;

/// <summary>How a transaction of the library's own ends.</summary>
internal static class RelationalTransactions
{
    /// <summary>
    ///     Disposes a transaction, which rolls back one that was not committed. When its connection was lost the server already
    ///     ended it and the driver may say so by throwing, which would hide the failure that says what happened.
    /// </summary>
    /// <param name="transaction">The transaction, or <c>null</c> when the work ran in none.</param>
    public static async ValueTask EndAsync(this DbTransaction? transaction)
    {
        if (transaction is null)
        {
            return;
        }

        try
        {
            await transaction.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Nothing is left to roll back.
        }
    }
}
