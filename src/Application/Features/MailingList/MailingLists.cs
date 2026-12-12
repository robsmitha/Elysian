using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.MailingList
{
    /// <summary>The invitation as the site's pages get it</summary>
    public sealed record PublishedSignup(string Heading, string Text);

    public sealed record MailingListSettingsModel(bool Enabled, string Heading, string Text);

    public sealed record SubscriberModel(Guid SubscriberId, string Email, string? Name, string Status, DateTimeOffset AskedAt, DateTimeOffset? ConfirmedAt, DateTimeOffset? LeftAt);

    /// <param name="OnSite">False when the settings are saved and the site could not be updated just now, or has never been published</param>
    /// <param name="Confirmed">How many are on the list, whichever rows are returned</param>
    public sealed record MailingListModel(MailingListSettingsModel Settings, IReadOnlyList<SubscriberModel> Subscribers, int Confirmed, int Waiting, int Left, bool OnSite);

    public static class MailingLists
    {
        public const string NotFound = "This site has no mailing list to join.";
        public const string LinkGone = "This link has expired or isn't one of ours.";

        /// <summary>The key the published content carries the invitation under</summary>
        public const string ContentKey = "signup";

        /// <summary>Where the links in an email lead. The token follows the #, which never reaches a server.</summary>
        public const string PagePath = "/subscribe";

        /// <summary>The most subscribers the admin app is given at once</summary>
        public const int PageSize = 2000;

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public static async Task<MailingListSettings?> SettingsAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            await context.MailingListSettings.FirstOrDefaultAsync(cancellationToken);

        public static MailingListSettingsModel ToModel(this MailingListSettings? settings) => settings == null
            ? new(false, MailingListSettings.DefaultHeading, MailingListSettings.DefaultText)
            : new(settings.Enabled, settings.Heading, settings.Text);

        /// <summary>The invitation a site shows, or null for a site that shows none</summary>
        public static async Task<PublishedSignup?> SignupAsync(this ElysianContext context, CancellationToken cancellationToken)
        {
            var settings = await context.MailingListSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
            return settings is { Enabled: true } ? new PublishedSignup(settings.Heading, settings.Text) : null;
        }

        /// <summary>
        /// Published content with this invitation in it. With none, the key is left out, so a site that never
        /// turned its list on publishes exactly what it did before.
        /// </summary>
        public static string WithSignup(string contentJson, PublishedSignup? signup)
        {
            if (signup == null && !contentJson.Contains($"\"{ContentKey}\"", StringComparison.Ordinal))
            {
                return contentJson;
            }
            var root = JsonNode.Parse(contentJson)!.AsObject();
            root.Remove(ContentKey);
            if (signup != null)
            {
                root[ContentKey] = JsonSerializer.SerializeToNode(signup, Json);
            }
            return root.ToJsonString(SiteTemplate.JsonOptions);
        }

        public static async Task<MailingListModel> ToMailingListModelAsync(this ElysianContext context, SiteExtrasPublisher? publisher, bool? onSite, CancellationToken cancellationToken)
        {
            var settings = await context.MailingListSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
            var counts = await context.Subscribers.AsNoTracking().GroupBy(s => s.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
            var rows = await context.Subscribers.AsNoTracking()
                .OrderByDescending(s => s.ConfirmedAt ?? s.CreatedAt)
                .Take(PageSize)
                .Select(s => new SubscriberModel(s.SubscriberId, s.Email, s.Name, s.Status, s.CreatedAt, s.ConfirmedAt, s.LeftAt))
                .ToListAsync(cancellationToken);
            int Count(string status) => counts.FirstOrDefault(c => c.Key == status)?.Count ?? 0;

            return new MailingListModel(settings.ToModel(), rows, Count(SubscriberStatuses.Confirmed), Count(SubscriberStatuses.Waiting), Count(SubscriberStatuses.Left),
                onSite ?? (publisher == null || await publisher.IsCurrentAsync(cancellationToken)));
        }

        /// <summary>The subscriber a link's token names, or null</summary>
        public static async Task<Subscriber?> SubscriberByTokenAsync(this ElysianContext context, string? token, CancellationToken cancellationToken)
        {
            if (!BookingLinkTokens.IsWellFormed(token))
            {
                return null;
            }
            var hash = BookingLinkTokens.Hash(token!);
            return await context.Subscribers.FirstOrDefaultAsync(s => s.TokenHash == hash, cancellationToken);
        }

        /// <summary>
        /// The email with the button that puts someone on the list. It says who it is from and that doing
        /// nothing is fine: the address may have been typed by someone else.
        /// </summary>
        public static OutgoingEmail ConfirmEmail(string siteName, string to, string confirmLink, string? replyTo)
        {
            static string Encode(string value) => WebUtility.HtmlEncode(value);
            const string font = "font-family: Arial, sans-serif; font-size: 15px; line-height: 1.5; color: #222222;";

            var html = $"""
                <p style="{font}">Please confirm that you would like to hear from {Encode(siteName)} by email.</p>
                <p style="{font}"><a href="{Encode(confirmLink)}" style="display: inline-block; padding: 10px 18px; background: #222222; color: #ffffff; text-decoration: none; border-radius: 4px;">Yes, add me to the list</a></p>
                <p style="font-family: Arial, sans-serif; font-size: 13px; color: #555555;">If you didn't ask for this, do nothing and you won't be added. The button works for {Subscriber.DaysToConfirm} days.</p>
                """;
            var text = $"Please confirm that you would like to hear from {siteName} by email.\n\nYes, add me to the list: {confirmLink}\n\nIf you didn't ask for this, do nothing and you won't be added. The link works for {Subscriber.DaysToConfirm} days.";

            return new OutgoingEmail(to, $"Confirm your email for {siteName}", html, text, ReplyTo: replyTo);
        }
    }
}
