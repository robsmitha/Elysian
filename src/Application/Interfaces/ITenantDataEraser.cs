namespace Elysian.Application.Interfaces
{
    /// <summary>
    /// Removes a tenant's rows from the database for good: every table that carries a TenantId, the tenant's
    /// merchant record, any edge client made for it alone, and last the tenant itself. Not a soft delete.
    /// Safe to run again after a failure: what is already gone stays gone and the rest is removed.
    /// </summary>
    public interface ITenantDataEraser
    {
        /// <returns>How many rows were removed</returns>
        Task<int> EraseAsync(string tenantId, string tenantIdentifier, CancellationToken cancellationToken = default);

        /// <summary>
        /// Empties the given tables of a site's sandbox, for starting it over. Each statement asks the database
        /// itself whether the tenant is a sandbox, so a real site's rows can't be removed this way whatever is passed.
        /// </summary>
        /// <returns>How many rows were removed</returns>
        Task<int> EmptySandboxAsync(string sandboxId, IReadOnlyList<string> tables, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
