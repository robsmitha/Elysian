using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Elysian.Application.Features.Samples;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Seedwork;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Elysian.Application.Features.Sandbox
{
    /// <summary>
    /// Copies a site's rows into its sandbox (<see cref="SandboxTables.Copied"/>). Everything is read as the real
    /// site and written as the sandbox, by two contexts that are each held to their own tenant by the database,
    /// so neither can touch the other's rows and nothing here ever writes to the real site.
    ///
    /// Ids are unique across every site, so each row gets a new one. Wherever an old id turns up afterwards, in
    /// a column or inside a JSON document or a file's path, the new one goes in its place.
    /// </summary>
    public partial class SandboxCopier
    {
        private readonly ElysianContext from;
        private readonly ElysianContext to;
        private readonly string fromIdentifier;
        private readonly string toIdentifier;
        private readonly Dictionary<Guid, Guid> ids = [];
        private readonly Dictionary<(Type Type, int Id), int> numbers = [];

        private SandboxCopier(ElysianContext from, ElysianContext to, string fromIdentifier, string toIdentifier)
        {
            (this.from, this.to, this.fromIdentifier, this.toIdentifier) = (from, to, fromIdentifier, toIdentifier);
            path = new Regex($"(?<![A-Za-z0-9-]){Regex.Escape(fromIdentifier)}/(?=[0-9a-fA-F]{{8}}-?[0-9a-fA-F]{{4}}-?)", RegexOptions.CultureInvariant);
        }

        private readonly Regex path;

        [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|(?<![0-9a-zA-Z])[0-9a-fA-F]{32}(?![0-9a-zA-Z])")]
        private static partial Regex Ids();

        /// <param name="merchantId">The sandbox's own merchant record, which its sessions belong to</param>
        /// <param name="version">The number its published content goes in under: higher than any it has had, because the edge never reads a number again</param>
        /// <returns>The copier, which knows what every file is now called (<see cref="Renamed"/>), and how many rows were copied</returns>
        public static async Task<(SandboxCopier Copier, int Rows)> CopyAsync(ElysianContext from, ElysianContext to, ElysianTenantInfo site, ElysianTenantInfo sandbox,
            int merchantId, int version, CancellationToken cancellationToken)
        {
            if (sandbox.SandboxOf != site.Id || from.TenantInfo?.Id != site.Id || to.TenantInfo?.Id != sandbox.Id)
            {
                throw new InvalidOperationException("A sandbox is only ever copied from the site it belongs to.");
            }

            var copier = new SandboxCopier(from, to, site.Identifier!, sandbox.Identifier!);
            return (copier, await copier.RunAsync(merchantId, version, cancellationToken));
        }

        /// <summary>What a file of the site's is called in the sandbox's folder</summary>
        public string Renamed(string name) => name.StartsWith(fromIdentifier + "/", StringComparison.Ordinal)
            ? $"{toIdentifier}/{Rewrite(name[(fromIdentifier.Length + 1)..])}"
            : throw new InvalidOperationException("Only the site's own files are copied.");

        private async Task<int> RunAsync(int merchantId, int version, CancellationToken cancellationToken)
        {
            // Everything is read, and every new id decided, before anything is written: a row can point at one
            // that is copied after it
            var tables = new List<(IEntityType Type, List<object> Rows)>();
            foreach (var clr in SandboxTables.Copied)
            {
                var type = from.Model.FindEntityType(clr) ?? throw new InvalidOperationException($"{clr.Name} isn't in the model.");
                var rows = await ReadAsync(clr, cancellationToken);
                tables.Add((type, rows));
                var key = type.FindPrimaryKey()!.Properties.Single();
                if (key.ClrType == typeof(Guid))
                {
                    foreach (var row in rows)
                    {
                        ids.Add((Guid)key.PropertyInfo!.GetValue(row)!, Guid.NewGuid());
                    }
                }
            }

            // A row that belongs to one that isn't copied (a photo not ready, a size that was deleted) goes with it
            for (var i = 0; i < tables.Count; i++)
            {
                tables[i] = (tables[i].Type, [.. tables[i].Rows.Where(r => !Stray(tables[i].Type, r))]);
            }

            var copied = 0;
            var later = new List<(object Row, IProperty Property, object Value)>();
            var written = new HashSet<Type>();
            foreach (var (type, rows) in tables)
            {
                var key = type.FindPrimaryKey()!.Properties.Single();
                var own = key.ClrType == typeof(int) && !key.IsForeignKey();
                rows.RemoveAll(r => Orphan(type, r));
                var old = own ? rows.Select(r => (int)key.PropertyInfo!.GetValue(r)!).ToList() : [];
                foreach (var row in rows)
                {
                    foreach (var property in type.GetProperties().Where(p => p.PropertyInfo != null))
                    {
                        var value = property.PropertyInfo!.GetValue(row);
                        var now = property == key && own ? 0
                            : property.Name == "TenantId" ? to.TenantInfo!.Id
                            : Mapped(type, property, value, merchantId);
                        // Points at something copied after it (a story's first photo, and a photo's story): put in at the end
                        if (now != null && property.IsNullable && property.GetContainingForeignKeys().Any(k => k.PrincipalEntityType.ClrType != type.ClrType
                            && SandboxTables.Copied.Contains(k.PrincipalEntityType.ClrType) && !written.Contains(k.PrincipalEntityType.ClrType)))
                        {
                            later.Add((row, property, now));
                            now = null;
                        }
                        if (!Equals(value, now))
                        {
                            property.PropertyInfo.SetValue(row, now);
                        }
                    }
                    Reset(row, version);
                }

                to.AddRange(rows);
                await to.SaveChangesAsync(cancellationToken);
                for (var i = 0; i < old.Count; i++)
                {
                    numbers[(type.ClrType, old[i])] = (int)key.PropertyInfo!.GetValue(rows[i])!;
                }
                written.Add(type.ClrType);
                copied += rows.Count;
            }

            foreach (var (row, property, value) in later)
            {
                property.PropertyInfo!.SetValue(row, value);
            }
            await to.SaveChangesAsync(cancellationToken);
            to.ChangeTracker.Clear();
            return copied;
        }

        private async Task<List<object>> ReadAsync(Type type, CancellationToken cancellationToken)
        {
            var read = (Task<List<object>>)typeof(SandboxCopier).GetMethod(nameof(ReadRowsAsync), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .MakeGenericMethod(type).Invoke(this, [cancellationToken])!;
            return await read;
        }

        private async Task<List<object>> ReadRowsAsync<T>(CancellationToken cancellationToken) where T : class
        {
            IEnumerable<T> rows = await from.Set<T>().AsNoTracking().ToListAsync(cancellationToken);
            rows = rows switch
            {
                // Only what visitors see now: a sandbox has no history to go back to
                IEnumerable<SiteContentVersion> versions => versions.OrderByDescending(v => v.Version).Take(1).Cast<T>(),
                IEnumerable<TenantSetting> settings => settings.Where(s => Settings.ContainsKey(s.Section)).Cast<T>(),
                // A photo still being uploaded or made ready has no files to copy yet
                IEnumerable<Photo> photos => photos.Where(p => p.Status == PhotoStatus.Ready && p.Version > 0).Cast<T>(),
                _ => rows,
            };
            // Rows are stamped as they are written, so written oldest first they stay in the order they were made
            return [.. rows.OrderBy(r => (r as AuditableEntity)?.CreatedAt ?? default)];
        }

        /// <summary>
        /// Whether a row points at something that isn't copied and can't do without it. What only one property has
        /// (a discount code, an extra) is included: with the property left out it would be every property's.
        /// </summary>
        private bool Stray(IEntityType type, object row) => type.GetProperties().Any(p => p.PropertyInfo != null && !p.IsPrimaryKey()
            && p.Name.EndsWith("Id", StringComparison.Ordinal) && p.PropertyInfo.GetValue(row) is Guid id && !ids.ContainsKey(id)
            && (!p.IsNullable || p.Name == nameof(StayCode.StayPropertyId)));

        /// <summary>The same for what is kept under a number, known only once what it points at has been written</summary>
        private bool Orphan(IEntityType type, object row) =>
            row is EmailStep { SessionProductId: { } session } ? !numbers.ContainsKey((typeof(Product), session))
            : row is ProductSession own && !numbers.ContainsKey((typeof(Product), own.ProductId));

        private object? Mapped(IEntityType type, IProperty property, object? value, int merchantId)
        {
            switch (value)
            {
                case null:
                    return null;
                case Guid id when ids.TryGetValue(id, out var now):
                    return now;
                // Points at something that isn't copied (the client a testimonial came from, a photo not ready)
                case Guid when property.IsNullable && property.Name.EndsWith("Id", StringComparison.Ordinal):
                    return null;
                case string text:
                    return Rewrite(text);
                case int number when type.ClrType == typeof(Product) && property.Name == nameof(Product.MerchantId):
                    return merchantId;
                case int number when type.ClrType == typeof(EmailStep) && property.Name == nameof(EmailStep.SessionProductId):
                    return numbers.TryGetValue((typeof(Product), number), out var session) ? session : null;
                case int number when property.GetContainingForeignKeys().Select(k => k.PrincipalEntityType.ClrType)
                        .FirstOrDefault(t => t != type.ClrType && SandboxTables.Copied.Contains(t)) is { } principal:
                    return numbers.TryGetValue((principal, number), out var copy) ? copy
                        : throw new InvalidOperationException($"{type.ClrType.Name} points at a {principal.Name} that wasn't copied.");
                default:
                    return value;
            }
        }

        /// <summary>The same text with every id of the site's replaced by its copy's, and every path in the site's folder by one in the sandbox's</summary>
        private string Rewrite(string text)
        {
            if (text.Length < 32)
            {
                return text;
            }
            if (text.Contains(fromIdentifier + "/", StringComparison.Ordinal))
            {
                text = path.Replace(text, toIdentifier + "/");
            }
            return Ids().Replace(text, match => Guid.TryParse(match.Value, out var id) && ids.TryGetValue(id, out var now)
                ? now.ToString(match.Value.Contains('-') ? "D" : "N")
                : match.Value);
        }

        /// <summary>What is true of the site and not of a fresh copy of it, and what mustn't be seen in a place anybody can book for nothing</summary>
        private void Reset(object row, int version)
        {
            switch (row)
            {
                case SiteContentVersion content:
                    content.Version = version;
                    break;
                case ShopItem item:
                    // Its page at the edge is the site's own, under the site's own id
                    item.EdgeRev = null;
                    break;
                case ShopStock stock:
                    (stock.Incoming, stock.IncomingOn, stock.LowToldAt) = (0, null, null);
                    break;
                case ShopSetting setting:
                    setting.LowStockToldOn = null;
                    break;
                case ShopDiscount discount:
                    discount.Uses = 0;
                    break;
                case TenantContactEmail email:
                    (email.PendingEmail, email.CodeHash, email.CodeExpiresAt, email.CodeSentAt, email.FailedAttempts) = (null, null, null, null, 0);
                    break;
                case TenantSetting setting:
                    setting.Json = Setting(setting.Section, setting.Json);
                    break;
                case StayProperty property:
                    Examples(property);
                    break;
            }
        }

        /// <summary>
        /// Anyone who finds a sandbox can book a stay in it with a test card, and a guest who has paid is told how
        /// to get in. So a copy never holds the real address, door code, Wi-Fi or arrival notes: each one the
        /// owner has filled in is an example instead, and the pages and emails still show where it goes.
        /// </summary>
        private static void Examples(StayProperty property)
        {
            property.FeedKey = null;
            property.StayCleanerId = null;
            property.AddressLine1 = Example(property.AddressLine1, "123 Example Street")!;
            property.AddressLine2 = null;
            property.DoorCode = Example(property.DoorCode, "0000");
            property.WifiName = Example(property.WifiName, "Example Wi-Fi");
            property.WifiPassword = Example(property.WifiPassword, "example-password");
            property.CheckInInstructions = Example(property.CheckInInstructions, "Your own check-in instructions show here on your live site.");
            property.GuideJson = null;
        }

        private static string? Example(string? value, string example) => string.IsNullOrWhiteSpace(value) ? value : example;

        /// <summary>
        /// The settings a sandbox is given, and of each one what is left out. A section that isn't here isn't
        /// copied: a section can hold an account's id or a secret's hash, and a new one is not to be trusted
        /// until somebody has looked.
        /// </summary>
        private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> Settings = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            [BookingSettings.SectionName] = [nameof(BookingSettings.PaymentsPreviewKeyHash), nameof(BookingSettings.FromEmailAddress)],
            [StaySettings.SectionName] = [],
            [SampleState.Section] = [],
            [ClientGalleryNoticeSettings.SectionName] = [],
        };

        private string Setting(string section, string json)
        {
            JsonObject? values;
            try
            {
                values = JsonNode.Parse(json) as JsonObject;
            }
            catch (JsonException)
            {
                values = null;
            }
            if (values == null)
            {
                return "{}";
            }

            foreach (var name in Settings[section])
            {
                values.Remove(name);
            }
            // Booking hours of a session's own are kept under the session's number
            if (section == BookingSettings.SectionName && values[nameof(BookingSettings.SessionHours)] is JsonObject hours)
            {
                var kept = new JsonObject();
                foreach (var (session, own) in hours.ToList())
                {
                    if (int.TryParse(session, out var number) && numbers.TryGetValue((typeof(Product), number), out var now))
                    {
                        kept[now.ToString(System.Globalization.CultureInfo.InvariantCulture)] = own?.DeepClone();
                    }
                }
                values[nameof(BookingSettings.SessionHours)] = kept;
            }
            return values.ToJsonString();
        }

        /// <summary>A context for one tenant, whatever tenant the request is in</summary>
        public static ElysianContext ContextFor(ElysianTenantInfo tenant, DbContextOptions<ElysianContext> options) => new(new OneTenant(tenant), options);

        private sealed class OneTenant(ElysianTenantInfo tenant) : IMultiTenantContextAccessor
        {
            public IMultiTenantContext MultiTenantContext { get; } = new MultiTenantContext<ElysianTenantInfo>(tenant);
        }
    }
}
