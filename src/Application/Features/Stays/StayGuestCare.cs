using System.Globalization;
using Elysian.Application.Exceptions;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Stays
{
    /// <summary>What a guest needs at the place, on their own page</summary>
    /// <param name="DoorCode">Only from two days before check-in, and only once the stay is paid for</param>
    /// <param name="CodesFrom">"Wednesday, January 6 at 3 PM": when the door code and the wifi password show, while they don't yet; null when there are none, or they show already</param>
    /// <param name="WaitsForPayment">How to get in is held back until the stay is paid for</param>
    public sealed record StayGuestPlaceModel(string? EntryMethod, string? CheckInUntil, string? DoorCode, string? WifiName, string? WifiPassword, string? CodesFrom,
        bool WaitsForPayment, StayGuide? Guide, IReadOnlyList<string>? CheckoutTasks, string? ArrivingAt)
    {
        public override string ToString() => nameof(StayGuestPlaceModel);
    }

    /// <summary>When a guest is shown how to get in. One rule, for their page, the email about it and the owner's view.</summary>
    public static class StayArrivals
    {
        /// <summary>The door code and the wifi password show this long before check-in, on the property's own clock</summary>
        public const int HoursBefore = 48;

        private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

        public static DateTime OpensAt(StayBooking booking, StayProperty property) => booking.CheckIn.ToDateTime(property.CheckInTime).AddHours(-HoursBefore);

        /// <summary>"Wednesday, January 6 at 3 PM"</summary>
        public static string When(DateTime at) => $"{at.ToString("dddd, MMMM d", English)} at {StayDetails.Hour(TimeOnly.FromDateTime(at))}";

        /// <summary>
        /// Whether everything that was asked for when the stay was agreed is paid. What the owner added later
        /// never keeps a guest out of a place they have paid for.
        /// </summary>
        /// <param name="hostArranges">The site can't take a card, so a security deposit is the host's own affair</param>
        public static bool PaidUp(StayBooking booking, bool hostArranges = false) => booking.NetPaidCents() >= booking.TotalCents - booking.LaterCents
            && (hostArranges || booking.DepositPaidCents >= booking.SecurityDepositCents);

        public static bool CodesOpen(StayBooking booking, StayProperty property, TimeProvider timeProvider)
        {
            var now = property.Now(timeProvider);
            return booking.Status == StayBookingStatuses.Confirmed && now >= OpensAt(booking, property) && DateOnly.FromDateTime(now) <= booking.CheckOut;
        }

        public static StayGuestPlaceModel PlaceFor(StayBooking booking, StayProperty property, bool paidUp, TimeProvider timeProvider)
        {
            var code = booking.DoorCode ?? property.DoorCode;
            var secrets = code != null || property.WifiPassword != null;
            var open = paidUp && CodesOpen(booking, property, timeProvider);
            var guide = property.Guide();
            return new StayGuestPlaceModel(StayDetails.EntryMethods.FirstOrDefault(m => m.Key == property.EntryMethod)?.Name,
                property.CheckInUntil is { } until ? PublishedStayProperties.Clock(until) : null, open ? code : null,
                paidUp ? property.WifiName : null, open ? property.WifiPassword : null, secrets && paidUp && !open ? When(OpensAt(booking, property)) : null,
                !paidUp && (secrets || property.CheckInInstructions != null || !guide.Empty), paidUp && !guide.Empty ? guide : null,
                paidUp && property.CheckoutTasks() is { Count: > 0 } tasks ? tasks : null, booking.ArrivingAt is { } at ? PublishedStayProperties.Clock(at) : null);
        }
    }

    // ---- Messages

    /// <param name="Body">Whoever wrote it, plain text: encoded wherever it is shown</param>
    /// <param name="Emailed">The email about it left</param>
    public sealed record StayMessageModel(Guid Id, bool FromGuest, string Body, DateTimeOffset SentAt, DateTimeOffset? ReadAt, bool Emailed)
    {
        public override string ToString() => $"{nameof(StayMessageModel)} {{ Id = {Id} }}";
    }

    public static class StayMessages
    {
        /// <summary>A guest can write this many in a day about one stay: more is a mistake or a machine</summary>
        public const int MostADay = 20;
        public const int MostShown = 200;
        public const int DaysAfter = 30;
        public const string TooMany = "You have sent a lot of messages today. Please call or email your host instead.";
        public const string Closed = "This booking is over, so messages are closed. Please get in touch with your host another way.";
        public const string NoEmail = "This stay has no email address for its guest, so there is nowhere to send a message.";

        /// <summary>While a stay is alive, and for a month after the guest leaves</summary>
        public static bool CanWrite(StayBooking booking, DateOnly today) =>
            StayBookingStatuses.HasNights.Contains(booking.Status) && booking.Status != StayBookingStatuses.Held && today <= booking.CheckOut.AddDays(DaysAfter);

        public static async Task<IReadOnlyList<StayMessageModel>> StayMessagesAsync(this ElysianContext context, Guid bookingId, CancellationToken cancellationToken) =>
            [.. (await context.StayMessages.AsNoTracking().Where(m => m.StayBookingId == bookingId).OrderByDescending(m => m.SentAt).Take(MostShown).ToListAsync(cancellationToken))
                .OrderBy(m => m.SentAt).Select(m => new StayMessageModel(m.StayMessageId, m.FromGuest, m.Body, m.SentAt, m.ReadAt, m.Emailed))];

        internal static void Body<T>(IRuleBuilderInitial<T, string?> rule) => rule
            .Must(b => StayProperties.CleanText(b) != null).WithMessage("Write a message first.")
            .Must(b => (StayProperties.CleanText(b)?.Length ?? 0) <= StayMessage.MaxBodyLength).WithMessage($"A message must be {StayMessage.MaxBodyLength:N0} characters or fewer.");
    }

    /// <summary>The owner writes to a guest. It is kept with the stay and emailed.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SendStayMessageCommand(Guid Id, string? Body) : IRequest<StayReservationModel>
    {
        public override string ToString() => $"{nameof(SendStayMessageCommand)} {{ Id = {Id} }}";
    }

    public class SendStayMessageCommandValidator : AbstractValidator<SendStayMessageCommand>
    {
        public SendStayMessageCommandValidator() => StayMessages.Body(RuleFor(v => v.Body));
    }

    public class SendStayMessageCommandHandler(ElysianContext context, StayPayments payments, StayReservations reservations, TimeProvider timeProvider) : IRequestHandler<SendStayMessageCommand, StayReservationModel>
    {
        public async Task<StayReservationModel> Handle(SendStayMessageCommand request, CancellationToken cancellationToken)
        {
            var booking = await context.StayBookingAsync(request.Id, cancellationToken);
            if (booking.GuestEmail == null)
            {
                throw new ConflictException(StayMessages.NoEmail);
            }
            var message = new StayMessage { StayMessageId = Guid.NewGuid(), StayBookingId = booking.StayBookingId, Body = StayProperties.CleanText(request.Body)!, SentAt = timeProvider.GetUtcNow() };
            context.StayMessages.Add(message);
            await context.SaveChangesAsync(cancellationToken);
            // Kept first: one that can't be emailed is still on the guest's page, and the owner is shown that it didn't go
            message.Emailed = await payments.TellAsync(booking, (stay, link) => StayEmails.GuestMessage(stay, link, message.Body, payments.MailSettings), null, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            return await reservations.ModelAsync(booking, cancellationToken);
        }
    }

    /// <summary>The owner has the conversation open: the guest's messages are read</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record ReadStayMessagesCommand(Guid Id) : IRequest;

    public class ReadStayMessagesCommandHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<ReadStayMessagesCommand>
    {
        public async Task Handle(ReadStayMessagesCommand request, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            (await context.StayMessages.Where(m => m.StayBookingId == request.Id && m.FromGuest && m.ReadAt == null).ToListAsync(cancellationToken)).ForEach(m => m.ReadAt = now);
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>Public, anonymous: a guest with the key to their booking writes to their host. Hosts should also rate limit the endpoint per client.</summary>
    public record WriteToStayHostCommand(string? Token, string? Body) : IRequest<StayGuestBookingModel>
    {
        // The key and the guest's words stay out of request logging
        public override string ToString() => nameof(WriteToStayHostCommand);
    }

    public class WriteToStayHostCommandValidator : AbstractValidator<WriteToStayHostCommand>
    {
        public WriteToStayHostCommandValidator() => StayMessages.Body(RuleFor(v => v.Body));
    }

    public class WriteToStayHostCommandHandler(ElysianContext context, StayPayments payments, StayRequests requests, TimeProvider timeProvider) : IRequestHandler<WriteToStayHostCommand, StayGuestBookingModel>
    {
        public async Task<StayGuestBookingModel> Handle(WriteToStayHostCommand request, CancellationToken cancellationToken)
        {
            var booking = await context.StayByTokenAsync(request.Token, cancellationToken);
            if (!StayMessages.CanWrite(booking, await requests.TodayAsync(booking, cancellationToken)))
            {
                throw new ConflictException(StayMessages.Closed);
            }
            var now = timeProvider.GetUtcNow();
            var since = now.AddDays(-1);
            if (await context.StayMessages.CountAsync(m => m.StayBookingId == booking.StayBookingId && m.FromGuest && m.SentAt >= since, cancellationToken) >= StayMessages.MostADay)
            {
                throw new ConflictException(StayMessages.TooMany);
            }
            var message = new StayMessage { StayMessageId = Guid.NewGuid(), StayBookingId = booking.StayBookingId, FromGuest = true, Body = StayProperties.CleanText(request.Body)!, SentAt = now };
            context.StayMessages.Add(message);
            await context.SaveChangesAsync(cancellationToken);
            message.Emailed = await payments.TellAsync(booking, null, (stay, to) => StayEmails.OwnerMessage(stay, message.Body, to, payments.MailSettings), cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            return await payments.GuestModelAsync(booking, null, cancellationToken);
        }
    }

    /// <summary>Public, anonymous: a guest says when they will be there</summary>
    /// <param name="Time">"16:30"; null to take it back</param>
    public record SetStayArrivingCommand(string? Token, string? Time) : IRequest<StayGuestBookingModel>
    {
        public override string ToString() => nameof(SetStayArrivingCommand);
    }

    public class SetStayArrivingCommandValidator : AbstractValidator<SetStayArrivingCommand>
    {
        public SetStayArrivingCommandValidator() =>
            RuleFor(v => v.Time).Must(t => string.IsNullOrEmpty(t) || StayProperties.Clock(t) != null).WithMessage("Choose the time you expect to arrive.");
    }

    public class SetStayArrivingCommandHandler(ElysianContext context, StayPayments payments, StayRequests requests) : IRequestHandler<SetStayArrivingCommand, StayGuestBookingModel>
    {
        public const string NotNow = "This booking isn't confirmed, or has begun already.";

        public async Task<StayGuestBookingModel> Handle(SetStayArrivingCommand request, CancellationToken cancellationToken)
        {
            var booking = await context.StayByTokenAsync(request.Token, cancellationToken);
            if (booking.Status != StayBookingStatuses.Confirmed || await requests.TodayAsync(booking, cancellationToken) > booking.CheckIn)
            {
                throw new ConflictException(NotNow);
            }
            booking.ArrivingAt = StayProperties.Clock(request.Time);
            await context.SaveChangesAsync(cancellationToken);
            return await payments.GuestModelAsync(booking, null, cancellationToken);
        }
    }

    /// <summary>The owner gives one stay its own door code, or takes it back. The guest sees it in place of the property's.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SetStayDoorCodeCommand(Guid Id, string? DoorCode) : IRequest<StayReservationModel>
    {
        public override string ToString() => $"{nameof(SetStayDoorCodeCommand)} {{ Id = {Id} }}";
    }

    public class SetStayDoorCodeCommandValidator : AbstractValidator<SetStayDoorCodeCommand>
    {
        public SetStayDoorCodeCommandValidator() => StayPropertyRules.Line(RuleFor(v => v.DoorCode), 60, "The door code");
    }

    public class SetStayDoorCodeCommandHandler(ElysianContext context, StayReservations reservations) : IRequestHandler<SetStayDoorCodeCommand, StayReservationModel>
    {
        public async Task<StayReservationModel> Handle(SetStayDoorCodeCommand request, CancellationToken cancellationToken)
        {
            var booking = await context.StayBookingAsync(request.Id, cancellationToken);
            booking.DoorCode = Testimonials.SiteTestimonials.CleanLine(request.DoorCode);
            await context.SaveChangesAsync(cancellationToken);
            return await reservations.ModelAsync(booking, cancellationToken);
        }
    }

    // ---- The hour's work

    /// <summary>What a stays site does by itself every hour beyond payments: each part finds what is still to do, so one missed or run twice does no harm</summary>
    public class StaySweeps(ElysianContext context, StayPayments payments, StayChanges changes, StayCleans cleans, StayReviewWork reviews, TimeProvider timeProvider)
    {
        public IReadOnlyList<(string What, Func<CancellationToken, Task<int>> Part)> Parts =>
        [
            ("changes ran out", changes.ExpireAsync),
            ("late payments returned", payments.ReturnLateChangesAsync),
            ("told how to get in", TellArrivingAsync),
            ("properties' free nights checked", LayGapsAsync),
            ("cleans seen to", cleans.SyncAsync),
            ("asked for a review", reviews.AskAsync),
            ("reviews put on the site", reviews.ShowAsync),
        ];

        /// <summary>Tells each guest arriving within two days that how to get in is on their page, once. One who hasn't paid is told when they have.</summary>
        public async Task<int> TellArrivingAsync(CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var day = DateOnly.FromDateTime(now.UtcDateTime);
            var (from, to) = (day.AddDays(-2), day.AddDays(4));
            var soon = await context.StayBookings
                .Where(b => b.Status == StayBookingStatuses.Confirmed && b.GuestEmail != null && b.ArrivalToldAt == null && b.CheckIn >= from && b.CheckIn <= to)
                .OrderBy(b => b.CheckIn).Take(200).ToListAsync(cancellationToken);
            var told = 0;
            foreach (var booking in soon)
            {
                if (await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.StayPropertyId == booking.StayPropertyId, cancellationToken) is not { } property
                    || property.Today(timeProvider) > booking.CheckIn || !StayArrivals.CodesOpen(booking, property, timeProvider) || !StayArrivals.PaidUp(booking))
                {
                    continue;
                }
                var hasCodes = booking.DoorCode != null || property.DoorCode != null || property.WifiPassword != null;
                if ((!hasCodes && property.CheckInInstructions == null && property.Guide().Empty) || await Sites.SiteAddress.PrimaryUrlAsync(context, cancellationToken) == null)
                {
                    // Nothing to show them yet, or nowhere to show it
                    continue;
                }
                // Marked first, so a run cut short and run again doesn't write twice
                booking.ArrivalToldAt = now;
                try
                {
                    await context.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    await context.Entry(booking).ReloadAsync(cancellationToken);
                    continue;
                }
                await payments.TellAsync(booking, (stay, link) => StayEmails.GuestArriving(stay, link!, hasCodes, payments.MailSettings), null, cancellationToken);
                told++;
            }
            return told;
        }

        private async Task<int> LayGapsAsync(CancellationToken cancellationToken)
        {
            foreach (var property in await context.StayProperties.Where(p => p.GapNights > 0).ToListAsync(cancellationToken))
            {
                await context.LayGapsAsync(property, timeProvider, cancellationToken);
            }
            return 0;
        }
    }
}
