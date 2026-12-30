using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.RichText;
using Elysian.Application.Features.Studio;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Contracts
{
    /// <param name="SendOnBooking">A contract from this template goes to whoever books a session, signed for the photographer as <paramref name="SignAs"/></param>
    /// <param name="Body">The words as a document (the "contract" kind of formatted words), tags and all</param>
    /// <param name="StayPropertyId">On a stays site, the one property it is for; null for every property</param>
    public sealed record ContractTemplateModel(Guid TemplateId, string Name, JsonElement? Body, bool SendOnBooking = false, string? SignAs = null, Guid? StayPropertyId = null);

    public sealed record ContractSummaryModel(Guid ContractId, string Title, string Status, Guid ContactId, string ClientName, string ClientEmail,
        DateTimeOffset? SentAt, DateTimeOffset? SignedAt, DateTimeOffset ModifiedAt, ContractStayModel? Stay = null, bool IsTest = false);

    /// <summary>What was recorded when the client signed</summary>
    /// <param name="Drawing">The signature as drawn, when one was: strokes of x, y, x, y on a 600 by 200 canvas</param>
    public sealed record ContractSignatureModel(string Name, string Email, DateTimeOffset SignedAt, string? IpAddress, string? UserAgent, string Consent, string BodyHash,
        IReadOnlyList<IReadOnlyList<int>>? Drawing = null);

    /// <param name="Body">The words as a document, or null while there are none</param>
    public sealed record ContractModel(Guid ContractId, string Title, JsonElement? Body, string Status, Guid ContactId, string ClientName, string ClientEmail, Guid? BookingId,
        string? OwnerName, DateTimeOffset? SentAt, DateTimeOffset? ViewedAt, DateTimeOffset? SignedAt, DateTimeOffset? VoidedAt, string? BodyHash,
        ContractSignatureModel? Signature, bool CanSend, ContractStayModel? Stay = null, bool IsTest = false);

    /// <param name="Tags">The {{tags}} a template may use; each is filled when a contract is made from it</param>
    /// <param name="Properties">On a stays site, the properties a wording can be kept to; null on any other</param>
    /// <param name="HoldArrival">On a stays site, whether the email before check-in waits for the signature; null on any other</param>
    public sealed record ContractsModel(IReadOnlyList<ContractSummaryModel> Items, IReadOnlyList<ContractTemplateModel> Templates, IReadOnlyList<string> Tags, bool CanSend,
        IReadOnlyList<ContractPropertyModel>? Properties = null, bool? HoldArrival = null);

    /// <summary>A contract as the client's page shows it. Nothing here but what the client is party to.</summary>
    /// <param name="Body">The words as a document, exactly as they were sent</param>
    /// <param name="IsTest">For a test stay: the page says so, and nobody has agreed to anything</param>
    public sealed record ClientContractModel(string SiteName, string Title, JsonElement? Body, string Status, string ClientName, string? OwnerName,
        DateTimeOffset? SentAt, string? SignedName, DateTimeOffset? SignedAt, string Consent, IReadOnlyList<IReadOnlyList<int>>? SignedDrawing = null, bool IsTest = false);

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
    /// it is signed. A contract's words are a checked document (headings, lists, bold, italic, underline; no
    /// links), never HTML, kept as canonical JSON. No I/O except the queries at the foot.
    /// </summary>
    public static class Contracts
    {
        public const string NotFound = "That contract isn't here any more.";
        public const string TemplateNotFound = "That template isn't here any more.";

        /// <summary>The sentence a client agrees to when they tick the box. Kept with their signature as they saw it.</summary>
        public const string Consent = "I agree to sign this contract electronically, and that my typed name is my signature.";

        public const string ClientFullName = "client_full_name";
        public const string SiteName = "site_name";
        public const string SessionName = "session_name";
        public const string SessionDate = "session_date";
        public const string Today = "today";

        public static readonly string[] Tags = [ClientFullName, SiteName, SessionName, SessionDate, Today];

        /// <summary>The tags one kind of site's words may use: a stay's are its own</summary>
        public static string[] TagsOn(string? platform) => PlatformCatalog.Of(platform).Key == PlatformNames.Stays ? StayAgreements.Tags : Tags;

        public static RichTextOptions OptionsOn(string? platform) => PlatformCatalog.Of(platform).Key == PlatformNames.Stays ? StayAgreements.TemplateOptions : TemplateOptions;

        /// <summary>The sentence agreed to on one kind of site. What was signed keeps the one it was signed with.</summary>
        public static string ConsentOn(string? platform) => StudioPages.ContractWords(Consent, platform);

        /// <summary>The tags kept words are read with: every kind of site's. Saving is strict about which; reading is not.</summary>
        private static readonly string[] ReadTags = [.. Tags.Concat(StayAgreements.Tags).Distinct()];

        /// <summary>What a contract's words may hold: a document's formatting, no links, and the tags a contract can fill</summary>
        public static readonly RichTextOptions TemplateOptions = new(Tags, ContractTemplate.MaxBodyLength);

        public const string SampleName = "Portrait session agreement (sample)";

        /// <summary>A starting point, said plainly to be one: the sample template's words, as the document that is kept</summary>
        public static readonly string SampleBody = Sample();

        private static string Sample()
        {
            static JsonObject Words(string text, bool bold = false) => bold
                ? new JsonObject { ["type"] = "text", ["text"] = text, ["marks"] = new JsonArray(new JsonObject { ["type"] = "bold" }) }
                : new JsonObject { ["type"] = "text", ["text"] = text };
            static JsonObject Tag(string name) => new() { ["type"] = "mergeTag", ["attrs"] = new JsonObject { ["name"] = name } };
            static JsonObject Paragraph(params JsonNode[] inline) => new() { ["type"] = "paragraph", ["content"] = new JsonArray(inline) };
            static JsonObject Heading(int level, string text) =>
                new() { ["type"] = "heading", ["attrs"] = new JsonObject { ["level"] = level }, ["content"] = new JsonArray(Words(text)) };
            static JsonObject Item(string text) => new() { ["type"] = "listItem", ["content"] = new JsonArray(Paragraph(Words(text))) };

            var doc = new JsonObject
            {
                ["type"] = "doc",
                ["content"] = new JsonArray(
                    Heading(2, "Portrait session agreement"),
                    Paragraph(Words("This agreement is between "), Tag(SiteName), Words(" (\"the photographer\") and "), Tag(ClientFullName), Words(" (\"the client\"), made on "), Tag(Today), Words(".")),
                    Heading(3, "The session"),
                    Paragraph(Words("The photographer will photograph the client's "), Tag(SessionName), Words(" on "), Tag(SessionDate), Words(".")),
                    Heading(3, "Payment"),
                    new JsonObject
                    {
                        ["type"] = "bulletList",
                        ["content"] = new JsonArray(Item("A deposit holds the date and is not refunded if the client cancels."), Item("The balance is due before the session.")),
                    },
                    Heading(3, "Moving or cancelling"),
                    Paragraph(Words("The client may move the session once, with at least 48 hours' notice. If the photographer has to cancel, everything paid is refunded.")),
                    Heading(3, "The photographs"),
                    Paragraph(Words("The photographer keeps the copyright. The client may print and share the delivered photographs for personal use.")),
                    Paragraph(Words("This sample is a starting point, not legal advice. Have your own contract checked before you rely on it.", bold: true))),
            };
            // Through the check every template goes through, so what a new site starts with is what it could have saved
            var checkedDoc = RichText.RichText.Parse(JsonSerializer.Deserialize<JsonElement>(doc.ToJsonString()), RichTextPreset.Contract, TemplateOptions).Doc
                ?? throw new InvalidOperationException("The sample contract is not a document a template may hold.");
            return checkedDoc.Json;
        }

        public const string NoWords = "Write the contract's words.";

        /// <summary>
        /// The fingerprint of a contract's words: of <see cref="Contract.Body"/> exactly as it is stored when
        /// it is sent (a document's canonical JSON), which is what the client is shown.
        /// </summary>
        public static string Hash(string body) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();

        /// <summary>Stored words as a document: canonical JSON, or, from before there was an editor, plain text read as paragraphs. Null when there are none.</summary>
        public static RichDoc? BodyOf(string? stored) => RichText.RichText.Read(stored, RichTextPreset.Contract, ReadTags);

        public static string StillThere(string tag) => $"{{{{{tag}}}}} is still in the words and would be sent as it is. Replace it with what it should say.";

        /// <summary>
        /// What is wrong with stored words, or null. A template may hold the tags a contract can fill; a
        /// contract about to go out may hold none at all, as a tag or typed as words.
        /// </summary>
        /// <param name="platform">The site's platform: which tags a template of it may hold</param>
        public static string? BodyProblem(string? stored, bool forTemplate, string? platform = null)
        {
            var doc = BodyOf(stored);
            if (doc == null)
            {
                return NoWords;
            }
            // A line of the starting agreement its owner was to replace
            if (RichText.RichText.PlainText(doc).Contains(StayAgreements.Prompt.Trim('[', ']'), StringComparison.OrdinalIgnoreCase))
            {
                return StayAgreements.StillToWrite;
            }
            if (forTemplate)
            {
                return RichText.RichText.TagProblem(doc, TagsOn(platform));
            }
            return RichText.RichText.Tags(doc).Concat(RichText.RichText.TypedTags(doc)).FirstOrDefault() is { } left ? StillThere(left) : null;
        }

        /// <summary>
        /// A template's words with its tags filled for one client, as the document a contract keeps. A tag
        /// with nothing to say stays a tag, so the owner sees it and replaces it by hand.
        /// </summary>
        public static string Fill(string body, string siteName, string clientName, SessionBooking? booking, TimeZoneInfo zone, DateTimeOffset now)
        {
            if (BodyOf(body) is not { } template)
            {
                return string.Empty;
            }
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
            // A value becomes words in the line it is in, whatever it holds: it can never add a heading or a list
            return RichText.RichText.Fill(template, values.ToDictionary(v => v.Key, v => v.Value.Trim())).Json;
        }

        public static ContractTemplateModel ToModel(this ContractTemplate template) =>
            new(template.TemplateId, template.Name, RichText.RichText.ElementOf(BodyOf(template.Body)), template.SendOnBooking, template.SendOnBooking ? template.SignAs : null, template.StayPropertyId);

        public static ContractStayModel ToStay(this StayBooking booking) =>
            new(booking.StayBookingId, booking.Reference, booking.PropertyName, booking.CheckIn, booking.CheckOut, booking.GuestName);

        public static ContractSummaryModel ToSummary(this Contract contract, StudioContact? contact, StayBooking? stay = null) =>
            new(contract.ContractId, contract.Title, contract.Status, contract.ContactId, contract.ClientName ?? contact?.Name ?? string.Empty,
                contract.ClientEmail ?? contact?.Email ?? string.Empty, contract.SentAt, contract.SignedAt, contract.ModifiedAt, stay?.ToStay(), contract.IsTest);

        public static ContractSignatureModel ToModel(this ContractSignature signature) =>
            new(signature.Name, signature.Email, signature.SignedAt, signature.IpAddress, signature.UserAgent, signature.Consent, signature.BodyHash,
                ContractDrawings.Unpack(signature.Drawing));

        public static async Task<Contract> ContractAsync(this ElysianContext context, Guid contractId, CancellationToken cancellationToken) =>
            await context.Contracts.FirstOrDefaultAsync(c => c.ContractId == contractId, cancellationToken) ?? throw new Exceptions.NotFoundException(context.ContractWords(NotFound));

        public static async Task<ContractModel> ToContractModelAsync(this ElysianContext context, Contract contract, CancellationToken cancellationToken)
        {
            var contact = await context.StudioContacts.AsNoTracking().FirstOrDefaultAsync(c => c.ContactId == contract.ContactId, cancellationToken);
            var signature = contract.Status == ContractStatuses.Signed
                ? await context.ContractSignatures.AsNoTracking().FirstOrDefaultAsync(s => s.ContractId == contract.ContractId, cancellationToken)
                : null;
            var stay = contract.StayBookingId is { } stayId ? await context.StayBookings.AsNoTracking().FirstOrDefaultAsync(b => b.StayBookingId == stayId, cancellationToken) : null;
            return new ContractModel(contract.ContractId, contract.Title, RichText.RichText.ElementOf(BodyOf(contract.Body)), contract.Status, contract.ContactId, contract.ClientName ?? contact?.Name ?? string.Empty,
                contract.ClientEmail ?? contact?.Email ?? string.Empty, contract.BookingId, contract.OwnerName, contract.SentAt, contract.ViewedAt, contract.SignedAt,
                contract.VoidedAt, contract.BodyHash, signature?.ToModel(), await context.TenantDomains.AnyAsync(d => d.Status == TenantDomainStatuses.Active, cancellationToken), stay?.ToStay(), contract.IsTest);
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
