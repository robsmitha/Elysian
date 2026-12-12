using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Studio;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Contracts
{
    /// <param name="SendOnBooking">A contract from this template goes to whoever books a session, signed for the photographer as <paramref name="SignAs"/></param>
    public sealed record ContractTemplateModel(Guid TemplateId, string Name, string Body, bool SendOnBooking = false, string? SignAs = null);

    public sealed record ContractSummaryModel(Guid ContractId, string Title, string Status, Guid ContactId, string ClientName, string ClientEmail,
        DateTimeOffset? SentAt, DateTimeOffset? SignedAt, DateTimeOffset ModifiedAt);

    /// <summary>What was recorded when the client signed</summary>
    /// <param name="Drawing">The signature as drawn, when one was: strokes of x, y, x, y on a 600 by 200 canvas</param>
    public sealed record ContractSignatureModel(string Name, string Email, DateTimeOffset SignedAt, string? IpAddress, string? UserAgent, string Consent, string BodyHash,
        IReadOnlyList<IReadOnlyList<int>>? Drawing = null);

    public sealed record ContractModel(Guid ContractId, string Title, string Body, string Status, Guid ContactId, string ClientName, string ClientEmail, Guid? BookingId,
        string? OwnerName, DateTimeOffset? SentAt, DateTimeOffset? ViewedAt, DateTimeOffset? SignedAt, DateTimeOffset? VoidedAt, string? BodyHash,
        ContractSignatureModel? Signature, bool CanSend);

    /// <param name="Tags">The {{tags}} a template may use; each is filled when a contract is made from it</param>
    public sealed record ContractsModel(IReadOnlyList<ContractSummaryModel> Items, IReadOnlyList<ContractTemplateModel> Templates, IReadOnlyList<string> Tags, bool CanSend);

    /// <summary>A contract as the client's page shows it. Nothing here but what the client is party to.</summary>
    public sealed record ClientContractModel(string SiteName, string Title, string Body, string Status, string ClientName, string? OwnerName,
        DateTimeOffset? SentAt, string? SignedName, DateTimeOffset? SignedAt, string Consent, IReadOnlyList<IReadOnlyList<int>>? SignedDrawing = null);

    /// <summary>
    /// A signature drawn with a finger or a mouse: strokes, each a run of x, y pairs on a canvas of
    /// <see cref="Width"/> by <see cref="Height"/>. Only whole numbers inside the canvas are ever kept.
    /// </summary>
    public static class ContractDrawings
    {
        public const int Width = 600;
        public const int Height = 200;
        public const int MaxStrokes = 100;
        public const int MaxPoints = 4000;
        public const string Unreadable = "That signature couldn't be read. Clear it and draw it again, or leave it empty.";

        /// <summary>What is wrong with a drawing as sent, or null. None at all is fine: drawing is optional.</summary>
        public static string? Problem(IReadOnlyList<IReadOnlyList<int>>? strokes)
        {
            if (strokes == null || strokes.Count == 0)
            {
                return null;
            }
            return strokes.Count > MaxStrokes || strokes.Sum(s => s?.Count ?? 0) > MaxPoints * 2
                || strokes.Any(s => s == null || s.Count < 2 || s.Count % 2 != 0 || s.Where((v, i) => v < 0 || v > (i % 2 == 0 ? Width : Height)).Any())
                ? Unreadable : null;
        }

        public static string? Pack(IReadOnlyList<IReadOnlyList<int>>? strokes) =>
            strokes == null || strokes.Count == 0 ? null : string.Join('|', strokes.Select(s => string.Join(' ', s)));

        /// <summary>The strokes of a kept drawing. Anything that isn't a number is left out, so nothing kept can become markup.</summary>
        public static IReadOnlyList<IReadOnlyList<int>>? Unpack(string? drawing) =>
            string.IsNullOrEmpty(drawing) ? null
                : [.. drawing.Split('|').Select(s => (IReadOnlyList<int>)[.. s.Split(' ').Select(v => int.TryParse(v, out var n) ? n : -1).Where(n => n >= 0)]).Where(s => s.Count >= 2)];
    }

    /// <summary>
    /// Contracts: the wording a contract starts from, what freezes when it is sent, and what is recorded when
    /// it is signed. A contract's words are plain text with a few marks (headings, lists, bold), drawn as text
    /// everywhere. No I/O except the queries at the foot.
    /// </summary>
    public static class Contracts
    {
        public const string NotFound = "That contract isn't here any more.";
        public const string TemplateNotFound = "That template isn't here any more.";
        public const string PagePath = "/client/contract";

        /// <summary>The sentence a client agrees to when they tick the box. Kept with their signature as they saw it.</summary>
        public const string Consent = "I agree to sign this contract electronically, and that my typed name is my signature.";

        public const string ClientFullName = "client_full_name";
        public const string SiteName = "site_name";
        public const string SessionName = "session_name";
        public const string SessionDate = "session_date";
        public const string Today = "today";

        public static readonly string[] Tags = [ClientFullName, SiteName, SessionName, SessionDate, Today];

        public const string SampleName = "Portrait session agreement (sample)";

        /// <summary>A starting point, said plainly to be one</summary>
        public const string SampleBody =
            "## Portrait session agreement\n\n" +
            "This agreement is between {{site_name}} (\"the photographer\") and {{client_full_name}} (\"the client\"), made on {{today}}.\n\n" +
            "## The session\n\n" +
            "The photographer will photograph the client's {{session_name}} on {{session_date}}.\n\n" +
            "## Payment\n\n" +
            "- A deposit holds the date and is not refunded if the client cancels.\n" +
            "- The balance is due before the session.\n\n" +
            "## Moving or cancelling\n\n" +
            "The client may move the session once, with at least 48 hours' notice. If the photographer has to cancel, everything paid is refunded.\n\n" +
            "## The photographs\n\n" +
            "The photographer keeps the copyright. The client may print and share the delivered photographs for personal use.\n\n" +
            "**This sample is a starting point, not legal advice. Have your own contract checked before you rely on it.**";

        public static string Hash(string body) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();

        /// <summary>Words as they are kept: one kind of line ending, nothing trailing</summary>
        public static string Clean(string? body) => (body ?? string.Empty).ReplaceLineEndings("\n").Trim();

        /// <summary>What is wrong with a contract's or a template's words, or null</summary>
        public static string? BodyProblem(string? body, bool forTemplate)
        {
            var text = Clean(body);
            if (text.Length == 0)
            {
                return "Write the contract's words.";
            }
            if (text.Length > ContractTemplate.MaxBodyLength)
            {
                return $"Keep it to {ContractTemplate.MaxBodyLength:N0} characters.";
            }
            if (text.Any(c => char.IsControl(c) && c is not ('\n' or '\t')))
            {
                return "It has characters that can't be shown.";
            }
            // A template may hold the tags a contract can fill; a contract about to go out may hold none at all
            var unknown = ClientGalleryEmails.TagsIn(text).FirstOrDefault(tag => !forTemplate || !Tags.Contains(tag));
            if (unknown != null)
            {
                return forTemplate
                    ? $"{{{{{unknown}}}}} isn't something a contract can fill in. It can use: {string.Join(", ", Tags.Select(t => $"{{{{{t}}}}}"))}."
                    : $"{{{{{unknown}}}}} is still in the words and would be sent as it is. Replace it with what it should say.";
            }
            return null;
        }

        /// <summary>A template's words with its tags filled for one client. A tag with nothing to say stays, so the owner sees it and fills it by hand.</summary>
        public static string Fill(string body, string siteName, string clientName, SessionBooking? booking, TimeZoneInfo zone, DateTimeOffset now)
        {
            var english = CultureInfo.GetCultureInfo("en-US");
            var values = new Dictionary<string, string>
            {
                [ClientFullName] = clientName,
                [SiteName] = siteName,
                [Today] = TimeZoneInfo.ConvertTime(now, zone).ToString("MMMM d, yyyy", english),
            };
            if (booking != null)
            {
                values[SessionName] = booking.SessionName;
                values[SessionDate] = TimeZoneInfo.ConvertTime(booking.Start, zone).ToString("dddd, MMMM d, yyyy", english);
            }
            // A value is one line whatever it holds, so it can never add a heading or a list to the words
            return System.Text.RegularExpressions.Regex.Replace(body, @"\{\{\s*([a-z_]+)\s*\}\}", match =>
                values.TryGetValue(match.Groups[1].Value, out var value)
                    ? new string([.. value.Select(c => char.IsControl(c) ? ' ' : c)]).Trim()
                    : match.Value);
        }

        public static ContractTemplateModel ToModel(this ContractTemplate template) =>
            new(template.TemplateId, template.Name, template.Body, template.SendOnBooking, template.SendOnBooking ? template.SignAs : null);

        public static ContractSummaryModel ToSummary(this Contract contract, StudioContact? contact) =>
            new(contract.ContractId, contract.Title, contract.Status, contract.ContactId, contract.ClientName ?? contact?.Name ?? string.Empty,
                contract.ClientEmail ?? contact?.Email ?? string.Empty, contract.SentAt, contract.SignedAt, contract.ModifiedAt);

        public static ContractSignatureModel ToModel(this ContractSignature signature) =>
            new(signature.Name, signature.Email, signature.SignedAt, signature.IpAddress, signature.UserAgent, signature.Consent, signature.BodyHash,
                ContractDrawings.Unpack(signature.Drawing));

        public static async Task<Contract> ContractAsync(this ElysianContext context, Guid contractId, CancellationToken cancellationToken) =>
            await context.Contracts.FirstOrDefaultAsync(c => c.ContractId == contractId, cancellationToken) ?? throw new Exceptions.NotFoundException(NotFound);

        public static async Task<ContractModel> ToContractModelAsync(this ElysianContext context, Contract contract, CancellationToken cancellationToken)
        {
            var contact = await context.StudioContacts.AsNoTracking().FirstOrDefaultAsync(c => c.ContactId == contract.ContactId, cancellationToken);
            var signature = contract.Status == ContractStatuses.Signed
                ? await context.ContractSignatures.AsNoTracking().FirstOrDefaultAsync(s => s.ContractId == contract.ContractId, cancellationToken)
                : null;
            return new ContractModel(contract.ContractId, contract.Title, contract.Body, contract.Status, contract.ContactId, contract.ClientName ?? contact?.Name ?? string.Empty,
                contract.ClientEmail ?? contact?.Email ?? string.Empty, contract.BookingId, contract.OwnerName, contract.SentAt, contract.ViewedAt, contract.SignedAt,
                contract.VoidedAt, contract.BodyHash, signature?.ToModel(), await context.TenantDomains.AnyAsync(d => d.Status == TenantDomainStatuses.Active, cancellationToken));
        }

        /// <summary>A new link to one thing. The token is returned once and only its hash is kept.</summary>
        public static string NewLink(this ElysianContext context, string kind, Guid refId, DateTimeOffset expiresAt)
        {
            var token = BookingLinkTokens.New();
            context.ClientLinks.Add(new ClientLink { LinkId = Guid.NewGuid(), Kind = kind, RefId = refId, TokenHash = BookingLinkTokens.Hash(token), ExpiresAt = expiresAt });
            return token;
        }

        /// <summary>What a link's token opens, when it is one of ours and hasn't expired</summary>
        public static async Task<Guid?> LinkedAsync(this ElysianContext context, string kind, string? token, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (!BookingLinkTokens.IsWellFormed(token))
            {
                return null;
            }
            var hash = BookingLinkTokens.Hash(token!);
            var link = await context.ClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.TokenHash == hash && l.Kind == kind, cancellationToken);
            return link == null || link.ExpiresAt <= now ? null : link.RefId;
        }

        public static string Record(Contract contract, ContractSignature signature) =>
            $"Signed by {signature.Name} ({signature.Email}) on {signature.SignedAt.UtcDateTime:MMMM d, yyyy 'at' HH:mm 'UTC'}.\n" +
            $"Signed for {contract.OwnerName} on {contract.SentAt!.Value.UtcDateTime:MMMM d, yyyy 'at' HH:mm 'UTC'}.\n" +
            $"Fingerprint of the words signed (SHA-256): {contract.BodyHash}";
    }
}
