using System.Text.Json;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.Sites;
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

namespace Elysian.Application.Features.Invoices
{
    [Authorize(Policy = PolicyNames.ClientRead)]
    public record GetInvoicesQuery : IRequest<InvoicesModel>;

    /// <param name="online">Left out on a host that takes no payments: no test invoice can then be made</param>
    public class GetInvoicesQueryHandler(ElysianContext context, InvoicePayments? online = null) : IRequestHandler<GetInvoicesQuery, InvoicesModel>
    {
        public async Task<InvoicesModel> Handle(GetInvoicesQuery request, CancellationToken cancellationToken) =>
            await context.ToInvoicesModelAsync(cancellationToken) with { CanTest = online != null && await online.CanTestAsync(cancellationToken) };
    }

    [Authorize(Policy = PolicyNames.ClientRead)]
    public record GetInvoiceQuery(Guid InvoiceId) : IRequest<InvoiceModel>;

    public class GetInvoiceQueryHandler(ElysianContext context,
        ITenantSettings<BookingSettings>? bookingSettings = null, InvoicePayments? online = null,
        ILogger<GetInvoiceQueryHandler>? logger = null) : IRequestHandler<GetInvoiceQuery, InvoiceModel>
    {
        public async Task<InvoiceModel> Handle(GetInvoiceQuery request, CancellationToken cancellationToken)
        {
            var invoice = await context.InvoiceAsync(request.InvoiceId, cancellationToken);
            if (online != null && invoice.Status == InvoiceStatuses.Sent)
            {
                try
                {
                    // A client may have paid a moment ago: the photographer looking is a reason to ask Stripe
                    await online.SettleAsync(invoice, await context.PaymentsAsync(invoice.InvoiceId, cancellationToken), cancellationToken);
                }
                catch (PaymentGatewayException ex)
                {
                    logger?.LogWarning(ex, "Stripe couldn't be asked about an invoice its owner opened");
                }
            }
            if (online != null && invoice.Status is InvoiceStatuses.Sent or InvoiceStatuses.Paid)
            {
                // A refund is made in Stripe, and Stripe's word that one was made may never have arrived
                await online.CheckRefundsAsync(invoice.InvoiceId, cancellationToken);
            }
            return await context.ToInvoiceModelAsync(invoice, cancellationToken, StudioEmails.Zone(bookingSettings?.Value)).WithOnlineAsync(online, cancellationToken);
        }
    }

    /// <summary>
    /// Every payment recorded as paid, on any invoice, as a CSV file for the photographer's own books:
    /// the oldest first, with the day it was paid in the site's time zone.
    /// </summary>
    [Authorize(Policy = PolicyNames.ClientRead)]
    public record GetInvoicePaymentsFileQuery : IRequest<InvoicePaymentsFileModel>;

