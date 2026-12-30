using System.Text.Json;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.RichText;
using Elysian.Application.Features.Sites;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Studio.Commands
{
    /// <param name="SessionId">The one kind of session a session step is for, or null for every kind</param>
    /// <param name="PropertyId">The one property an email about a stay is for, or null for every property</param>
    /// <param name="Message">The wording as a document (the "email" kind of formatted words, with this trigger's tags)</param>
    public sealed record EmailStepModel(Guid StepId, string Trigger, int Days, bool Enabled, string Subject, JsonElement? Message, int? SessionId = null,
        Guid? PropertyId = null);

    /// <summary>The wording a new email starts from, by what starts it. None on a photographer's site, whose new emails start empty.</summary>
    public sealed record EmailStepStartModel(string Trigger, int Days, string Subject, JsonElement? Message);

    /// <summary>A property an email about a stay can be kept to</summary>
    public sealed record EmailStepPropertyModel(Guid Id, string Name);

    /// <summary>A kind of session a step can be kept to</summary>
    public sealed record EmailStepSessionModel(int Id, string Name);

    public sealed record StudioEmailModel(Guid StudioEmailId, string Trigger, string ToName, string ToEmail, DateTimeOffset DueAt, string Status, string? Note,
        string? Subject, DateTimeOffset? SentAt);

    /// <param name="Waiting">Emails written and not yet due, soonest first</param>
    /// <param name="Recent">What was sent or let go lately, newest first</param>
    /// <param name="TimeZone">The zone the sending hours are kept in</param>
    /// <param name="TestTo">Where "Send me a test" goes, or null when the site has no address for its owner</param>
    public sealed record EmailStepsModel(IReadOnlyList<EmailStepModel> Steps, IReadOnlyList<EmailTriggerInfo> Triggers, IReadOnlyList<StudioEmailModel> Waiting,
        IReadOnlyList<StudioEmailModel> Recent, string TimeZone, string? TestTo, IReadOnlyList<EmailStepSessionModel>? Sessions = null,
        IReadOnlyList<EmailStepPropertyModel>? Properties = null, IReadOnlyList<EmailStepStartModel>? Starts = null);

    public static class EmailStepReads
    {
        public const string NotFound = "That email isn't here any more.";

        public const string NotOffered = "This site can't send that email.";

        public static EmailStepModel ToModel(this EmailStep step) => new(step.StepId, step.Trigger, step.Days, step.Enabled, step.Subject, RichText.RichText.ElementOf(StudioEmails.MessageOf(step)), step.SessionProductId,
            step.StayPropertyId);

        /// <summary>A starting email as a step, off</summary>
        public static EmailStep ToStep(this EmailStart start, string platform) => new()
        {
            StepId = Guid.NewGuid(), Trigger = start.Trigger, Days = start.Days, Subject = start.Subject,
            Message = StudioEmails.DefaultMessage(start.Trigger, start.Message, platform), Enabled = false,
        };

        public static StudioEmailModel ToModel(this StudioEmail row) =>
            new(row.StudioEmailId, row.Trigger, row.ToName, row.ToEmail, row.DueAt, row.Status, row.Note, row.Subject, row.SentAt);

        public static async Task<EmailStepsModel> ToEmailStepsModelAsync(this ElysianContext context, ResendSettings resend, StudioEmailSite site, CancellationToken cancellationToken)
        {
            var triggers = await site.TriggersAsync(cancellationToken);
            var zone = await site.ZoneAsync(cancellationToken);
            // An email about something the site no longer sells is kept and not listed: it sends nothing
            var steps = (await context.EmailSteps.AsNoTracking().ToListAsync(cancellationToken)).Where(s => triggers.Any(t => t.Key == s.Trigger)).ToList();
            var order = triggers.Select((t, i) => (t.Key, i)).ToDictionary(t => t.Key, t => t.i);
            var waiting = await context.StudioEmails.AsNoTracking().Where(e => e.Status == StudioEmailStatuses.Pending).OrderBy(e => e.DueAt).Take(50).ToListAsync(cancellationToken);
            var recent = await context.StudioEmails.AsNoTracking().Where(e => e.Status != StudioEmailStatuses.Pending).OrderByDescending(e => e.ModifiedAt).Take(50).ToListAsync(cancellationToken);
            return new EmailStepsModel(
                [.. steps.OrderBy(s => order.GetValueOrDefault(s.Trigger, 99)).ThenByDescending(s => s.Trigger is EmailTriggers.SessionBefore or EmailTriggers.StayBefore or EmailTriggers.StayCheckout or EmailTriggers.AppointmentBefore ? s.Days : -s.Days).ThenBy(s => s.CreatedAt).Select(s => s.ToModel())],
                triggers, [.. waiting.Select(e => e.ToModel())], [.. recent.Select(e => e.ToModel())], zone.Id,
                await context.OwnerAddressAsync(resend, cancellationToken),
                [.. (await context.ProductSessions.AsNoTracking().Where(s => !s.IsSample).OrderBy(s => s.SortOrder).Select(s => new { s.ProductId, s.Product.Name }).ToListAsync(cancellationToken))
                    .Select(s => new EmailStepSessionModel(s.ProductId, s.Name))],
                site.Platform != PlatformNames.Stays ? null
                    : await context.StayProperties.AsNoTracking().OrderBy(p => p.SortOrder).ThenBy(p => p.CreatedAt).Select(p => new EmailStepPropertyModel(p.StayPropertyId, p.Name)).ToListAsync(cancellationToken),
                site.IsPhotographer ? null
                    : [.. StudioEmails.DefaultsFor(site.Platform).Where(d => triggers.Any(t => t.Key == d.Trigger)).Select(d => d.ToStep(site.Platform))
                        .Select(s => new EmailStepStartModel(s.Trigger, s.Days, s.Subject, RichText.RichText.ElementOf(StudioEmails.MessageOf(s))))]);
        }
    }

    /// <summary>
    /// A site's automatic emails. The first look gives the site its starting steps: sensible wording, every
    /// one off, so nothing is sent until its owner turns one on.
    /// </summary>
    [Authorize(Policy = PolicyNames.ClientRead)]
    public record GetEmailStepsQuery : IRequest<EmailStepsModel>;

    public class GetEmailStepsQueryHandler(ElysianContext context, ITenantSettings<ResendSettings> resendSettings, ITenantSettings<BookingSettings>? bookingSettings = null,
        StudioEmailSite? emailSite = null) : IRequestHandler<GetEmailStepsQuery, EmailStepsModel>
    {
        private readonly StudioEmailSite site = emailSite ?? new StudioEmailSite(context, bookingSettings: bookingSettings);

        public async Task<EmailStepsModel> Handle(GetEmailStepsQuery request, CancellationToken cancellationToken)
        {
            if (!await context.EmailSteps.AnyAsync(cancellationToken))
            {
                await StartAsync([], cancellationToken);
                await context.SaveChangesAsync(cancellationToken);
            }
            else if (!site.IsPhotographer)
            {
                await ChangeOverAsync(cancellationToken);
            }
            return await context.ToEmailStepsModelAsync(resendSettings.Value, site, cancellationToken);
        }

        /// <summary>Adds the site's starting emails, but for what it already has one for</summary>
        private async Task StartAsync(IReadOnlyCollection<string> has, CancellationToken cancellationToken)
        {
            var offered = await site.TriggersAsync(cancellationToken);
            context.EmailSteps.AddRange(StudioEmails.DefaultsFor(site.Platform)
                .Where(d => offered.Any(t => t.Key == d.Trigger) && !has.Contains(d.Trigger))
                .Select(d => d.ToStep(site.Platform)));
        }

        /// <summary>
        /// A stay's or a shop's site that opened this page while every site had a photographer's emails: those
        /// about sessions, contracts, invoices and galleries go, none of which could ever have sent, and its
        /// own are added. Afterwards there is nothing left to change, so it happens once.
        /// </summary>
        private async Task ChangeOverAsync(CancellationToken cancellationToken)
        {
            var steps = await context.EmailSteps.ToListAsync(cancellationToken);
            var known = StudioEmails.TriggersFor(site.Platform).Select(t => t.Key).ToHashSet();
            var others = steps.Where(s => !known.Contains(s.Trigger)).ToList();
            var kept = steps.Except(others).ToList();
            var changed = others.Count > 0;

            // The reply to a message is on every kind of site. Its wording names a client: the same detail, by this site's name for it.
            foreach (var step in kept)
            {
                foreach (var (from, to) in StudioEmails.NameTagsFor(site.Platform))
                {
                    if (step.Subject.Contains(from, StringComparison.Ordinal) || step.Message.Contains(from, StringComparison.Ordinal))
                    {
                        step.Subject = step.Subject.Replace(from, to, StringComparison.Ordinal) is { Length: <= EmailStep.MaxSubjectLength } subject ? subject : step.Subject;
                        step.Message = step.Message.Replace(from, to, StringComparison.Ordinal);
                        changed = true;
                    }
                }
            }
            if (others.Count > 0)
            {
                context.EmailSteps.RemoveRange(others);
                await StartAsync([.. kept.Select(s => s.Trigger)], cancellationToken);
            }
            if (changed)
            {
                await context.SaveChangesAsync(cancellationToken);
            }
        }
    }

    /// <summary>Adds a step, or changes one. Turning one on starts it for what happens from now.</summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    /// <param name="Message">The wording as a document; words sent as a string are read as paragraphs</param>
    public record SaveEmailStepCommand(Guid? StepId, string? Trigger, int Days, bool Enabled, string? Subject, JsonElement? Message, int? SessionId = null, Guid? PropertyId = null)
        : IRequest<EmailStepsModel>;

    public class SaveEmailStepCommandValidator : AbstractValidator<SaveEmailStepCommand>
    {
        public SaveEmailStepCommandValidator(IMultiTenantContextAccessor<ElysianTenantInfo>? multiTenantContextAccessor = null) => RuleFor(v => v).Custom((step, validation) =>
        {
            var platform = multiTenantContextAccessor?.MultiTenantContext?.TenantInfo?.Platform;
            foreach (var (field, problem) in StudioEmails.Problems(step.Trigger, step.Days, step.Subject, step.Message, platform, step.Enabled))
            {
                validation.AddFailure(field, problem);
            }
        });
    }

    public class SaveEmailStepCommandHandler(ElysianContext context, ITenantSettings<ResendSettings> resendSettings, TimeProvider timeProvider,
        ITenantSettings<BookingSettings>? bookingSettings = null, StudioEmailSite? emailSite = null) : IRequestHandler<SaveEmailStepCommand, EmailStepsModel>
    {
        private readonly StudioEmailSite site = emailSite ?? new StudioEmailSite(context, bookingSettings: bookingSettings);

        public const string NoSuchProperty = "That property isn't on your site any more. Choose another, or every property.";
        public const string TooMany = "A site can have up to 20 automatic emails. Delete one you don't use first.";

        public async Task<EmailStepsModel> Handle(SaveEmailStepCommand request, CancellationToken cancellationToken)
        {
            var trigger = (await site.TriggersAsync(cancellationToken)).FirstOrDefault(t => t.Key == request.Trigger) ?? throw new ConflictException(EmailStepReads.NotOffered);
            // Refused and never widened: an email written for one property must not go to guests of every other
            var property = EmailTriggers.Stays.Contains(trigger.Key) ? request.PropertyId : null;
            if (property != null && !await context.StayProperties.AnyAsync(p => p.StayPropertyId == property, cancellationToken))
            {
                throw new ConflictException(NoSuchProperty);
            }

            EmailStep step;
            if (request.StepId is { } id)
            {
                step = await context.EmailSteps.FirstOrDefaultAsync(s => s.StepId == id, cancellationToken) ?? throw new NotFoundException(EmailStepReads.NotFound);
            }
            else
            {
                if (await context.EmailSteps.CountAsync(cancellationToken) >= EmailStep.MaxSteps)
                {
                    throw new ConflictException(TooMany);
                }
                step = new EmailStep { StepId = Guid.NewGuid() };
                context.EmailSteps.Add(step);
            }

            // Turned on, or pointed at something else: it starts from now, never from the past
            if (request.Enabled && (!step.Enabled || step.Trigger != request.Trigger))
            {
                step.EnabledAt = timeProvider.GetUtcNow();
            }
            step.Trigger = request.Trigger!;
            step.Days = trigger.UsesDays ? request.Days : 0;
            step.StayPropertyId = property;
            // Only a session step is about a kind of session, and only one the site has
            step.SessionProductId = request.Trigger is EmailTriggers.SessionBefore or EmailTriggers.SessionAfter && request.SessionId is { } session
                && await context.ProductSessions.AnyAsync(s => s.ProductId == session, cancellationToken) ? session : null;
            step.Enabled = request.Enabled;
            step.Subject = request.Subject!.Trim();
            step.Message = RichText.RichText.ParseTagged(request.Message, RichTextPreset.Email, StudioEmails.MessageOptions(trigger)).Doc?.Json
                ?? throw new ConflictException("Write a message.");
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToEmailStepsModelAsync(resendSettings.Value, site, cancellationToken);
        }
    }

    /// <summary>Deletes a step. Emails of it that were waiting are let go; what was sent stays in the list.</summary>
    [Authorize(Policy = PolicyNames.ClientDelete)]
    public record DeleteEmailStepCommand(Guid StepId) : IRequest<EmailStepsModel>;

    public class DeleteEmailStepCommandHandler(ElysianContext context, ITenantSettings<ResendSettings> resendSettings, ITenantSettings<BookingSettings>? bookingSettings = null,
        StudioEmailSite? emailSite = null) : IRequestHandler<DeleteEmailStepCommand, EmailStepsModel>
    {
        public async Task<EmailStepsModel> Handle(DeleteEmailStepCommand request, CancellationToken cancellationToken)
        {
            var step = await context.EmailSteps.FirstOrDefaultAsync(s => s.StepId == request.StepId, cancellationToken) ?? throw new NotFoundException(EmailStepReads.NotFound);
            foreach (var row in await context.StudioEmails.Where(e => e.StepId == step.StepId && e.Status == StudioEmailStatuses.Pending).ToListAsync(cancellationToken))
            {
                row.Status = StudioEmailStatuses.Skipped;
                row.Note = StudioEmailSweep.StepOff;
            }
            context.EmailSteps.Remove(step);
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToEmailStepsModelAsync(resendSettings.Value, emailSite ?? new StudioEmailSite(context, bookingSettings: bookingSettings), cancellationToken);
        }
    }

    /// <summary>
    /// Sends the wording on the screen to the site's owner, with made-up values in its tags. Never to a
    /// client: the address is the owner's own, read here and not taken from the request.
    /// </summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record SendTestEmailStepCommand(string? Trigger, int Days, string? Subject, JsonElement? Message) : IRequest<bool>;

    public class SendTestEmailStepCommandValidator : AbstractValidator<SendTestEmailStepCommand>
    {
        public SendTestEmailStepCommandValidator(IMultiTenantContextAccessor<ElysianTenantInfo>? multiTenantContextAccessor = null) => RuleFor(v => v).Custom((step, validation) =>
        {
            var platform = multiTenantContextAccessor?.MultiTenantContext?.TenantInfo?.Platform;
            foreach (var (field, problem) in StudioEmails.Problems(step.Trigger, step.Days, step.Subject, step.Message, platform))
            {
                validation.AddFailure(field, problem);
            }
        });
    }

    public class SendTestEmailStepCommandHandler(ElysianContext context, IEmailService emailService, ITenantSettings<ResendSettings> resendSettings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider, ITenantSettings<BookingSettings>? bookingSettings = null,
        StudioEmailSite? emailSite = null) : IRequestHandler<SendTestEmailStepCommand, bool>
    {
        public const string NoAddress = "There is no email address for you to send a test to. Add one under Settings.";

        public async Task<bool> Handle(SendTestEmailStepCommand request, CancellationToken cancellationToken)
        {
            var to = await context.OwnerAddressAsync(resendSettings.Value, cancellationToken) ?? throw new ConflictException(NoAddress);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!;
            var siteName = string.IsNullOrWhiteSpace(tenant.Name) ? tenant.Identifier! : tenant.Name.Trim();
            var site = emailSite ?? new StudioEmailSite(context, bookingSettings: bookingSettings);
            var info = (await site.TriggersAsync(cancellationToken)).FirstOrDefault(t => t.Key == request.Trigger) ?? throw new ConflictException(EmailStepReads.NotOffered);
            var values = StudioEmails.SampleValues(siteName, await site.ZoneAsync(cancellationToken), timeProvider.GetUtcNow());
            if (site.Platform == PlatformNames.Stays)
            {
                values[StudioEmails.DocumentName] = "Rental agreement";
            }
            var button = info.Tags.Contains(StudioEmails.DocumentName) ? new EmailButton("Open it", await context.PrimaryUrlOrSampleAsync(cancellationToken)) : null;

            var message = RichText.RichText.ParseTagged(request.Message, RichTextPreset.Email, StudioEmails.MessageOptions(info)).Doc;
            await emailService.SendAsync(StudioEmails.Build(to, $"[Test] {ClientGalleryEmails.FillSubject(request.Subject!.Trim(), values)}",
                message, values, button, null,
                "This is a test of one of your automatic emails, sent only to you. The names and dates in it are made up."), cancellationToken);
            return true;
        }
    }

    /// <summary>The quarter-hourly job: writes the emails that have become due to exist, then sends the ones whose time has come</summary>
    public record RunStudioSweepCommand : IRequest<string>;

    public class RunStudioSweepCommandHandler(StudioEmailSweep sweep, ElysianContext context, TimeProvider timeProvider, ISender? sender = null) : IRequestHandler<RunStudioSweepCommand, string>
    {
        public async Task<string> Handle(RunStudioSweepCommand request, CancellationToken cancellationToken)
        {
            // Links that stopped working a day or more ago open nothing and are cleared away
            var stale = timeProvider.GetUtcNow().AddDays(-1);
            context.ClientLinks.RemoveRange(await context.ClientLinks.Where(l => l.ExpiresAt < stale).Take(500).ToListAsync(cancellationToken));
            await context.SaveChangesAsync(cancellationToken);

            // In case Stripe never said a client paid, or closed, a page to pay an invoice on. Asked before
            // the emails are planned, so a payment made online is never reminded about.
            var invoices = string.Empty;
            if (sender != null && await context.InvoiceCheckouts.AnyAsync(c => c.Status == InvoiceCheckoutStatuses.Open, cancellationToken))
            {
                try
                {
                    invoices = $"; {await sender.Send(new Invoices.SettleInvoicePaymentsCommand(), cancellationToken)}";
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    invoices = "; invoices couldn't be settled";
                }
            }

            // The contract that goes with a booking, for sessions booked since the last run
            var contracts = string.Empty;
            if (sender != null && await context.ContractTemplates.AnyAsync(t => t.SendOnBooking, cancellationToken))
            {
                try
                {
                    contracts = $"; {await sender.Send(new Contracts.SendBookingContractsCommand(), cancellationToken)}";
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    contracts = "; booking contracts couldn't be sent";
                }
            }

            var planned = await sweep.PlanAsync(cancellationToken);
            return $"planned {planned}; {await sweep.SendDueAsync(cancellationToken)}{invoices}{contracts}";
        }
    }
}
