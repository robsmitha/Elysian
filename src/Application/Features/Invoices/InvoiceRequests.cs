using System.Text.Json;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Studio;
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

namespace Elysian.Application.Features.Invoices
{
    [Authorize(Policy = PolicyNames.ClientRead)]
    public record GetInvoicesQuery : IRequest<InvoicesModel>;

    public class GetInvoicesQueryHandler(ElysianContext context) : IRequestHandler<GetInvoicesQuery, InvoicesModel>
    {
        public Task<InvoicesModel> Handle(GetInvoicesQuery request, CancellationToken cancellationToken) => context.ToInvoicesModelAsync(cancellationToken);
    }

    [Authorize(Policy = PolicyNames.ClientRead)]
    public record GetInvoiceQuery(Guid InvoiceId) : IRequest<InvoiceModel>;

    public class GetInvoiceQueryHandler(ElysianContext context) : IRequestHandler<GetInvoiceQuery, InvoiceModel>
    {
        public async Task<InvoiceModel> Handle(GetInvoiceQuery request, CancellationToken cancellationToken) =>
            await context.ToInvoiceModelAsync(await context.InvoiceAsync(request.InvoiceId, cancellationToken), cancellationToken);
    }

    /// <summary>Starts an invoice for one client as a draft, with the next number</summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record CreateInvoiceCommand(Guid ContactId, Guid? BookingId, string? Title) : IRequest<InvoiceModel>;

    public class CreateInvoiceCommandValidator : AbstractValidator<CreateInvoiceCommand>
    {
        public CreateInvoiceCommandValidator() =>
            RuleFor(v => v.Title).Must(t => ContractParts.Line(t) is { Length: <= Invoice.MaxTitleLength }).WithMessage($"Say what the invoice is for, in up to {Invoice.MaxTitleLength} characters.");
    }

    public class CreateInvoiceCommandHandler(ElysianContext context) : IRequestHandler<CreateInvoiceCommand, InvoiceModel>
    {
        public async Task<InvoiceModel> Handle(CreateInvoiceCommand request, CancellationToken cancellationToken)
        {
            // Only this site's: the tenant filter leaves out everyone else's
            var contact = await context.StudioContacts.AsNoTracking().FirstOrDefaultAsync(c => c.ContactId == request.ContactId, cancellationToken)
                ?? throw new ConflictException(CreateContractCommandHandler.NoContact);
            if (request.BookingId is { } bookingId && !await context.SessionBookings.AnyAsync(b => b.SessionBookingId == bookingId, cancellationToken))
            {
                throw new ConflictException(CreateContractCommandHandler.NoBooking);
            }

            var invoice = new Invoice
            {
                InvoiceId = Guid.NewGuid(),
                // The next number for this site. Two made in the same instant can't both keep it: the second
                // is refused by the unique index and the person tries again.
                Number = (await context.Invoices.MaxAsync(i => (int?)i.Number, cancellationToken) ?? 0) + 1,
                ContactId = contact.ContactId,
                BookingId = request.BookingId,
                Title = ContractParts.Line(request.Title)!,
                LinesJson = "[]",
                Status = InvoiceStatuses.Draft,
            };
            context.Invoices.Add(invoice);
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToInvoiceModelAsync(invoice, cancellationToken);
        }
    }

    /// <summary>Changes a draft: its title, its lines and when it is to be paid. An invoice that has been sent can't be changed.</summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record UpdateInvoiceCommand(Guid InvoiceId, string? Title, string? Notes, IReadOnlyList<InvoiceLineInput>? Lines, IReadOnlyList<InvoicePaymentInput>? Payments)
        : IRequest<InvoiceModel>;

