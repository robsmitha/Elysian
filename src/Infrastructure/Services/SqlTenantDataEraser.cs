using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Context;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Infrastructure.Services
{
    /// <summary>
    /// Deletes a tenant's rows with plain SQL, on the platform's connection, which is allowed across tenants.
    ///
    /// The tables are <see cref="RowLevelSecurity.ProtectedTables"/>: the list every table with a TenantId has
    /// to be on (a test fails otherwise), so a table added later is cleared here without anyone remembering to.
    /// They refer to one another, and the order that satisfies every foreign key isn't written down anywhere,
    /// so it is found: each pass deletes from every table that will let it, and a table that refuses because
    /// another still points at it waits for the next pass. A pass that removes nothing and still has tables
    /// left is a real problem, and is thrown.
    /// </summary>
    public class SqlTenantDataEraser(PlatformContext platform, ILogger<SqlTenantDataEraser> logger) : ITenantDataEraser
    {
        /// <summary>SQL Server: the DELETE conflicted with a REFERENCE constraint</summary>
        private const int ForeignKeyViolation = 547;

        /// <summary>
        /// The statements that follow the tenant's own tables, in order. The merchant record is found by the
        /// tenant's identifier, and products (a tenant table, gone by now) were what pointed at it.
        /// </summary>
        public static readonly IReadOnlyList<string> PlatformStatements =
        [
            "DELETE FROM [EdgeClient] WHERE [TenantIdentifier] = @identifier",
            "DELETE FROM [Merchant] WHERE [MerchantIdentifier] = @identifier",
            "DELETE FROM [TenantInfo] WHERE [Id] = @id AND [Identifier] = @identifier",
        ];

        public static string TenantStatement(string table) => $"DELETE FROM [{table}] WHERE [TenantId] = @id";

        public async Task<int> EraseAsync(string tenantId, string tenantIdentifier, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(tenantIdentifier))
            {
                throw new ArgumentException("A tenant's rows can only be erased by its id and identifier.");
            }

            var removed = await DeleteAsync(RowLevelSecurity.ProtectedTables, TenantStatement, tenantId, tenantIdentifier, cancellationToken);

            foreach (var statement in PlatformStatements)
            {
                removed += await platform.Database.ExecuteSqlRawAsync(statement,
                    [new SqlParameter("@id", tenantId), new SqlParameter("@identifier", tenantIdentifier)], cancellationToken);
            }

            logger.LogInformation("Erased {Rows} rows of {Tenant}", removed, tenantIdentifier);
            return removed;
        }

        /// <summary>The same as <see cref="TenantStatement"/>, and nothing at all unless the tenant is a sandbox when it runs</summary>
        public static string SandboxStatement(string table) =>
            $"{TenantStatement(table)} AND EXISTS (SELECT 1 FROM [TenantInfo] WHERE [Id] = @id AND [SandboxOf] IS NOT NULL)";

        public async Task<int> EmptySandboxAsync(string sandboxId, IReadOnlyList<string> tables, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(sandboxId) || !await platform.Tenants.AnyAsync(t => t.Id == sandboxId && t.SandboxOf != null, cancellationToken))
            {
                throw new InvalidOperationException("Only a sandbox can be emptied.");
            }
            if (tables.Except(RowLevelSecurity.ProtectedTables, StringComparer.Ordinal).FirstOrDefault() is { } unknown)
            {
                throw new ArgumentException($"{unknown} isn't a tenant's table.", nameof(tables));
            }
            return await DeleteAsync(tables, SandboxStatement, sandboxId, sandboxId, cancellationToken);
        }

        private async Task<int> DeleteAsync(IReadOnlyList<string> tables, Func<string, string> statement, string tenantId, string tenantIdentifier,
            CancellationToken cancellationToken)
        {
            var removed = 0;
            var remaining = tables.ToList();
            var loosened = false;
            while (remaining.Count > 0)
            {
                var waiting = new List<string>();
                SqlException? refusal = null;
                foreach (var table in remaining)
                {
                    try
                    {
                        removed += await platform.Database.ExecuteSqlRawAsync(statement(table), [new SqlParameter("@id", tenantId)], cancellationToken);
                    }
                    catch (SqlException ex) when (ex.Number == ForeignKeyViolation)
                    {
                        waiting.Add(table);
                        refusal = ex;
                    }
                }

                if (waiting.Count == remaining.Count)
                {
                    if (!loosened)
                    {
                        // Rows that point at each other (a story and the photo on its cover) can't go either way
                        // round until one of them lets go
                        await LetGoAsync(waiting, statement, tenantId, cancellationToken);
                        loosened = true;
                        continue;
                    }
                    throw new InvalidOperationException(
                        $"The rows of {tenantIdentifier} in {string.Join(", ", waiting)} can't be removed: something outside the tenant still refers to them.", refusal);
                }
                remaining = waiting;
            }
            return removed;
        }

        /// <summary>
        /// Clears, in the tenant's own rows that are about to be deleted, what may be empty and points from one of
        /// these tables at another. Under the same conditions as the deleting, so it reaches the same rows and no others.
        /// </summary>
        private async Task LetGoAsync(List<string> tables, Func<string, string> statement, string tenantId, CancellationToken cancellationToken)
        {
            var links = await platform.Database.SqlQueryRaw<Link>("""
                SELECT OBJECT_NAME(k.parent_object_id) AS [From], OBJECT_NAME(k.referenced_object_id) AS [To], c.name AS [Column]
                FROM sys.foreign_key_columns k
                JOIN sys.columns c ON c.object_id = k.parent_object_id AND c.column_id = k.parent_column_id
                WHERE c.is_nullable = 1 AND k.parent_object_id <> k.referenced_object_id
                """).ToListAsync(cancellationToken);
            foreach (var link in links.Where(l => tables.Contains(l.From, StringComparer.Ordinal) && tables.Contains(l.To, StringComparer.Ordinal)))
            {
                var delete = $"DELETE FROM [{link.From}]";
                var sql = statement(link.From);
                if (!sql.StartsWith(delete, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("The statement isn't one that deletes from the table.");
                }
                await platform.Database.ExecuteSqlRawAsync($"UPDATE [{link.From}] SET [{link.Column}] = NULL{sql[delete.Length..]}",
                    [new SqlParameter("@id", tenantId)], cancellationToken);
            }
        }

        private sealed class Link
        {
            public string From { get; set; } = string.Empty;
            public string To { get; set; } = string.Empty;
            public string Column { get; set; } = string.Empty;
        }
    }
}