    public class GetInvoicePaymentsFileQueryHandler(ElysianContext context, TimeProvider timeProvider,
        ITenantSettings<BookingSettings>? bookingSettings = null) : IRequestHandler<GetInvoicePaymentsFileQuery, InvoicePaymentsFileModel>
    {
        public const int MostExported = 5000;
        public static readonly string[] Columns = ["Paid on", "Invoice", "Client", "Email", "For", "Amount", "How", "Note", "Refunded"];

        public static string Dollars(long cents) => (cents / 100m).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

        public static string How(string? method) => method switch
        {
            InvoicePaymentMethods.Online => "Card, on the site",
            InvoicePaymentMethods.Deposit => "Deposit, paid at booking",
            InvoicePaymentMethods.Bank => "Bank transfer",
            InvoicePaymentMethods.Cash => "Cash",
            InvoicePaymentMethods.Card => "Card",
            InvoicePaymentMethods.Check => "Check",
            _ => "Other",
        };

        public async Task<InvoicePaymentsFileModel> Handle(GetInvoicePaymentsFileQuery request, CancellationToken cancellationToken)
        {
            var zone = StudioEmails.Zone(bookingSettings?.Value) ?? TimeZoneInfo.Utc;
            var rows = await (
                from payment in context.InvoicePayments.AsNoTracking()
                join invoice in context.Invoices.AsNoTracking() on payment.InvoiceId equals invoice.InvoiceId
                // The owner's own books: a test invoice was never money
                where payment.PaidAt != null && invoice.Status != InvoiceStatuses.Draft && !invoice.IsTest
                orderby payment.PaidAt
                select new { payment.PaymentId, payment.PaidAt, payment.Amount, payment.Method, payment.Note, invoice.Number, invoice.Title, invoice.ClientName, invoice.ClientEmail })
                .Take(MostExported).ToListAsync(cancellationToken);
            var refunds = (await context.InvoiceCheckouts.AsNoTracking()
                    .Where(c => c.Status == InvoiceCheckoutStatuses.Paid && c.RefundedCents != null)
                    .Select(c => new { c.PaymentId, c.RefundedCents }).ToListAsync(cancellationToken))
                .GroupBy(c => c.PaymentId).ToDictionary(g => g.Key, g => g.Sum(c => c.RefundedCents ?? 0));

            var text = new System.Text.StringBuilder();
            text.Append(string.Join(',', Columns.Select(c => context.InvoiceWords(c)))).Append("\r\n");
            foreach (var row in rows)
            {
                text.Append(string.Join(',', new[]
                {
                    Invoices.Day(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(row.PaidAt!.Value, zone).Date)),
                    row.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Studio.Commands.StudioContactFiles.Cell(row.ClientName), Studio.Commands.StudioContactFiles.Cell(row.ClientEmail),
                    Studio.Commands.StudioContactFiles.Cell(row.Title), Dollars(row.Amount), Studio.Commands.StudioContactFiles.Cell(How(row.Method)), Studio.Commands.StudioContactFiles.Cell(row.Note),
                    refunds.TryGetValue(row.PaymentId, out var refunded) && refunded > 0 ? Dollars(refunded) : string.Empty,
                })).Append("\r\n");
            }
            return new InvoicePaymentsFileModel($"payments-{timeProvider.GetUtcNow():yyyy-MM-dd}.csv", text.ToString());
        }
    }

    /// <summary>Starts an invoice for one client as a draft, with the next number</summary>
    /// <param name="Test">
    /// A test invoice, for the owner to send to themselves and pay with a test card while the site's payments
    /// are in sandbox. It is for no client (<paramref name="ContactId"/> is not looked at), is numbered apart
    /// from real invoices, and is only ever emailed to the site's own owner.
    /// </param>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record CreateInvoiceCommand(Guid ContactId, Guid? BookingId, string? Title, bool Test = false) : IRequest<InvoiceModel>;

    public class CreateInvoiceCommandValidator : AbstractValidator<CreateInvoiceCommand>
    {
        public CreateInvoiceCommandValidator() =>
            RuleFor(v => v.Title).Must(t => ContractParts.Line(t) is { Length: <= Invoice.MaxTitleLength }).WithMessage($"Say what the invoice is for, in up to {Invoice.MaxTitleLength} characters.");
    }

    public class CreateInvoiceCommandHandler(ElysianContext context,
        ITenantSettings<BookingSettings>? bookingSettings = null, InvoicePayments? online = null) : IRequestHandler<CreateInvoiceCommand, InvoiceModel>
    {
        public async Task<InvoiceModel> Handle(CreateInvoiceCommand request, CancellationToken cancellationToken)
        {
            if (request.Test)
            {
                return await TestAsync(request, cancellationToken);
            }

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
                // is refused by the unique index and the person tries again. Test invoices are counted apart.
                Number = (await context.Invoices.Where(i => !i.IsTest).MaxAsync(i => (int?)i.Number, cancellationToken) ?? 0) + 1,
                ContactId = contact.ContactId,
                BookingId = request.BookingId,
                Title = ContractParts.Line(request.Title)!,
                LinesJson = "[]",
                Status = InvoiceStatuses.Draft,
            };
            await ShopInvoices.StartAsync(context, invoice, cancellationToken);
            context.Invoices.Add(invoice);
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToInvoiceModelAsync(invoice, cancellationToken, StudioEmails.Zone(bookingSettings?.Value)).WithOnlineAsync(online, cancellationToken);
        }

        /// <summary>
        /// A test invoice. Only while the site's payments are in sandbox and the sandbox is there to pay it in:
        /// one made at any other time could only confuse. It belongs to no client and to no booking.
        /// </summary>
        private async Task<InvoiceModel> TestAsync(CreateInvoiceCommand request, CancellationToken cancellationToken)
        {
            if (online == null || !await online.CanTestAsync(cancellationToken))
            {
                throw new ConflictException(InvoicePayments.NotInSandbox);
            }

            var invoice = new Invoice
            {
                InvoiceId = Guid.NewGuid(),
                Number = (await context.Invoices.Where(i => i.IsTest).MaxAsync(i => (int?)i.Number, cancellationToken) ?? 0) + 1,
                IsTest = true,
                ContactId = Guid.Empty,
                ClientName = context.InvoiceWords(InvoicePayments.TestClientName),
                Title = ContractParts.Line(request.Title)!,
                LinesJson = "[]",
                Status = InvoiceStatuses.Draft,
            };
            await ShopInvoices.StartAsync(context, invoice, cancellationToken);
            context.Invoices.Add(invoice);
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToInvoiceModelAsync(invoice, cancellationToken, StudioEmails.Zone(bookingSettings?.Value)).WithOnlineAsync(online, cancellationToken);
        }
    }

    /// <summary>
    /// A new draft that says what another invoice does: for the same client, with its lines and its plan and
    /// nothing paid. How an invoice that was sent is put right: it is withdrawn, and its copy changed and sent.
    /// </summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record CopyInvoiceCommand(Guid InvoiceId) : IRequest<InvoiceModel>;

    public class CopyInvoiceCommandHandler(ElysianContext context,
        ITenantSettings<BookingSettings>? bookingSettings = null, InvoicePayments? online = null) : IRequestHandler<CopyInvoiceCommand, InvoiceModel>
    {
        public async Task<InvoiceModel> Handle(CopyInvoiceCommand request, CancellationToken cancellationToken)
        {
            var from = await context.InvoiceAsync(request.InvoiceId, cancellationToken);
            if (from.IsTest ? online == null || !await online.CanTestAsync(cancellationToken) : !await context.StudioContacts.AnyAsync(c => c.ContactId == from.ContactId, cancellationToken))
            {
                throw new ConflictException(from.IsTest ? InvoicePayments.NotInSandbox : CreateContractCommandHandler.NoContact);
            }
            var test = from.IsTest;
            var copy = new Invoice
            {
                InvoiceId = Guid.NewGuid(),
                Number = (await context.Invoices.Where(i => i.IsTest == test).MaxAsync(i => (int?)i.Number, cancellationToken) ?? 0) + 1,
                IsTest = test, ContactId = from.ContactId, BookingId = from.BookingId, ClientName = test ? from.ClientName : null,
                Title = from.Title, Notes = from.Notes, LinesJson = from.LinesJson, Total = from.Total, TaxBasisPoints = from.TaxBasisPoints, Status = InvoiceStatuses.Draft,
                TaxRate = from.TaxRate, DiscountCents = from.DiscountCents, DeliveryCents = from.DeliveryCents, DeliveryTaxed = from.DeliveryTaxed,
                BusinessLocationId = from.BusinessLocationId, LocationName = from.LocationName, TimeZone = from.TimeZone, Method = from.Method, ReadyFrom = from.ReadyFrom, ReadyTo = from.ReadyTo,
                AddressLine1 = from.AddressLine1, AddressLine2 = from.AddressLine2, City = from.City, Region = from.Region, PostalCode = from.PostalCode,
            };
            context.Invoices.Add(copy);
            // A deposit paid at booking is the booking's: the copy is offered it afresh, if no other invoice counts it
            foreach (var payment in (await context.PaymentsAsync(from.InvoiceId, cancellationToken)).Where(p => p.Method != InvoicePaymentMethods.Deposit))
            {
                context.InvoicePayments.Add(new InvoicePayment { PaymentId = Guid.NewGuid(), InvoiceId = copy.InvoiceId, Position = payment.Position, DueOn = payment.DueOn, Amount = payment.Amount });
            }
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToInvoiceModelAsync(copy, cancellationToken, StudioEmails.Zone(bookingSettings?.Value)).WithOnlineAsync(online, cancellationToken);
        }
    }

    /// <summary>Changes a draft: its title, its lines and when it is to be paid. An invoice that has been sent can't be changed.</summary>
    /// <param name="Shop">The rest of what a shop's invoice says. Looked at only on a shop's; left out, what was saved before stands.</param>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record UpdateInvoiceCommand(Guid InvoiceId, string? Title, string? Notes, IReadOnlyList<InvoiceLineInput>? Lines, IReadOnlyList<InvoicePaymentInput>? Payments,
        int TaxBasisPoints = 0, ShopInvoiceTerms? Shop = null) : IRequest<InvoiceModel>;

    public class UpdateInvoiceCommandValidator : AbstractValidator<UpdateInvoiceCommand>
    {
        public UpdateInvoiceCommandValidator()
        {
            RuleFor(v => v.Title).Must(t => ContractParts.Line(t) is { Length: <= Invoice.MaxTitleLength }).WithMessage($"Say what the invoice is for, in up to {Invoice.MaxTitleLength} characters.");
            RuleFor(v => v.Notes).Must(n => (n?.Trim().Length ?? 0) <= Invoice.MaxNotesLength).WithMessage($"Keep the note to {Invoice.MaxNotesLength:N0} characters.");
            RuleFor(v => v.TaxBasisPoints).InclusiveBetween(0, Invoice.MaxTaxBasisPoints).WithMessage("Enter a tax rate from 0 to 25 percent.");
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
            RuleFor(v => v.Shop).Custom((shop, validation) =>
            {
                if (ShopInvoices.Problem(shop) is { } problem)
                {
                    validation.AddFailure(problem.Field, problem.Message);
                }
            });
        }
    }

    /// <summary>
    /// Starts a draft invoice for the photos one list holds past the number the gallery includes, at the
    /// gallery's price for an extra. Whoever sent the list becomes a contact if they aren't one. Nothing is
    /// sent: the photographer looks it over, says when it is due and sends it.
    /// </summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record CreateExtrasInvoiceCommand(Guid GalleryId, Guid ListId) : IRequest<InvoiceModel>;

    public class CreateExtrasInvoiceCommandHandler(ElysianContext context, TimeProvider timeProvider,
        ITenantSettings<BookingSettings>? bookingSettings = null, InvoicePayments? online = null) : IRequestHandler<CreateExtrasInvoiceCommand, InvoiceModel>
    {
        public const string NoList = "That list isn't here any more.";
        public const string NoPrice = "This gallery has no price for an extra photo. Set one under its favorites settings.";
        public const string NoExtras = "That list holds no more photos than the gallery includes, so there is nothing to invoice.";
        public const string NoEmail = "The person who made that list gave no email address, so there is nobody to invoice.";

        public async Task<InvoiceModel> Handle(CreateExtrasInvoiceCommand request, CancellationToken cancellationToken)
        {
            // Only this site's: the tenant filter leaves out everyone else's
            var gallery = await context.ClientGalleries.AsNoTracking().FirstOrDefaultAsync(g => g.GalleryId == request.GalleryId, cancellationToken)
                ?? throw new NotFoundException(NoList);
            var list = await context.ClientGalleryFavoriteLists.AsNoTracking()
                .FirstOrDefaultAsync(l => l.GalleryId == gallery.GalleryId && l.ListId == request.ListId, cancellationToken)
                ?? throw new NotFoundException(NoList);
            var favorites = gallery.Favorites;
            if (favorites.ExtraPriceShown is not { } price || favorites.Included is not { } included)
            {
                throw new ConflictException(NoPrice);
            }
            // Photos that still exist, as the photographer's own count of the list has it
            var chosen = await Elysian.Application.Features.ClientGalleries.Queries.ClientGalleryProofingAdmin.ExistingFavorites(context, gallery.GalleryId).CountAsync(f => f.ListId == list.ListId, cancellationToken);
            var extras = Math.Min(chosen - included, Invoice.MaxQuantity);
            if (extras <= 0)
            {
                throw new ConflictException(NoExtras);
            }
            var visitor = await context.ClientGalleryVisitors.AsNoTracking()
                .FirstOrDefaultAsync(v => v.GalleryId == gallery.GalleryId && v.VisitorId == list.VisitorId, cancellationToken);
            if (string.IsNullOrWhiteSpace(visitor?.Email))
            {
                throw new ConflictException(NoEmail);
            }

            var contact = await context.SeeContactAsync(
                new SeenContact(string.IsNullOrWhiteSpace(visitor.Name) ? visitor.Email : visitor.Name, visitor.Email, null, StudioContactSources.Gallery, true, timeProvider.GetUtcNow()),
                cancellationToken);
            var lines = new List<InvoiceLineModel> { new(extras == 1 ? "Extra photo" : "Extra photos", extras, price) };
            var title = ContractParts.Line($"Extra photos: {gallery.Title}") ?? "Extra photos";
            var invoice = new Invoice
            {
                InvoiceId = Guid.NewGuid(),
                Number = (await context.Invoices.Where(i => !i.IsTest).MaxAsync(i => (int?)i.Number, cancellationToken) ?? 0) + 1,
                ContactId = contact.ContactId,
                Title = title.Length > Invoice.MaxTitleLength ? title[..Invoice.MaxTitleLength] : title,
                LinesJson = JsonSerializer.Serialize(lines),
                Total = Invoices.TotalOf(lines),
                Status = InvoiceStatuses.Draft,
            };
            context.Invoices.Add(invoice);
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToInvoiceModelAsync(invoice, cancellationToken, StudioEmails.Zone(bookingSettings?.Value)).WithOnlineAsync(online, cancellationToken);
        }
    }

    public class UpdateInvoiceCommandHandler(ElysianContext context,
        ITenantSettings<BookingSettings>? bookingSettings = null, InvoicePayments? online = null) : IRequestHandler<UpdateInvoiceCommand, InvoiceModel>
    {
        public const string Frozen = "This invoice has been sent, so it can't change. Withdraw it and make a new one.";
        public const string NoDeposit = "There is no deposit to count on this invoice: none was paid for its session, it was given back, or another invoice already counts it.";

        public async Task<InvoiceModel> Handle(UpdateInvoiceCommand request, CancellationToken cancellationToken)
        {
            var invoice = await context.InvoiceAsync(request.InvoiceId, cancellationToken);
            if (invoice.Status != InvoiceStatuses.Draft)
            {
                throw new ConflictException(Frozen);
            }
            var lines = (request.Lines ?? []).Select(l => new InvoiceLineModel(l.Description!.Trim(), l.Quantity, l.UnitAmount, invoice.IsShops() ? l.Taxed != false : null)).ToList();
            invoice.Title = ContractParts.Line(request.Title)!;
            invoice.Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.ReplaceLineEndings("\n").Trim();
            invoice.LinesJson = JsonSerializer.Serialize(lines);
            invoice.TaxBasisPoints = invoice.IsShops() ? 0 : request.TaxBasisPoints;
            if (invoice.IsShops() && request.Shop is { } shop)
            {
                await ShopInvoices.ApplyAsync(context, invoice, shop, lines, cancellationToken);
            }
            invoice.Total = ShopInvoices.SumsOf(lines, invoice).Total;

            // The deposit paid at booking is read from the booking each time: what a browser says it was is never used
            var inputs = request.Payments ?? [];
            BookingDeposit? deposit = null;
            if (inputs.Any(p => p.Deposit))
            {
                deposit = await context.DepositCountedElsewhereAsync(invoice, cancellationToken) ? null : await context.DepositAsync(invoice.BookingId, cancellationToken);
                if (deposit == null)
                {
                    throw new ConflictException(NoDeposit);
                }
            }

            // The plan is written afresh: a draft's payments have nothing recorded against them but the deposit, which is written again
            context.InvoicePayments.RemoveRange(await context.PaymentsAsync(invoice.InvoiceId, cancellationToken));
            var position = 0;
            if (deposit != null)
            {
                context.InvoicePayments.Add(new InvoicePayment
                {
                    PaymentId = Guid.NewGuid(),
                    InvoiceId = invoice.InvoiceId,
                    Position = position++,
                    DueOn = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(deposit.PaidAt, StudioEmails.Zone(bookingSettings?.Value) ?? TimeZoneInfo.Utc).Date),
                    Amount = deposit.Amount,
                    PaidAt = deposit.PaidAt,
                    Method = InvoicePaymentMethods.Deposit,
                });
            }
            foreach (var payment in inputs.Where(p => !p.Deposit).OrderBy(p => Invoices.ParseDay(p.DueOn)))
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
            return await context.ToInvoiceModelAsync(invoice, cancellationToken, StudioEmails.Zone(bookingSettings?.Value)).WithOnlineAsync(online, cancellationToken);
        }
    }

    /// <summary>Sends a draft to its client, which freezes it; or sends a fresh link to an invoice that is out</summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record SendInvoiceCommand(Guid InvoiceId) : IRequest<InvoiceModel>;

    public class SendInvoiceCommandHandler(ElysianContext context, IEmailService emailService, ITenantSettings<ResendSettings> resendSettings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider,
        ITenantSettings<BookingSettings>? bookingSettings = null, InvoicePayments? online = null, Microsoft.Extensions.Options.IOptions<ShopPlatformSettings>? platform = null)
        : IRequestHandler<SendInvoiceCommand, InvoiceModel>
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
                if (invoice.IsTest)
                {
                    // A test invoice goes to the site's own owner and to nobody else, whatever was typed anywhere
                    invoice.ClientName = context.InvoiceWords(InvoicePayments.TestClientName);
                    invoice.ClientEmail = await context.OwnerAddressAsync(resendSettings.Value, cancellationToken) ?? throw new ConflictException(InvoicePayments.NoOwnerAddress);
                }
                else
                {
                    var contact = await context.StudioContacts.AsNoTracking().FirstOrDefaultAsync(c => c.ContactId == invoice.ContactId, cancellationToken)
                        ?? throw new ConflictException(CreateContractCommandHandler.NoContact);
                    invoice.ClientName = contact.Name;
                    invoice.ClientEmail = contact.Email;
                }
                invoice.SentAt = now;
                // An order's own fee, kept as it is today: what the platform asks later changes nothing already sent
                invoice.PlatformFeeBps = invoice.IsShops() && !invoice.IsTest && !Domain.Platforms.SiteSandboxes.IsSandbox(context.TenantInfo as ElysianTenantInfo) ? platform?.Value.Fee ?? 0 : 0;
                // A deposit that covers all of it leaves nothing to pay
                var covered = payments.All(p => p.PaidAt != null);
                invoice.Status = covered ? InvoiceStatuses.Paid : InvoiceStatuses.Sent;
                invoice.PaidAt = covered ? now : null;
            }

            var token = context.NewLink(ClientLinkKinds.Invoice, invoice.InvoiceId, now.AddDays(Invoice.DaysLinkWorks));
            var next = payments.Where(p => p.PaidAt == null).OrderBy(p => p.DueOn).FirstOrDefault();
            var owed = invoice.Total - Invoices.PaidOf(payments);
            var due = next == null ? "It is paid in full. Thank you."
                : payments.Count == 1 ? $"{StudioEmails.Money(next.Amount)} is due on {StudioEmails.Day(next.DueOn)}."
                : $"{StudioEmails.Money(owed)} is still to pay. The next payment, {StudioEmails.Money(next.Amount)}, is due on {StudioEmails.Day(next.DueOn)}.";
            var email = StudioEmails.Build(invoice.ClientEmail!, $"Invoice {invoice.Number} from {siteName}",
                $"Hi {StudioEmails.FirstName(invoice.ClientName!)},\n\nHere is your invoice from {siteName}: {invoice.Title}, for {StudioEmails.Money(invoice.Total)}.{ShopInvoices.WhenLine(invoice)}\n\n{due}",
                new EmailButton("See the invoice", $"{site}{context.PagePath(StudioPartNames.Invoices)}#{token}"), await context.OwnerAddressAsync(resendSettings.Value, cancellationToken),
                "The link is only for you. Please don't forward it.");
            // Sent before anything is saved: an invoice whose email never left is still a draft
            await emailService.SendAsync(invoice.IsTest ? Payments.TestMarks.Mark(email, Payments.TestMarks.InvoiceLine) : email, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToInvoiceModelAsync(invoice, cancellationToken, StudioEmails.Zone(bookingSettings?.Value)).WithOnlineAsync(online, cancellationToken);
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

    public class RecordInvoicePaymentCommandHandler(ElysianContext context, TimeProvider timeProvider,
        ITenantSettings<BookingSettings>? bookingSettings = null, InvoicePayments? online = null) : IRequestHandler<RecordInvoicePaymentCommand, InvoiceModel>
    {
        public const string NotOut = "Payments are recorded on an invoice once it has been sent.";
        public const string PaidOnline = "This payment was made by card on your site. To give it back, refund it in Stripe.";
        public const string PaidAtBooking = "This is the deposit paid when the session was booked. It is given back from the booking, not here.";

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

            // Money that came by card is Stripe's to give back, not a record to take back here
            if (!request.Paid && payment.Method == InvoicePaymentMethods.Online)
            {
                throw new ConflictException(PaidOnline);
            }
            if (!request.Paid && payment.Method == InvoicePaymentMethods.Deposit)
            {
                throw new ConflictException(PaidAtBooking);
            }
            // Paid by card or at booking already: how it was paid is not the photographer's to rewrite
            if (request.Paid && payment.PaidAt != null && payment.Method is InvoicePaymentMethods.Online or InvoicePaymentMethods.Deposit)
            {
                return await context.ToInvoiceModelAsync(invoice, cancellationToken, StudioEmails.Zone(bookingSettings?.Value)).WithOnlineAsync(online, cancellationToken);
            }
            // The client may be on a page paying this very payment: close it first, so it isn't paid twice.
            // If they had just paid, that is what is recorded.
            if (request.Paid && payment.PaidAt == null && online != null
                && await online.ClosePendingAsync(invoice, payments, payment.PaymentId, cancellationToken))
            {
                return await context.ToInvoiceModelAsync(invoice, cancellationToken, StudioEmails.Zone(bookingSettings?.Value)).WithOnlineAsync(online, cancellationToken);
            }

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
            if (request.Paid && online != null)
            {
                await online.PutOnDeskAsync(invoice, cancellationToken);
            }
            return await context.ToInvoiceModelAsync(invoice, cancellationToken, StudioEmails.Zone(bookingSettings?.Value)).WithOnlineAsync(online, cancellationToken);
        }
    }

    /// <summary>Withdraws an invoice that is out and not fully paid. Its link stops working and its reminders stop.</summary>
    /// <param name="Order">What becomes of its order when that has been started, one of <see cref="WithdrawnOrders"/>. One nobody has started is always called off with it.</param>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record VoidInvoiceCommand(Guid InvoiceId, string? Order = null) : IRequest<InvoiceModel>;

    public class VoidInvoiceCommandHandler(ElysianContext context, TimeProvider timeProvider,
        ITenantSettings<BookingSettings>? bookingSettings = null, InvoicePayments? online = null, InvoiceOrders? orders = null, IClaimsPrincipalAccessor? user = null) : IRequestHandler<VoidInvoiceCommand, InvoiceModel>
    {
        public const string NotOut = "Only an invoice that has been sent and isn't fully paid can be withdrawn.";

        public async Task<InvoiceModel> Handle(VoidInvoiceCommand request, CancellationToken cancellationToken)
        {
            var invoice = await context.InvoiceAsync(request.InvoiceId, cancellationToken);
            if (invoice.Status != InvoiceStatuses.Sent)
            {
                throw new ConflictException(NotOut);
            }
            // No page may be left that a client could still pay a withdrawn invoice on. One paid in this
            // very moment is recorded, and if that was the last of it there is nothing left to withdraw.
            if (online != null)
            {
                await online.ClosePendingAsync(invoice, await context.PaymentsAsync(invoice.InvoiceId, cancellationToken), null, cancellationToken);
                if (invoice.Status != InvoiceStatuses.Sent)
                {
                    throw new ConflictException(NotOut);
                }
            }
            if (orders != null)
            {
                await orders.WithdrawAsync(invoice, request.Order, SiteTestimonials.CleanLine(user?.UserName), cancellationToken);
            }
            invoice.Status = InvoiceStatuses.Void;
            invoice.VoidedAt = timeProvider.GetUtcNow();
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Someone started on the order, or finished it, in this moment
                throw new ConflictException(Shop.ShopOrders.ChangedMeanwhile);
            }
            return await context.ToInvoiceModelAsync(invoice, cancellationToken, StudioEmails.Zone(bookingSettings?.Value)).WithOnlineAsync(online, cancellationToken);
        }
    }

    /// <summary>Deletes a draft, or a withdrawn invoice nothing was paid on. Anything with money recorded against it is kept.</summary>
    [Authorize(Policy = PolicyNames.ClientDelete)]
    public record DeleteInvoiceCommand(Guid InvoiceId) : IRequest<bool>;

    public class DeleteInvoiceCommandHandler(ElysianContext context) : IRequestHandler<DeleteInvoiceCommand, bool>
    {
        public const string Kept = "An invoice that is out, paid, or has a payment recorded is kept.";
        public const string HasOrder = "This invoice has an order on the order desk, so it is kept with it.";

        public async Task<bool> Handle(DeleteInvoiceCommand request, CancellationToken cancellationToken)
        {
            var invoice = await context.InvoiceAsync(request.InvoiceId, cancellationToken);
            var payments = await context.PaymentsAsync(invoice.InvoiceId, cancellationToken);
            // The deposit in a plan is the booking's record, not money recorded here
            if (invoice.Status is not (InvoiceStatuses.Draft or InvoiceStatuses.Void) || payments.Any(p => p.PaidAt != null && p.Method != InvoicePaymentMethods.Deposit))
            {
                throw new ConflictException(Kept);
            }
            if (await context.ShopOrders.AnyAsync(o => o.InvoiceId == invoice.InvoiceId, cancellationToken))
            {
                throw new ConflictException(HasOrder);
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

    public class OpenClientInvoiceCommandHandler(ElysianContext context, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider,
        InvoicePayments? online = null, Microsoft.Extensions.Logging.ILogger<OpenClientInvoiceCommandHandler>? logger = null)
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
            var model = await context.ToClientInvoiceAsync(invoice, multiTenantContextAccessor.SiteName(), cancellationToken);
            if (online == null)
            {
                return model;
            }

            var payments = await context.PaymentsAsync(invoice.InvoiceId, cancellationToken);
            try
            {
                // Coming back from paying is opening the invoice again: Stripe is asked, and what it says is shown
                if (invoice.Status == InvoiceStatuses.Sent)
                {
                    await online.SettleAsync(invoice, payments, cancellationToken);
                    model = await context.ToClientInvoiceAsync(invoice, multiTenantContextAccessor.SiteName(), cancellationToken);
                }
            }
            catch (PaymentGatewayException ex)
            {
                // The invoice is still shown as it was last known; the sweep asks again
                logger?.LogWarning(ex, "Stripe couldn't be asked about an invoice a client opened");
            }
            return await online.OfferAsync(model, invoice, payments, cancellationToken);
        }
    }

    public static class ClientInvoices
    {
        public static async Task<ClientInvoiceModel> ToClientInvoiceAsync(this ElysianContext context, Invoice invoice, string siteName, CancellationToken cancellationToken)
        {
            var payments = await context.PaymentsAsync(invoice.InvoiceId, cancellationToken);
            var refunds = await context.RefundsAsync(invoice.InvoiceId, cancellationToken);
            var sums = invoice.SumsOf();
            return new ClientInvoiceModel(siteName, invoice.Number, invoice.Title, invoice.Status, invoice.ClientName!, invoice.Notes, Invoices.LinesOf(invoice),
                [.. payments.Select(p => new ClientInvoicePaymentModel(Invoices.Day(p.DueOn), p.Amount, p.PaidAt != null, refunds.GetValueOrDefault(p.PaymentId),
                    p.Method == InvoicePaymentMethods.Deposit))], invoice.Total, Invoices.PaidOf(payments), invoice.SentAt,
                sums.Subtotal, invoice.TaxBasisPoints, sums.Tax, IsTest: invoice.IsTest, Shop: invoice.ToClientShopModel());
        }
    }
}