    public class UpdateInvoiceCommandValidator : AbstractValidator<UpdateInvoiceCommand>
    {
        public UpdateInvoiceCommandValidator()
        {
            RuleFor(v => v.Title).Must(t => ContractParts.Line(t) is { Length: <= Invoice.MaxTitleLength }).WithMessage($"Say what the invoice is for, in up to {Invoice.MaxTitleLength} characters.");
            RuleFor(v => v.Notes).Must(n => (n?.Trim().Length ?? 0) <= Invoice.MaxNotesLength).WithMessage($"Keep the note to {Invoice.MaxNotesLength:N0} characters.");
            RuleFor(v => v.Lines).Custom((lines, validation) =>
            {
                if (Invoices.LinesProblem(lines) is { } problem)
                {
                    validation.AddFailure(nameof(UpdateInvoiceCommand.Lines), problem);
                }
            });
            RuleFor(v => v.Payments).Custom((payments, validation) =>
            {
                if (Invoices.PaymentsProblem(payments) is { } problem)
                {
                    validation.AddFailure(nameof(UpdateInvoiceCommand.Payments), problem);
                }
            });
        }
    }

    public class UpdateInvoiceCommandHandler(ElysianContext context) : IRequestHandler<UpdateInvoiceCommand, InvoiceModel>
    {
        public const string Frozen = "This invoice has been sent, so it can't change. Withdraw it and make a new one.";

        public async Task<InvoiceModel> Handle(UpdateInvoiceCommand request, CancellationToken cancellationToken)
        {
            var invoice = await context.InvoiceAsync(request.InvoiceId, cancellationToken);
            if (invoice.Status != InvoiceStatuses.Draft)
            {
                throw new ConflictException(Frozen);
            }
            var lines = (request.Lines ?? []).Select(l => new InvoiceLineModel(l.Description!.Trim(), l.Quantity, l.UnitAmount)).ToList();
            invoice.Title = ContractParts.Line(request.Title)!;
            invoice.Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.ReplaceLineEndings("\n").Trim();
            invoice.LinesJson = JsonSerializer.Serialize(lines);
            invoice.Total = Invoices.TotalOf(lines);

            // The plan is written afresh: a draft's payments have nothing recorded against them
            context.InvoicePayments.RemoveRange(await context.PaymentsAsync(invoice.InvoiceId, cancellationToken));
            var position = 0;
            foreach (var payment in (request.Payments ?? []).OrderBy(p => Invoices.ParseDay(p.DueOn)))
            {
                context.InvoicePayments.Add(new InvoicePayment
                {
                    PaymentId = Guid.NewGuid(),
                    InvoiceId = invoice.InvoiceId,
                    Position = position++,
                    DueOn = Invoices.ParseDay(payment.DueOn)!.Value,
                    Amount = payment.Amount,
                });
            }
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToInvoiceModelAsync(invoice, cancellationToken);
        }
    }

    /// <summary>Sends a draft to its client, which freezes it; or sends a fresh link to an invoice that is out</summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record SendInvoiceCommand(Guid InvoiceId) : IRequest<InvoiceModel>;

    public class SendInvoiceCommandHandler(ElysianContext context, IEmailService emailService, ITenantSettings<ResendSettings> resendSettings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider) : IRequestHandler<SendInvoiceCommand, InvoiceModel>
    {
        public const string Withdrawn = "This invoice was withdrawn. Make a new one to send.";

