using System.Text;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.Studio.Models;
using Elysian.Application.Features.Studio.Queries;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Studio.Commands
{
    /// <summary>A file for the browser to save: its name and its text</summary>
    public sealed record StudioContactsFileModel(string FileName, string Text);

    public static class StudioContactFiles
    {
        public const int MostExported = 20000;
        public const int MostImported = 1000;
        public static readonly string[] Columns = ["Name", "Email", "Phone", "Status", "Tags", "Notes", "Source", "Last heard from", "Added"];

        /// <summary>
        /// One cell. Quoted when it holds a comma, a quote or a line break; a cell a spreadsheet would run
        /// as a formula (it starts with = + - or @) is given a leading apostrophe, so what a stranger typed
        /// into a contact form is only ever text.
        /// </summary>
        public static string Cell(string? value)
        {
            var text = value ?? string.Empty;
            if (text.Length > 0 && "=+-@\t\r".Contains(text[0]))
            {
                text = "'" + text;
            }
            return text.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{text.Replace("\"", "\"\"")}\"" : text;
        }

        public static string Csv(IEnumerable<StudioContact> contacts)
        {
            var text = new StringBuilder();
            text.Append(string.Join(',', Columns)).Append("\r\n");
            foreach (var c in contacts)
            {
                text.Append(string.Join(',', new[]
                {
                    Cell(c.Name), Cell(c.Email), Cell(c.Phone), Cell(c.Status), Cell(string.Join("; ", StudioContacts.SplitTags(c.Tags))), Cell(c.Notes), Cell(c.Source),
                    Cell(c.LastHeardAt?.UtcDateTime.ToString("yyyy-MM-dd")), Cell(c.CreatedAt.UtcDateTime.ToString("yyyy-MM-dd")),
                })).Append("\r\n");
            }
            return text.ToString();
        }
    }

    /// <summary>Every contact of the site as a CSV file, by name</summary>
    [Authorize(Policy = PolicyNames.ClientRead)]
    public record GetStudioContactsFileQuery : IRequest<StudioContactsFileModel>;

    public class GetStudioContactsFileQueryHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<GetStudioContactsFileQuery, StudioContactsFileModel>
    {
        public async Task<StudioContactsFileModel> Handle(GetStudioContactsFileQuery request, CancellationToken cancellationToken)
        {
            var contacts = await context.StudioContacts.AsNoTracking().OrderBy(c => c.Name).ThenBy(c => c.Email).Take(StudioContactFiles.MostExported).ToListAsync(cancellationToken);
            return new StudioContactsFileModel($"contacts-{timeProvider.GetUtcNow():yyyy-MM-dd}.csv", StudioContactFiles.Csv(contacts));
        }
    }

    public sealed record StudioContactImportRow(string? Name, string? Email, string? Phone = null, IReadOnlyList<string>? Tags = null);

    /// <param name="Added">New contacts made</param>
    /// <param name="Known">Rows whose address the site already had, or that repeated an earlier row; left as they were</param>
    /// <param name="Skipped">Rows that could not be used, each with its row number (from 1) and why</param>
    public sealed record StudioContactImportModel(int Added, int Known, IReadOnlyList<StudioContactImportSkip> Skipped);

    public sealed record StudioContactImportSkip(int Row, string Why);

    /// <summary>
    /// Adds people from a list the admin app read out of a file. A row whose address the site already has
    /// is left exactly as it is: an import never changes or overwrites a contact. A row that can't be used
    /// is passed over and reported, and the rest still go in.
    /// </summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record ImportStudioContactsCommand(IReadOnlyList<StudioContactImportRow>? Rows) : IRequest<StudioContactImportModel>
    {
        // Keeps people's details out of request logging
        public override string ToString() => nameof(ImportStudioContactsCommand);
    }

    public class ImportStudioContactsCommandValidator : AbstractValidator<ImportStudioContactsCommand>
    {
        public ImportStudioContactsCommandValidator()
        {
            RuleFor(v => v.Rows)
                .NotEmpty().WithMessage("That file has no rows to add.")
                .Must(rows => rows == null || rows.Count <= StudioContactFiles.MostImported)
                    .WithMessage($"A file can add up to {StudioContactFiles.MostImported:N0} people at a time. Split it and add each part.");
        }
    }

    public class ImportStudioContactsCommandHandler(ElysianContext context) : IRequestHandler<ImportStudioContactsCommand, StudioContactImportModel>
    {
        public async Task<StudioContactImportModel> Handle(ImportStudioContactsCommand request, CancellationToken cancellationToken)
        {
            var known = (await context.StudioContacts.AsNoTracking().Select(c => c.Email).ToListAsync(cancellationToken)).ToHashSet();
            var skipped = new List<StudioContactImportSkip>();
            var (added, already) = (0, 0);
            for (var i = 0; i < request.Rows!.Count; i++)
            {
                var row = request.Rows[i];
                var email = StudioContacts.NormalizeEmail(row?.Email);
                var name = row?.Name?.Trim() ?? string.Empty;
                if (!ClientGalleryEmailAddresses.IsValid(email))
                {
                    skipped.Add(new(i + 1, string.IsNullOrEmpty(email) ? "No email address." : "The email address isn't valid."));
                    continue;
                }
                if (!known.Add(email))
                {
                    already++;
                    continue;
                }
                // A file with only addresses still makes contacts: the part before the @ stands in for a name
                if (name.Length == 0)
                {
                    name = email[..email.IndexOf('@')];
                }
                var tags = (row!.Tags ?? []).Select(t => (t ?? string.Empty).Trim()).Where(t => t.Length is > 0 and <= StudioContacts.MaxTagLength).Take(StudioContacts.MaxTags);
                context.StudioContacts.Add(new StudioContact
                {
                    ContactId = Guid.NewGuid(),
                    Name = name.Length > StudioContact.MaxNameLength ? name[..StudioContact.MaxNameLength] : name,
                    Email = email,
                    Phone = StudioContacts.CleanPhone(row.Phone) is { Length: <= 30 } phone ? phone : null,
                    Status = StudioContactStatuses.Lead,
                    Tags = StudioContacts.JoinTags(tags),
                    Source = StudioContactSources.Import,
                });
                added++;
            }
            await context.SaveChangesAsync(cancellationToken);
            return new StudioContactImportModel(added, already, skipped);
        }
    }

    /// <summary>
    /// Makes two records of one person into one. Everything filed under the other record (messages,
    /// contracts, invoices, testimonials, automatic emails) moves to the one kept; the kept record takes
    /// the other's phone, tags and notes where it has none or as well as its own, and the other is removed.
    /// Bookings and galleries are found by address, so those made with the other address are no longer
    /// listed on the record: the kept address is the one the person is known by from now on.
    /// </summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record MergeStudioContactsCommand(Guid KeepId, Guid OtherId) : IRequest<StudioContactModel>;

    public class MergeStudioContactsCommandHandler(ElysianContext context) : IRequestHandler<MergeStudioContactsCommand, StudioContactModel>
    {
        public const string Same = "Choose two different contacts.";

        public async Task<StudioContactModel> Handle(MergeStudioContactsCommand request, CancellationToken cancellationToken)
        {
            if (request.KeepId == request.OtherId)
            {
                throw new ConflictException(Same);
            }
            var keep = await context.StudioContacts.FirstOrDefaultAsync(c => c.ContactId == request.KeepId, cancellationToken) ?? throw new NotFoundException(StudioContactReads.NotFound);
            var other = await context.StudioContacts.FirstOrDefaultAsync(c => c.ContactId == request.OtherId, cancellationToken) ?? throw new NotFoundException(StudioContactReads.NotFound);

            foreach (var inquiry in await context.StudioInquiries.Where(i => i.ContactId == other.ContactId).ToListAsync(cancellationToken)) inquiry.ContactId = keep.ContactId;
            foreach (var contract in await context.Contracts.Where(c => c.ContactId == other.ContactId).ToListAsync(cancellationToken)) contract.ContactId = keep.ContactId;
            foreach (var invoice in await context.Invoices.Where(i => i.ContactId == other.ContactId).ToListAsync(cancellationToken)) invoice.ContactId = keep.ContactId;
            foreach (var email in await context.StudioEmails.Where(e => e.ContactId == other.ContactId).ToListAsync(cancellationToken)) email.ContactId = keep.ContactId;
            foreach (var testimonial in await context.Testimonials.Where(t => t.ContactId == other.ContactId).ToListAsync(cancellationToken)) testimonial.ContactId = keep.ContactId;
            foreach (var asked in await context.TestimonialRequests.Where(t => t.ContactId == other.ContactId).ToListAsync(cancellationToken)) asked.ContactId = keep.ContactId;
            // A link to the other record's own page opens nothing once the record is gone
            context.ClientLinks.RemoveRange(await context.ClientLinks.Where(l => l.Kind == ClientLinkKinds.Portal && l.RefId == other.ContactId).ToListAsync(cancellationToken));

            keep.Phone ??= other.Phone;
            keep.Tags = StudioContacts.JoinTags(StudioContacts.SplitTags(keep.Tags).Concat(StudioContacts.SplitTags(other.Tags))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(StudioContacts.MaxTags));
            if (!string.IsNullOrWhiteSpace(other.Notes))
            {
                var notes = string.IsNullOrWhiteSpace(keep.Notes) ? other.Notes.Trim() : $"{keep.Notes.Trim()}\n\n{other.Notes.Trim()}";
                keep.Notes = notes.Length > StudioContact.MaxNotesLength ? notes[..StudioContact.MaxNotesLength] : notes;
            }
            if (other.Status == StudioContactStatuses.Client || keep.Status == StudioContactStatuses.Archived)
            {
                keep.Status = other.Status == StudioContactStatuses.Archived ? keep.Status : other.Status;
            }
            if (other.LastHeardAt > (keep.LastHeardAt ?? DateTimeOffset.MinValue))
            {
                keep.LastHeardAt = other.LastHeardAt;
            }
            context.StudioContacts.Remove(other);
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToContactModelAsync(keep, cancellationToken);
        }
    }
}
