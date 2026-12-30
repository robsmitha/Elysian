using System.Net;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Studio
{
    /// <summary>An email a site always sends, for the list its owner reads</summary>
    /// <param name="When">When it goes, as a line of its own</param>
    /// <param name="Note">Its key when an owner may add a note to it (<see cref="NotedEmails"/>), or null</param>
    public sealed record AlwaysEmail(string Label, string When, string? Note = null, string? Module = null);

    /// <summary>
    /// The owner's notes on the emails a site always sends. A note is an extra: an email whose note can't be
    /// read goes without it, and one written on a site that no longer has the Clients area isn't added,
    /// since its owner couldn't change it.
    /// </summary>
    public static class EmailNotes
    {
        // Emails about money going back, a request turned down or a booking called off are listed and take no
        // note: a standing cheerful line would read badly under one
        private static readonly IReadOnlyList<AlwaysEmail> Stays =
        [
            new("Stay confirmed", "When a guest has paid, or you confirm their stay", NotedEmails.StayConfirmed),
            new("A request to book", "When a guest asks, and when you say yes or no"),
            new("The rest is due", "3 days before it is due, if it goes past its day, and when it is paid"),
            new("Cancelled, or money returned", "When a stay is cancelled, its dates are let go, or a security deposit goes back"),
        ];

        private static readonly IReadOnlyList<AlwaysEmail> Shop =
        [
            new("Order received", "When an order is paid for", NotedEmails.OrderReceived, ModuleNames.Shop),
            new("Ready, on its way, or sent", "When you mark an order ready", NotedEmails.OrderReady, ModuleNames.Shop),
            new("Appointment booked", "When an appointment is paid for", NotedEmails.AppointmentBooked, ModuleNames.Services),
            new("Appointment reminder", "24 hours before it", NotedEmails.AppointmentReminder, ModuleNames.Services),
            new("Cancelled or refunded", "When you cancel or refund an order or an appointment", Module: ModuleNames.Shop),
        ];

        /// <summary>The emails a kind of site always sends. Empty for a photographer's, whose booking emails take no notes.</summary>
        /// <param name="modules">The site's modules, or null for whatever its kind can have</param>
        public static IReadOnlyList<AlwaysEmail> For(string? platform, IReadOnlySet<string>? modules) => PlatformCatalog.Of(platform).Key switch
        {
            PlatformNames.Stays => Stays,
            PlatformNames.Shop => [.. Shop.Where(e => e.Module == null || modules == null || modules.Contains(e.Module))],
            _ => [],
        };

        public static string? Problem(string? text)
        {
            var note = Clean(text);
            return note == null ? null
                : note.Length > EmailNote.MaxTextLength ? $"Keep it to {EmailNote.MaxTextLength} characters."
                : note.Any(c => char.IsControl(c) && c != '\n') ? "The note has characters that can't be sent."
                : note.Contains("{{", StringComparison.Ordinal) ? "A note can't fill in details. The email already has their name and what they booked."
                : null;
        }

        /// <summary>A note as it is kept, or null for none</summary>
        public static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.ReplaceLineEndings("\n").Trim();

        /// <summary>
        /// The notes for one property or location, by email: its own, and the general one where it has none.
        /// Never throws: a confirmation doesn't wait on a note.
        /// </summary>
        public static async Task<IReadOnlyDictionary<string, string>> ForPlaceAsync(this ElysianContext context, Guid placeId, ILogger logger, CancellationToken cancellationToken)
        {
            try
            {
                var notes = await context.EmailNotes.AsNoTracking()
                    .Where(n => (n.PlaceId == null || n.PlaceId == placeId)
                        && context.TenantModules.Any(m => m.ModuleKey == ModuleNames.Studio && (m.Status == TenantModuleStatus.Active || m.Status == TenantModuleStatus.Trial)))
                    .Select(n => new { n.Email, n.PlaceId, n.Text })
                    .ToListAsync(cancellationToken);
                return notes.GroupBy(n => n.Email).ToDictionary(g => g.Key, g => g.OrderBy(n => n.PlaceId == null).First().Text);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "The notes for a site's emails couldn't be read; the email goes without one");
                return None;
            }
        }

        public static readonly IReadOnlyDictionary<string, string> None = new Dictionary<string, string>();

        /// <summary>A note under an email's details, headed with who it is from. Empty for none.</summary>
        public static string Html(this IReadOnlyDictionary<string, string> notes, string email, string siteName) => !notes.TryGetValue(email, out var note) ? ""
            : $"""<div style="font-family: Arial, sans-serif; font-size: 14px; margin: 16px 0; padding: 4px 14px; border-left: 3px solid #cccccc;"><p style="margin: 8px 0;"><strong>A note from {WebUtility.HtmlEncode(siteName)}</strong></p><p style="margin: 8px 0; white-space: pre-wrap;">{WebUtility.HtmlEncode(note)}</p></div>""";

        public static string Text(this IReadOnlyDictionary<string, string> notes, string email, string siteName) =>
            notes.TryGetValue(email, out var note) ? $"\n\nA note from {siteName}:\n{note}" : "";
    }
}