        public async Task<InvoiceModel> Handle(SendInvoiceCommand request, CancellationToken cancellationToken)
        {
            var invoice = await context.InvoiceAsync(request.InvoiceId, cancellationToken);
            var site = await context.PrimaryUrlAsync(cancellationToken) ?? throw new ConflictException(SendContractCommandHandler.NoAddress);
            var payments = await context.PaymentsAsync(invoice.InvoiceId, cancellationToken);
            var now = timeProvider.GetUtcNow();
            var siteName = multiTenantContextAccessor.SiteName();

            if (invoice.Status == InvoiceStatuses.Void)
            {
                throw new ConflictException(Withdrawn);
            }
            if (invoice.Status == InvoiceStatuses.Draft)
            {
                if (Invoices.SendProblem(invoice.Total, payments) is { } problem)
                {
                    throw new ConflictException(problem);
                }
                var contact = await context.StudioContacts.AsNoTracking().FirstOrDefaultAsync(c => c.ContactId == invoice.ContactId, cancellationToken)
                    ?? throw new ConflictException(CreateContractCommandHandler.NoContact);
                invoice.ClientName = contact.Name;
                invoice.ClientEmail = contact.Email;
                invoice.SentAt = now;
                invoice.Status = InvoiceStatuses.Sent;
            }

            var token = context.NewLink(ClientLinkKinds.Invoice, invoice.InvoiceId, now.AddDays(Invoice.DaysLinkWorks));
            var next = payments.Where(p => p.PaidAt == null).OrderBy(p => p.DueOn).FirstOrDefault();
            var owed = invoice.Total - Invoices.PaidOf(payments);
            var due = next == null ? "It is paid in full. Thank you."
                : payments.Count == 1 ? $"{StudioEmails.Money(next.Amount)} is due on {StudioEmails.Day(next.DueOn)}."
                : $"{StudioEmails.Money(owed)} is still to pay. The next payment, {StudioEmails.Money(next.Amount)}, is due on {StudioEmails.Day(next.DueOn)}.";
            // Sent before anything is saved: an invoice whose email never left is still a draft
            await emailService.SendAsync(StudioEmails.Build(invoice.ClientEmail!, $"Invoice {invoice.Number} from {siteName}",
                $"Hi {StudioEmails.FirstName(invoice.ClientName!)},\n\nHere is your invoice from {siteName}: {invoice.Title}, for {StudioEmails.Money(invoice.Total)}.\n\n{due}",
                new EmailButton("See the invoice", $"{site}{Invoices.PagePath}#{token}"), await context.OwnerAddressAsync(resendSettings.Value, cancellationToken),
                "The link is only for you. Please don't forward it."), cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToInvoiceModelAsync(invoice, cancellationToken);
        }
    }

    /// <summary>
    /// Records that one payment of an invoice was paid, or takes that back. This is the photographer's own
    /// record of money that reached them some other way; nothing is charged.
    /// </summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record RecordInvoicePaymentCommand(Guid InvoiceId, Guid PaymentId, bool Paid, string? Method, string? Note) : IRequest<InvoiceModel>;

    public class RecordInvoicePaymentCommandValidator : AbstractValidator<RecordInvoicePaymentCommand>
    {
        public RecordInvoicePaymentCommandValidator()
        {
            RuleFor(v => v.Method).Must(m => InvoicePaymentMethods.All.Contains(m)).When(v => v.Paid).WithMessage("Say how it was paid.");
            RuleFor(v => v.Note).Must(n => (n?.Trim().Length ?? 0) <= InvoicePayment.MaxNoteLength).WithMessage($"Keep the note to {InvoicePayment.MaxNoteLength} characters.");
        }
    }

    public class RecordInvoicePaymentCommandHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<RecordInvoicePaymentCommand, InvoiceModel>
    {
        public const string NotOut = "Payments are recorded on an invoice once it has been sent.";

        public async Task<InvoiceModel> Handle(RecordInvoicePaymentCommand request, CancellationToken cancellationToken)
        {
            var invoice = await context.InvoiceAsync(request.InvoiceId, cancellationToken);
            if (invoice.Status is not (InvoiceStatuses.Sent or InvoiceStatuses.Paid))
            {
                throw new ConflictException(NotOut);
            }
            var payments = await context.PaymentsAsync(invoice.InvoiceId, cancellationToken);
            var payment = payments.FirstOrDefault(p => p.PaymentId == request.PaymentId) ?? throw new NotFoundException(Invoices.NotFound);
            var now = timeProvider.GetUtcNow();

            // Recording the same thing twice changes nothing, the time it was first recorded included
            if (request.Paid)
            {
                payment.PaidAt ??= now;
                payment.Method = request.Method;
                payment.Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
            }
            else
            {
                payment.PaidAt = null;
                payment.Method = null;
                payment.Note = null;
            }

            var allPaid = payments.All(p => p.PaidAt != null);
            invoice.Status = allPaid ? InvoiceStatuses.Paid : InvoiceStatuses.Sent;
            invoice.PaidAt = allPaid ? invoice.PaidAt ?? now : null;
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToInvoiceModelAsync(invoice, cancellationToken);
        }
    }

    /// <summary>Withdraws an invoice that is out and not fully paid. Its link stops working and its reminders stop.</summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record VoidInvoiceCommand(Guid InvoiceId) : IRequest<InvoiceModel>;

