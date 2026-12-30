using System.Text.Json;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.RichText;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Stays;
using Elysian.Application.Features.Studio;
using Elysian.Application.Features.Testimonials;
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
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Contracts
{
    internal static class ContractParts
    {
        public static string SiteName(this IMultiTenantContextAccessor<ElysianTenantInfo> accessor)
        {
            var tenant = accessor.MultiTenantContext.TenantInfo!;
            return string.IsNullOrWhiteSpace(tenant.Name) ? tenant.Identifier! : tenant.Name.Trim();
        }

        public static string? Line(string? value) => string.IsNullOrWhiteSpace(value) ? null : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        /// <summary>The kind of site a check is run for. A check made with no site (a test) is a photographer's.</summary>
        public static string? Platform(this IMultiTenantContextAccessor<ElysianTenantInfo>? accessor) => accessor?.MultiTenantContext?.TenantInfo?.Platform;

        /// <param name="holdArrival">A stays site's switch, as its settings have it now</param>
        public static async Task<ContractsModel> ToContractsModelAsync(this ElysianContext context, CancellationToken cancellationToken, bool? holdArrival = null)
        {
            var platform = context.PlatformKey();
            var isStays = platform == PlatformNames.Stays;
            var contracts = await context.Contracts.AsNoTracking().OrderByDescending(c => c.ModifiedAt).Take(500).ToListAsync(cancellationToken);
            var contactIds = contracts.Select(c => c.ContactId).Distinct().ToList();
            var contacts = await context.StudioContacts.AsNoTracking().Where(c => contactIds.Contains(c.ContactId)).ToDictionaryAsync(c => c.ContactId, cancellationToken);
            var templates = await context.ContractTemplates.AsNoTracking().OrderBy(t => t.Name).ToListAsync(cancellationToken);
            var stayIds = contracts.Where(c => c.StayBookingId != null).Select(c => c.StayBookingId!.Value).ToList();
            var stays = stayIds.Count == 0 ? []
                : await context.StayBookings.AsNoTracking().Where(b => stayIds.Contains(b.StayBookingId)).ToDictionaryAsync(b => b.StayBookingId, cancellationToken);
            return new ContractsModel([.. contracts.Select(c => c.ToSummary(contacts.GetValueOrDefault(c.ContactId), c.StayBookingId is { } id ? stays.GetValueOrDefault(id) : null))],
                [.. templates.Select(t => t.ToModel())], Contracts.TagsOn(platform),
                await context.TenantDomains.AnyAsync(d => d.Status == TenantDomainStatuses.Active, cancellationToken),
                !isStays ? null : await context.StayProperties.AsNoTracking().Where(p => !p.GalleryOnly).OrderBy(p => p.SortOrder).ThenBy(p => p.CreatedAt)
                    .Select(p => new ContractPropertyModel(p.StayPropertyId, p.Name)).ToListAsync(cancellationToken),
                isStays ? holdArrival ?? false : null);
        }

        /// <summary>
        /// Puts the wordings a guest reads before booking on the site as they now are. Only a stays site shows
        /// any; whatever goes wrong is put right by the hourly job that keeps such a site in step.
        /// </summary>
        public static Task ShowAgreementsAsync(this ElysianContext context, SiteExtrasPublisher? publisher, CancellationToken cancellationToken) =>
            publisher == null || context.PlatformKey() != PlatformNames.Stays ? Task.CompletedTask : publisher.PublishAsync(cancellationToken);
    }

    /// <summary>Every contract and template. A site's first look gives it one sample template to start from.</summary>
    [Authorize(Policy = PolicyNames.ClientRead)]
    public record GetContractsQuery : IRequest<ContractsModel>;

    public class GetContractsQueryHandler(ElysianContext context, ITenantSettings<StaySettings>? staySettings = null) : IRequestHandler<GetContractsQuery, ContractsModel>
    {
        public async Task<ContractsModel> Handle(GetContractsQuery request, CancellationToken cancellationToken)
        {
            if (!await context.ContractTemplates.AnyAsync(cancellationToken) && !await context.Contracts.AnyAsync(cancellationToken))
            {
                var stays = context.PlatformKey() == PlatformNames.Stays;
                context.ContractTemplates.Add(new ContractTemplate
                {
                    TemplateId = Guid.NewGuid(), Name = stays ? StayAgreements.SampleName : Contracts.SampleName, Body = stays ? StayAgreements.SampleBody : Contracts.SampleBody,
                });
                await context.SaveChangesAsync(cancellationToken);
            }
            return await context.ToContractsModelAsync(cancellationToken, staySettings?.Value.HoldArrivalUntilSigned);
        }
    }

    [Authorize(Policy = PolicyNames.ClientRead)]
    public record GetContractQuery(Guid ContractId) : IRequest<ContractModel>;

    public class GetContractQueryHandler(ElysianContext context) : IRequestHandler<GetContractQuery, ContractModel>
    {
        public async Task<ContractModel> Handle(GetContractQuery request, CancellationToken cancellationToken) =>
            await context.ToContractModelAsync(await context.ContractAsync(request.ContractId, cancellationToken), cancellationToken);
    }

    [Authorize(Policy = PolicyNames.ClientWrite)]
    /// <param name="Body">The words as a document (the "contract" kind of formatted words); words sent as a string are read as paragraphs</param>
    /// <param name="StayPropertyId">On a stays site, the one property it is for; null for every property. Nothing on any other.</param>
    public record SaveContractTemplateCommand(Guid? TemplateId, string? Name, JsonElement? Body, Guid? StayPropertyId = null) : IRequest<ContractsModel>;

    public class SaveContractTemplateCommandValidator : AbstractValidator<SaveContractTemplateCommand>
    {
        public SaveContractTemplateCommandValidator(IMultiTenantContextAccessor<ElysianTenantInfo>? accessor = null)
        {
            var platform = accessor.Platform();
            RuleFor(v => v.Name).Must(n => ContractParts.Line(n) is { Length: <= ContractTemplate.MaxNameLength }).WithMessage($"Give the template a name of up to {ContractTemplate.MaxNameLength} characters.");
            RuleFor(v => v.Body).Document(RichTextPreset.Contract, Contracts.OptionsOn(platform), whenEmpty: StudioPages.ContractWords(Contracts.NoWords, platform));
        }
    }

    /// <param name="publisher">Left out on a host with no edge: there is then no site to show the wording on</param>
    public class SaveContractTemplateCommandHandler(ElysianContext context, ITenantSettings<StaySettings>? staySettings = null, SiteExtrasPublisher? publisher = null) : IRequestHandler<SaveContractTemplateCommand, ContractsModel>
    {
        public const string TooMany = "A site can keep up to 30 templates. Delete one you don't use first.";

        public async Task<ContractsModel> Handle(SaveContractTemplateCommand request, CancellationToken cancellationToken)
        {
            ContractTemplate template;
            if (request.TemplateId is { } id)
            {
                template = await context.ContractTemplates.FirstOrDefaultAsync(t => t.TemplateId == id, cancellationToken) ?? throw new NotFoundException(context.ContractWords(Contracts.TemplateNotFound));
            }
            else
            {
                if (await context.ContractTemplates.CountAsync(cancellationToken) >= ContractTemplate.MaxTemplates)
                {
                    throw new ConflictException(TooMany);
                }
                template = new ContractTemplate { TemplateId = Guid.NewGuid() };
                context.ContractTemplates.Add(template);
            }
            var platform = context.PlatformKey();
            template.Name = ContractParts.Line(request.Name)!;
            template.Body = RichText.RichText.ParseTagged(request.Body, RichTextPreset.Contract, Contracts.OptionsOn(platform)).Doc?.Json ?? throw new ConflictException(context.ContractWords(Contracts.NoWords));
            if (platform == PlatformNames.Stays && template.StayPropertyId != request.StayPropertyId)
            {
                // Only this site's: the tenant filter leaves out everyone else's
                if (request.StayPropertyId is { } propertyId && !await context.StayProperties.AnyAsync(p => p.StayPropertyId == propertyId, cancellationToken))
                {
                    throw new ConflictException(StayAgreements.NoProperty);
                }
                if (template.SendOnBooking && await context.ContractTemplates.AnyAsync(t => t.TemplateId != template.TemplateId && t.SendOnBooking && t.StayPropertyId == request.StayPropertyId, cancellationToken))
                {
                    throw new ConflictException(StayAgreements.PropertyHasOne);
                }
                template.StayPropertyId = request.StayPropertyId;
            }
            await context.SaveChangesAsync(cancellationToken);
            await context.ShowAgreementsAsync(publisher, cancellationToken);
            return await context.ToContractsModelAsync(cancellationToken, staySettings?.Value.HoldArrivalUntilSigned);
        }
    }

    /// <summary>Deletes a template. Contracts already made from it keep their own words.</summary>
    [Authorize(Policy = PolicyNames.ClientDelete)]
    public record DeleteContractTemplateCommand(Guid TemplateId) : IRequest<ContractsModel>;

    /// <param name="publisher">Left out on a host with no edge: there is then no site to show the wording on</param>
    public class DeleteContractTemplateCommandHandler(ElysianContext context, ITenantSettings<StaySettings>? staySettings = null, SiteExtrasPublisher? publisher = null) : IRequestHandler<DeleteContractTemplateCommand, ContractsModel>
    {
        public async Task<ContractsModel> Handle(DeleteContractTemplateCommand request, CancellationToken cancellationToken)
        {
            var template = await context.ContractTemplates.FirstOrDefaultAsync(t => t.TemplateId == request.TemplateId, cancellationToken) ?? throw new NotFoundException(context.ContractWords(Contracts.TemplateNotFound));
            context.ContractTemplates.Remove(template);
            await context.SaveChangesAsync(cancellationToken);
            await context.ShowAgreementsAsync(publisher, cancellationToken);
            return await context.ToContractsModelAsync(cancellationToken, staySettings?.Value.HoldArrivalUntilSigned);
        }
    }

    /// <summary>Starts a contract for one client as a draft, from a template's words with the client's details filled in</summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record CreateContractCommand(Guid ContactId, Guid? TemplateId, Guid? BookingId, string? Title) : IRequest<ContractModel>;

    public class CreateContractCommandValidator : AbstractValidator<CreateContractCommand>
    {
        public CreateContractCommandValidator() =>
            RuleFor(v => v.Title).Must(t => ContractParts.Line(t) is { Length: <= Contract.MaxTitleLength }).WithMessage($"Give the contract a title of up to {Contract.MaxTitleLength} characters.");
    }

    public class CreateContractCommandHandler(ElysianContext context, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider,
        ITenantSettings<BookingSettings>? bookingSettings = null) : IRequestHandler<CreateContractCommand, ContractModel>
    {
        public const string NoContact = "That person isn't in your contacts any more.";
        public const string NoBooking = "That booking isn't here any more.";

        public async Task<ContractModel> Handle(CreateContractCommand request, CancellationToken cancellationToken)
        {
            if (context.PlatformKey() == PlatformNames.Stays)
            {
                // An agreement is about a stay, and is filled in from it (CreateStayAgreementCommand)
                throw new ConflictException(StayAgreements.FromReservation);
            }
            // Only this site's: the tenant filter leaves out everyone else's
            var contact = await context.StudioContacts.AsNoTracking().FirstOrDefaultAsync(c => c.ContactId == request.ContactId, cancellationToken) ?? throw new ConflictException(NoContact);
            var template = request.TemplateId is { } templateId
                ? await context.ContractTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.TemplateId == templateId, cancellationToken) ?? throw new ConflictException(Contracts.TemplateNotFound)
                : null;
            var booking = request.BookingId is { } bookingId
                ? await context.SessionBookings.AsNoTracking().FirstOrDefaultAsync(b => b.SessionBookingId == bookingId, cancellationToken) ?? throw new ConflictException(NoBooking)
                : null;

            var contract = new Contract
            {
                ContractId = Guid.NewGuid(),
                ContactId = contact.ContactId,
                BookingId = booking?.SessionBookingId,
                Title = ContractParts.Line(request.Title)!,
                Body = template == null ? string.Empty
                    : Contracts.Fill(template.Body, multiTenantContextAccessor.SiteName(), contact.Name, booking, StudioEmails.Zone(bookingSettings?.Value), timeProvider.GetUtcNow()),
                Status = ContractStatuses.Draft,
            };
            context.Contracts.Add(contract);
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToContractModelAsync(contract, cancellationToken);
        }
    }

    /// <summary>Changes a draft's words. A contract that has been sent can't be changed: make a new one.</summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    /// <param name="Body">The words as a document; null or empty while there are none yet</param>
    public record UpdateContractCommand(Guid ContractId, string? Title, JsonElement? Body) : IRequest<ContractModel>;

    public class UpdateContractCommandValidator : AbstractValidator<UpdateContractCommand>
    {
        public UpdateContractCommandValidator(IMultiTenantContextAccessor<ElysianTenantInfo>? accessor = null)
        {
            var platform = accessor.Platform();
            RuleFor(v => v.Title).Must(t => ContractParts.Line(t) is { Length: <= Contract.MaxTitleLength })
                .WithMessage(StudioPages.ContractWords($"Give the contract a title of up to {Contract.MaxTitleLength} characters.", platform));
            // A draft may still hold a tag nothing filled, or braces typed as words: sending is what refuses those
            RuleFor(v => v.Body).Document(RichTextPreset.Contract, Contracts.OptionsOn(platform), typedTags: false);
        }
    }

    public class UpdateContractCommandHandler(ElysianContext context) : IRequestHandler<UpdateContractCommand, ContractModel>
    {
        public const string Frozen = "This contract has been sent, so its words can't change. Withdraw it and make a new one.";

        public async Task<ContractModel> Handle(UpdateContractCommand request, CancellationToken cancellationToken)
        {
            var contract = await context.ContractAsync(request.ContractId, cancellationToken);
            if (contract.Status != ContractStatuses.Draft)
            {
                throw new ConflictException(context.ContractWords(Frozen));
            }
            contract.Title = ContractParts.Line(request.Title)!;
            var body = RichText.RichText.Parse(request.Body, RichTextPreset.Contract, Contracts.OptionsOn(context.PlatformKey()));
            if (!body.Ok)
            {
                throw new ConflictException(body.Problems[0]);
            }
            contract.Body = body.Doc?.Json ?? string.Empty;
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToContractModelAsync(contract, cancellationToken);
        }
    }

    /// <summary>
    /// Sends a draft to its client, which signs it for the photographer and freezes its words; or sends a
    /// fresh link to a contract that is out and not yet signed.
    /// </summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record SendContractCommand(Guid ContractId, string? OwnerName) : IRequest<ContractModel>;

    public class SendContractCommandHandler(ElysianContext context, IEmailService emailService, ITenantSettings<ResendSettings> resendSettings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider) : IRequestHandler<SendContractCommand, ContractModel>
    {
        public const string NoAddress = "Your site has no address yet, so there is nowhere for the link to lead.";
        public const string NoName = "Type your name as you sign it.";
        public const string Done = "This contract is already signed.";
        public const string Withdrawn = "This contract was withdrawn. Make a new one to send.";

        public async Task<ContractModel> Handle(SendContractCommand request, CancellationToken cancellationToken)
        {
            var contract = await context.ContractAsync(request.ContractId, cancellationToken);
            var site = await context.PrimaryUrlAsync(cancellationToken) ?? throw new ConflictException(NoAddress);
            var now = timeProvider.GetUtcNow();
            var siteName = multiTenantContextAccessor.SiteName();
            var stay = contract.StayBookingId is { } stayId
                ? await context.StayBookings.AsNoTracking().FirstOrDefaultAsync(b => b.StayBookingId == stayId, cancellationToken) ?? throw new ConflictException(StayBookings.NotFound)
                : null;

            switch (contract.Status)
            {
                case ContractStatuses.Signed:
                    throw new ConflictException(context.ContractWords(Done));
                case ContractStatuses.Void:
                    throw new ConflictException(context.ContractWords(Withdrawn));
                case var _ when stay != null && stay.Status != StayBookingStatuses.Confirmed:
                    throw new ConflictException(StayAgreements.NotConfirmed);
                case ContractStatuses.Draft:
                {
                    var ownerName = ContractParts.Line(request.OwnerName);
                    if (ownerName == null || ownerName.Length > Contract.MaxOwnerNameLength)
                    {
                        throw new ConflictException(NoName);
                    }
                    if (Contracts.BodyProblem(contract.Body, forTemplate: false) is { } problem)
                    {
                        throw new ConflictException(context.ContractWords(problem));
                    }
                    if (stay != null)
                    {
                        // It has the guest as they booked already, which is who signs
                        StayAgreements.Freeze(contract, ownerName, now);
                        break;
                    }
                    var contact = await context.StudioContacts.AsNoTracking().FirstOrDefaultAsync(c => c.ContactId == contract.ContactId, cancellationToken)
                        ?? throw new ConflictException(CreateContractCommandHandler.NoContact);
                    contract.ClientName = contact.Name;
                    contract.ClientEmail = contact.Email;
                    contract.OwnerName = ownerName;
                    // Words kept from before there was an editor become the document they are shown as, this once,
                    // before they freeze: from here the stored string is what was sent and what is hashed
                    contract.Body = Contracts.BodyOf(contract.Body)!.Json;
                    contract.BodyHash = Contracts.Hash(contract.Body);
                    contract.SentAt = now;
                    contract.Status = ContractStatuses.Sent;
                    break;
                }
            }

            var token = context.NewLink(ClientLinkKinds.Contract, contract.ContractId, now.AddDays(Contract.DaysToSign));
            var first = StudioEmails.FirstName(contract.ClientName!);
            var url = $"{site}{context.PagePath(StudioPartNames.Contracts)}#{token}";
            var replyTo = await context.OwnerAddressAsync(resendSettings.Value, cancellationToken);
            // Sent before anything is saved: a contract whose email never left is still a draft
            await emailService.SendAsync(stay != null ? StayAgreements.Invite(contract, stay, siteName, url, replyTo)
                : StudioEmails.Build(contract.ClientEmail!, $"{siteName} sent you a contract to sign",
                    $"Hi {first},\n\n{siteName} has sent you a contract to read and sign: {contract.Title}.\n\nIt takes a couple of minutes. You will be emailed a copy once it is signed.",
                    new EmailButton("Read and sign", url), replyTo,
                    $"The link works for {Contract.DaysToSign} days and is only for you. Please don't forward it."), cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToContractModelAsync(contract, cancellationToken);
        }
    }

    /// <summary>Withdraws a contract that is out and not signed. Its link stops working. A signed contract can't be withdrawn.</summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record VoidContractCommand(Guid ContractId) : IRequest<ContractModel>;

    public class VoidContractCommandHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<VoidContractCommand, ContractModel>
    {
        public const string NotOut = "Only a contract that has been sent and not signed can be withdrawn.";
        public const string JustChanged = "This contract was opened or signed a moment ago. Reload the page and look again.";

        public async Task<ContractModel> Handle(VoidContractCommand request, CancellationToken cancellationToken)
        {
            var contract = await context.ContractAsync(request.ContractId, cancellationToken);
            if (contract.Status is not (ContractStatuses.Sent or ContractStatuses.Viewed))
            {
                throw new ConflictException(context.ContractWords(NotOut));
            }
            contract.Status = ContractStatuses.Void;
            contract.VoidedAt = timeProvider.GetUtcNow();
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Opened or signed in the same moment: whoever is withdrawing it looks again
                throw new ConflictException(context.ContractWords(JustChanged));
            }
            return await context.ToContractModelAsync(contract, cancellationToken);
        }
    }

    /// <summary>Deletes a draft or a withdrawn contract. One that is out or signed is kept.</summary>
    [Authorize(Policy = PolicyNames.ClientDelete)]
    public record DeleteContractCommand(Guid ContractId) : IRequest<bool>;

    public class DeleteContractCommandHandler(ElysianContext context) : IRequestHandler<DeleteContractCommand, bool>
    {
        public const string Kept = "A contract that is out or signed is kept. Withdraw it first if it isn't signed.";

        public async Task<bool> Handle(DeleteContractCommand request, CancellationToken cancellationToken)
        {
            var contract = await context.ContractAsync(request.ContractId, cancellationToken);
            if (contract.Status is not (ContractStatuses.Draft or ContractStatuses.Void))
            {
                throw new ConflictException(context.ContractWords(Kept));
            }
            context.ClientLinks.RemoveRange(await context.ClientLinks.Where(l => l.Kind == ClientLinkKinds.Contract && l.RefId == contract.ContractId).ToListAsync(cancellationToken));
            context.Contracts.Remove(contract);
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
    }

    // ---- The client's side. No sign-in: the link's token is the key, and it opens one contract.

    internal static class ClientContracts
    {
        public const string Gone = "This link has expired or the contract was withdrawn. Ask for a new one.";

        public static async Task<Contract> OpenAsync(ElysianContext context, string? token, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var id = await context.LinkedAsync(ClientLinkKinds.Contract, token, now, cancellationToken) ?? throw new NotFoundException(context.ContractWords(Gone));
            var contract = await context.Contracts.FirstOrDefaultAsync(c => c.ContractId == id, cancellationToken);
            if (contract == null || contract.Status is ContractStatuses.Draft or ContractStatuses.Void)
            {
                throw new NotFoundException(context.ContractWords(Gone));
            }
            // An unsigned agreement ends with its stay, even in the moment before it is withdrawn
            if (contract.StayBookingId is { } stayId && contract.Status != ContractStatuses.Signed
                && !await context.StayBookings.AnyAsync(b => b.StayBookingId == stayId && b.Status == StayBookingStatuses.Confirmed, cancellationToken))
            {
                throw new NotFoundException(context.ContractWords(Gone));
            }
            return contract;
        }

        public static async Task<ClientContractModel> ToClientModelAsync(ElysianContext context, Contract contract, string siteName, CancellationToken cancellationToken)
        {
            var signature = contract.Status == ContractStatuses.Signed
                ? await context.ContractSignatures.AsNoTracking().FirstOrDefaultAsync(s => s.ContractId == contract.ContractId, cancellationToken)
                : null;
            return new ClientContractModel(siteName, contract.Title, RichText.RichText.ElementOf(Contracts.BodyOf(contract.Body)), contract.Status, contract.ClientName!, contract.OwnerName, contract.SentAt,
                signature?.Name, signature?.SignedAt, Contracts.ConsentOn(context.PlatformKey()), ContractDrawings.Unpack(signature?.Drawing), contract.IsTest);
        }
    }

    /// <summary>The contract a link opens. The first look marks it as seen.</summary>
    public record OpenClientContractCommand(string? Token) : IRequest<ClientContractModel>
    {
        public override string ToString() => nameof(OpenClientContractCommand);
    }

    public class OpenClientContractCommandHandler(ElysianContext context, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider)
        : IRequestHandler<OpenClientContractCommand, ClientContractModel>
    {
        public async Task<ClientContractModel> Handle(OpenClientContractCommand request, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var contract = await ClientContracts.OpenAsync(context, request.Token, now, cancellationToken);
            if (contract.Status == ContractStatuses.Sent)
            {
                contract.Status = ContractStatuses.Viewed;
                contract.ViewedAt = now;
                try
                {
                    await context.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    // Opened, signed or withdrawn in the same moment: what it is now is what is shown
                    await context.Entry(contract).ReloadAsync(cancellationToken);
                    contract = await ClientContracts.OpenAsync(context, request.Token, now, cancellationToken);
                }
            }
            return await ClientContracts.ToClientModelAsync(context, contract, multiTenantContextAccessor.SiteName(), cancellationToken);
        }
    }

    /// <summary>
    /// The client signs: they tick the box and type their name. What is recorded is written first and in one
    /// save; the copies emailed afterwards can fail without undoing it. Signing twice finds the first.
    /// </summary>
    public record SignClientContractCommand(string? Token, string? Name, bool Agree, IReadOnlyList<IReadOnlyList<int>>? Drawing = null) : IRequest<ClientContractModel>
    {
        /// <summary>Set by the host from the connection, never from what was sent</summary>
        public string? RemoteIp { get; init; }
        public string? UserAgent { get; init; }

        public override string ToString() => nameof(SignClientContractCommand);
    }

    public class SignClientContractCommandValidator : AbstractValidator<SignClientContractCommand>
    {
        public SignClientContractCommandValidator()
        {
            RuleFor(v => v.Agree).Equal(true).WithMessage("Tick the box to agree to sign electronically.");
            RuleFor(v => v.Name)
                .Must(n => ContractParts.Line(n) is { Length: >= 2 and <= ContractSignature.MaxNameLength }).WithMessage("Type your full name.")
                .Must(n => !(n ?? string.Empty).Any(char.IsControl)).WithMessage("Type your full name on one line.");
            RuleFor(v => v.Drawing).Custom((drawing, validation) =>
            {
                if (ContractDrawings.Problem(drawing) is { } problem)
                {
                    validation.AddFailure(nameof(SignClientContractCommand.Drawing), problem);
                }
            });
        }
    }

    public class SignClientContractCommandHandler(ElysianContext context, IEmailService emailService, ITenantSettings<ResendSettings> resendSettings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider, ILogger<SignClientContractCommandHandler> logger)
        : IRequestHandler<SignClientContractCommand, ClientContractModel>
    {
        public async Task<ClientContractModel> Handle(SignClientContractCommand request, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var siteName = multiTenantContextAccessor.SiteName();
            var contract = await ClientContracts.OpenAsync(context, request.Token, now, cancellationToken);
            if (contract.Status == ContractStatuses.Signed)
            {
                return await ClientContracts.ToClientModelAsync(context, contract, siteName, cancellationToken);
            }

            ContractSignature signature;
            try
            {
                signature = await RecordAsync(contract, request, now, cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Something else changed it in the same moment: the page opened in another tab, a second press of
                // the button, the owner withdrawing it, the stay being cancelled. What it is now decides.
                foreach (var entry in context.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged).ToList())
                {
                    entry.State = EntityState.Detached;
                }
                context.Entry(contract).State = EntityState.Detached;
                contract = await ClientContracts.OpenAsync(context, request.Token, now, cancellationToken);
                if (contract.Status == ContractStatuses.Signed)
                {
                    return await ClientContracts.ToClientModelAsync(context, contract, siteName, cancellationToken);
                }
                signature = await RecordAsync(contract, request, now, cancellationToken);
            }

            // A copy for each side to keep. The signature stands whether or not these arrive.
            var owner = await context.OwnerAddressAsync(resendSettings.Value, cancellationToken);
            var copy = $"{contract.Title}\n\n{RichText.RichText.PlainText(Contracts.BodyOf(contract.Body))}\n\n----\n{Contracts.Record(contract, signature)}";
            foreach (var (to, opening, replyTo) in new[]
            {
                (contract.ClientEmail!, context.ContractWords("Thank you. Here is your signed copy of your contract with ") + $"{siteName}. Keep this email for your records.", owner),
                (owner, $"{signature.Name} has signed. This is your copy.", (string?)null),
            })
            {
                if (to == null)
                {
                    continue;
                }
                try
                {
                    var email = StudioEmails.Build(to, $"Signed: {contract.Title}", $"{opening}\n\n----\n{copy}", null, replyTo);
                    await emailService.SendAsync(contract.IsTest ? TestMarks.Mark(email, TestMarks.AgreementLine) : email, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "A copy of a signed contract could not be emailed");
                }
            }
            return await ClientContracts.ToClientModelAsync(context, contract, siteName, cancellationToken);
        }

        /// <summary>The signature and the contract it signs, in one save</summary>
        private async Task<ContractSignature> RecordAsync(Contract contract, SignClientContractCommand request, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var signature = new ContractSignature
            {
                SignatureId = Guid.NewGuid(),
                ContractId = contract.ContractId,
                Name = ContractParts.Line(request.Name)!,
                Email = contract.ClientEmail!,
                SignedAt = now,
                IpAddress = Cut(request.RemoteIp, 64),
                UserAgent = Cut(request.UserAgent, 400),
                Consent = Contracts.ConsentOn(context.PlatformKey()),
                BodyHash = contract.BodyHash!,
                Drawing = ContractDrawings.Pack(request.Drawing),
            };
            context.ContractSignatures.Add(signature);
            contract.Status = ContractStatuses.Signed;
            contract.SignedAt = now;
            // The link goes on opening the signed copy
            foreach (var link in await context.ClientLinks.Where(l => l.Kind == ClientLinkKinds.Contract && l.RefId == contract.ContractId).ToListAsync(cancellationToken))
            {
                link.ExpiresAt = now.AddDays(Contract.DaysToKeepOpen);
            }
            await context.SaveChangesAsync(cancellationToken);
            return signature;

            static string? Cut(string? value, int max) => string.IsNullOrWhiteSpace(value) ? null : value.Length > max ? value[..max] : value;
        }
    }

    /// <summary>
    /// Chooses the template whose contract goes to whoever books a session, or switches that off. The
    /// photographer types their name once: it is how each of those contracts is signed for them. Only
    /// sessions booked from now on get one.
    /// </summary>
    /// <param name="TemplateId">The template, or null to send no contract by itself</param>
    /// <param name="On">False to stop sending the one named, leaving any others: a stays site may have one for each property and one for the rest</param>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record SetBookingContractCommand(Guid? TemplateId, string? SignAs, bool On = true) : IRequest<ContractsModel>;

    /// <param name="publisher">Left out on a host with no edge: there is then no site to show the wording on</param>
    public class SetBookingContractCommandHandler(ElysianContext context, TimeProvider timeProvider, ITenantSettings<StaySettings>? staySettings = null, SiteExtrasPublisher? publisher = null) : IRequestHandler<SetBookingContractCommand, ContractsModel>
    {
        public async Task<ContractsModel> Handle(SetBookingContractCommand request, CancellationToken cancellationToken)
        {
            var templates = await context.ContractTemplates.ToListAsync(cancellationToken);
            var chosen = request.TemplateId is { } id ? templates.FirstOrDefault(t => t.TemplateId == id) ?? throw new ConflictException(context.ContractWords(Contracts.TemplateNotFound)) : null;
            var signAs = ContractParts.Line(request.SignAs);
            var on = chosen != null && request.On;
            if (on && (signAs == null || signAs.Length > Contract.MaxOwnerNameLength))
            {
                throw new ConflictException(SendContractCommandHandler.NoName);
            }
            // A template that would go out with something still to fill in by hand can't go out by itself
            if (on && Contracts.BodyProblem(chosen!.Body, forTemplate: true, context.PlatformKey()) is { } problem)
            {
                throw new ConflictException(context.ContractWords(problem));
            }

            // One at a time for each property, and one for all of them. Only a stays site has any to tell apart.
            foreach (var template in templates.Where(t => chosen == null || t == chosen || (on && t.StayPropertyId == chosen.StayPropertyId)))
            {
                var sends = on && template == chosen;
                // Switched on now, or already on: an earlier time it was switched on is kept, so nothing is sent twice or skipped
                template.SendOnBookingSince = sends ? (template.SendOnBooking ? template.SendOnBookingSince : null) ?? timeProvider.GetUtcNow() : null;
                template.SendOnBooking = sends;
                template.SignAs = sends ? signAs : null;
            }
            await context.SaveChangesAsync(cancellationToken);
            await context.ShowAgreementsAsync(publisher, cancellationToken);
            return await context.ToContractsModelAsync(cancellationToken, staySettings?.Value.HoldArrivalUntilSigned);
        }
    }

    /// <summary>
    /// Part of the studio sweep: sends the site's booking contract to whoever booked a session since it was
    /// switched on and has not been sent one. The contract row, which names the booking, is what says one
    /// was sent, so a session never gets two. One whose words still have something to fill in is left as a
    /// draft for the photographer. Nothing about a booking waits on its contract being signed.
    /// </summary>
    public record SendBookingContractsCommand : IRequest<string>;

    public class SendBookingContractsCommandHandler(ElysianContext context, IEmailService emailService, ITenantSettings<ResendSettings> resendSettings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider, ILogger<SendBookingContractsCommandHandler> logger,
        ITenantSettings<BookingSettings>? bookingSettings = null) : IRequestHandler<SendBookingContractsCommand, string>
    {
        /// <summary>The most contracts one run sends</summary>
        public const int MaxARun = 20;

        public async Task<string> Handle(SendBookingContractsCommand request, CancellationToken cancellationToken)
        {
            if (context.PlatformKey() == PlatformNames.Stays)
            {
                return await StayAgreements.SendDueAsync(context, emailService, multiTenantContextAccessor.SiteName(), await context.OwnerAddressAsync(resendSettings.Value, cancellationToken),
                    timeProvider.GetUtcNow(), MaxARun, logger, cancellationToken);
            }
            var template = await context.ContractTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.SendOnBooking, cancellationToken);
            if (template?.SendOnBookingSince is not { } since || string.IsNullOrWhiteSpace(template.SignAs))
            {
                return "no booking contract";
            }
            var site = await context.PrimaryUrlAsync(cancellationToken);
            if (site == null)
            {
                return "the site has no address";
            }

            var now = timeProvider.GetUtcNow();
            // Booked since it was switched on, still to come, and with no contract of any kind made for it
            var bookings = await context.SessionBookings.AsNoTracking()
                .Where(b => b.Status == SessionBookingStatuses.Confirmed && !b.IsPreview && !b.IsTest && b.CreatedAt >= since && b.Start > now
                    && !context.Contracts.Any(c => c.BookingId == b.SessionBookingId))
                .OrderBy(b => b.CreatedAt).Take(MaxARun).ToListAsync(cancellationToken);
            if (bookings.Count == 0)
            {
                return "no contracts to send";
            }

            var siteName = multiTenantContextAccessor.SiteName();
            var zone = StudioEmails.Zone(bookingSettings?.Value);
            var replyTo = await context.OwnerAddressAsync(resendSettings.Value, cancellationToken);
            var title = ContractParts.Line(template.Name.Replace("(sample)", string.Empty, StringComparison.OrdinalIgnoreCase)) ?? "Session agreement";
            var (sent, drafts, failed) = (0, 0, 0);

            foreach (var booking in bookings)
            {
                try
                {
                    var contact = await context.SeeContactAsync(new SeenContact(booking.ClientName, booking.ClientEmail, booking.ClientPhone,
                        StudioContactSources.Booking, IsClient: true, now), cancellationToken);
                    var contract = new Contract
                    {
                        ContractId = Guid.NewGuid(),
                        ContactId = contact.ContactId,
                        BookingId = booking.SessionBookingId,
                        Title = title.Length > Contract.MaxTitleLength ? title[..Contract.MaxTitleLength] : title,
                        Body = Contracts.Fill(template.Body, siteName, contact.Name, booking, zone, now),
                        Status = ContractStatuses.Draft,
                    };

                    if (Contracts.BodyProblem(contract.Body, forTemplate: false) != null)
                    {
                        // Something only the photographer can fill in: theirs to finish and send
                        context.Contracts.Add(contract);
                        await context.SaveChangesAsync(cancellationToken);
                        drafts++;
                        continue;
                    }

                    contract.ClientName = contact.Name;
                    contract.ClientEmail = contact.Email;
                    contract.OwnerName = template.SignAs;
                    contract.BodyHash = Contracts.Hash(contract.Body);
                    contract.SentAt = now;
                    contract.Status = ContractStatuses.Sent;
                    var token = BookingLinkTokens.New();
                    // Sent before anything is saved: a contract whose email never left isn't recorded, and is tried again
                    await emailService.SendAsync(StudioEmails.Build(contract.ClientEmail, $"{siteName} sent you a contract to sign",
                        $"Hi {StudioEmails.FirstName(contract.ClientName)},\n\nThank you for booking {booking.SessionName}. {siteName} has sent you a contract to read and sign: {contract.Title}.\n\nIt takes a couple of minutes. You will be emailed a copy once it is signed.",
                        new EmailButton("Read and sign", $"{site}{context.PagePath(StudioPartNames.Contracts)}#{token}"), replyTo,
                        $"The link works for {Contract.DaysToSign} days and is only for you. Please don't forward it."), cancellationToken);
                    context.Contracts.Add(contract);
                    context.ClientLinks.Add(new ClientLink
                    {
                        LinkId = Guid.NewGuid(), Kind = ClientLinkKinds.Contract, RefId = contract.ContractId, TokenHash = BookingLinkTokens.Hash(token),
                        ExpiresAt = now.AddDays(Contract.DaysToSign),
                    });
                    await context.SaveChangesAsync(cancellationToken);
                    sent++;
                }
                catch (TooManyRequestsException)
                {
                    // The site's emails for the day are used up: the rest wait for the next run
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    failed++;
                    logger.LogError(ex, "A booking's contract couldn't be sent; it is tried again at the next sweep");
                }
            }
            return $"{sent} contract(s) sent, {drafts} left as drafts, {failed} failed";
        }
    }
}