    public class VoidInvoiceCommandHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<VoidInvoiceCommand, InvoiceModel>
    {
        public const string NotOut = "Only an invoice that has been sent and isn't fully paid can be withdrawn.";

        public async Task<InvoiceModel> Handle(VoidInvoiceCommand request, CancellationToken cancellationToken)
        {
            var invoice = await context.InvoiceAsync(request.InvoiceId, cancellationToken);
            if (invoice.Status != InvoiceStatuses.Sent)
            {
                throw new ConflictException(NotOut);
            }
            invoice.Status = InvoiceStatuses.Void;
            invoice.VoidedAt = timeProvider.GetUtcNow();
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToInvoiceModelAsync(invoice, cancellationToken);
        }
    }

    /// <summary>Deletes a draft, or a withdrawn invoice nothing was paid on. Anything with money recorded against it is kept.</summary>
    [Authorize(Policy = PolicyNames.ClientDelete)]
    public record DeleteInvoiceCommand(Guid InvoiceId) : IRequest<bool>;

    public class DeleteInvoiceCommandHandler(ElysianContext context) : IRequestHandler<DeleteInvoiceCommand, bool>
    {
        public const string Kept = "An invoice that is out, paid, or has a payment recorded is kept.";

        public async Task<bool> Handle(DeleteInvoiceCommand request, CancellationToken cancellationToken)
        {
            var invoice = await context.InvoiceAsync(request.InvoiceId, cancellationToken);
            var payments = await context.PaymentsAsync(invoice.InvoiceId, cancellationToken);
            if (invoice.Status is not (InvoiceStatuses.Draft or InvoiceStatuses.Void) || payments.Any(p => p.PaidAt != null))
            {
                throw new ConflictException(Kept);
            }
            context.ClientLinks.RemoveRange(await context.ClientLinks.Where(l => l.Kind == ClientLinkKinds.Invoice && l.RefId == invoice.InvoiceId).ToListAsync(cancellationToken));
            context.InvoicePayments.RemoveRange(payments);
            context.Invoices.Remove(invoice);
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
    }

    // ---- The client's side. No sign-in: the link's token is the key, and it opens one invoice.

    /// <summary>The invoice a link opens. The first look is noted.</summary>
    public record OpenClientInvoiceCommand(string? Token) : IRequest<ClientInvoiceModel>
    {
        public override string ToString() => nameof(OpenClientInvoiceCommand);
    }

    public class OpenClientInvoiceCommandHandler(ElysianContext context, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider)
        : IRequestHandler<OpenClientInvoiceCommand, ClientInvoiceModel>
    {
        public const string Gone = "This link has expired or the invoice was withdrawn. Ask for a new one.";

        public async Task<ClientInvoiceModel> Handle(OpenClientInvoiceCommand request, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var id = await context.LinkedAsync(ClientLinkKinds.Invoice, request.Token, now, cancellationToken) ?? throw new NotFoundException(Gone);
            var invoice = await context.Invoices.FirstOrDefaultAsync(i => i.InvoiceId == id, cancellationToken);
            if (invoice == null || invoice.Status is InvoiceStatuses.Draft or InvoiceStatuses.Void)
            {
                throw new NotFoundException(Gone);
            }
            if (invoice.ViewedAt == null)
            {
                invoice.ViewedAt = now;
                await context.SaveChangesAsync(cancellationToken);
            }
            return await context.ToClientInvoiceAsync(invoice, multiTenantContextAccessor.SiteName(), cancellationToken);
        }
    }

    public static class ClientInvoices
    {
        public static async Task<ClientInvoiceModel> ToClientInvoiceAsync(this ElysianContext context, Invoice invoice, string siteName, CancellationToken cancellationToken)
        {
            var payments = await context.PaymentsAsync(invoice.InvoiceId, cancellationToken);
            return new ClientInvoiceModel(siteName, invoice.Number, invoice.Title, invoice.Status, invoice.ClientName!, invoice.Notes, Invoices.LinesOf(invoice),
                [.. payments.Select(p => new ClientInvoicePaymentModel(Invoices.Day(p.DueOn), p.Amount, p.PaidAt != null))], invoice.Total, Invoices.PaidOf(payments), invoice.SentAt);
        }
    }
}
