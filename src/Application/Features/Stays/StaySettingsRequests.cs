using Elysian.Application.Features.Booking;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Caching.Memory;
using Newtonsoft.Json.Linq;

namespace Elysian.Application.Features.Stays
{
    /// <summary>How a stays site takes bookings, for the admin app</summary>
    /// <param name="ConfirmMode">One of <see cref="StayConfirmModes"/></param>
    /// <param name="PaySchedule">One of <see cref="StayPaySchedules"/></param>
    /// <param name="CanTakePayments">
    /// The site can take a card payment right now. While it can't, every booking is a request whatever is
    /// chosen here, and the owner arranges payment themselves.
    /// </param>
    /// <param name="AnswerHours">How long the owner has to answer a request</param>
    /// <param name="PayHours">How long an approved guest has to pay</param>
    public sealed record StaySettingsModel(string ConfirmMode, string PaySchedule, int DepositPercent, int BalanceDaysBefore, bool CanTakePayments,
        int MinDepositPercent = StaySettings.MinDepositPercent, int MaxDepositPercent = StaySettings.MaxDepositPercent,
        int MinBalanceDays = StaySettings.MinBalanceDays, int MaxBalanceDays = StaySettings.MaxBalanceDays,
        int AnswerHours = StaySettings.AnswerHours, int PayHours = StaySettings.PayHours)
    {
        public static StaySettingsModel From(StaySettings settings, bool canTakePayments) => new(StayConfirmModes.Normalize(settings.ConfirmMode),
            StayPaySchedules.Normalize(settings.PaySchedule), Math.Clamp(settings.DepositPercent, StaySettings.MinDepositPercent, StaySettings.MaxDepositPercent),
            Math.Clamp(settings.BalanceDaysBefore, StaySettings.MinBalanceDays, StaySettings.MaxBalanceDays), canTakePayments);
    }

    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetStaySettingsQuery : IRequest<StaySettingsModel>;

    /// <param name="payments">Left out on a host that takes no payments</param>
    public class GetStaySettingsQueryHandler(ITenantSettings<StaySettings> settings, StayPayments? payments = null) : IRequestHandler<GetStaySettingsQuery, StaySettingsModel>
    {
        public async Task<StaySettingsModel> Handle(GetStaySettingsQuery request, CancellationToken cancellationToken) =>
            StaySettingsModel.From(settings.Value, payments != null && await payments.CanBookAsync(cancellationToken));
    }

    /// <summary>
    /// Sets how the site takes bookings: whether a guest pays at once or asks first, and whether a stay is
    /// paid for in one part or two. Only an owner may: it decides when the site's guests are charged, and how
    /// much. Stays already made keep the terms they were made under.
    /// </summary>
    [Authorize(Policy = PolicyNames.MemberWrite)]
    public record SaveStaySettingsCommand(string? ConfirmMode, string? PaySchedule, int DepositPercent, int BalanceDaysBefore) : IRequest<StaySettingsModel>;

    public class SaveStaySettingsCommandValidator : AbstractValidator<SaveStaySettingsCommand>
    {
        public SaveStaySettingsCommandValidator()
        {
            RuleFor(v => v.ConfirmMode).Must(m => m is StayConfirmModes.Instant or StayConfirmModes.Request).WithMessage("Choose how a stay is confirmed.");
            RuleFor(v => v.PaySchedule).Must(s => s is StayPaySchedules.Full or StayPaySchedules.Split).WithMessage("Choose when a stay is paid for.");
            // The two numbers are kept whichever way a stay is paid, so they are checked whichever way too
            RuleFor(v => v.DepositPercent).InclusiveBetween(StaySettings.MinDepositPercent, StaySettings.MaxDepositPercent)
                .WithMessage($"The first payment must be between {StaySettings.MinDepositPercent}% and {StaySettings.MaxDepositPercent}% of the total.");
            RuleFor(v => v.BalanceDaysBefore).InclusiveBetween(StaySettings.MinBalanceDays, StaySettings.MaxBalanceDays)
                .WithMessage($"The rest must be due between {StaySettings.MinBalanceDays} and {StaySettings.MaxBalanceDays} days before check-in.");
        }
    }

    /// <param name="payments">Left out on a host that takes no payments</param>
    public class SaveStaySettingsCommandHandler(ElysianContext context, IMemoryCache cache, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        ITenantSettings<StaySettings> settings, StayPayments? payments = null) : IRequestHandler<SaveStaySettingsCommand, StaySettingsModel>
    {
        public async Task<StaySettingsModel> Handle(SaveStaySettingsCommand request, CancellationToken cancellationToken)
        {
            var values = new Dictionary<string, JToken>
            {
                [nameof(StaySettings.ConfirmMode)] = request.ConfirmMode,
                [nameof(StaySettings.PaySchedule)] = request.PaySchedule,
                [nameof(StaySettings.DepositPercent)] = request.DepositPercent,
                [nameof(StaySettings.BalanceDaysBefore)] = request.BalanceDaysBefore,
            };
            await BookingSettingsWriter.WriteSectionAsync(context, cache, multiTenantContextAccessor, StaySettings.SectionName, values,
                "This site's settings for stays can't be read, so nothing was changed.", cancellationToken);

            var saved = TenantSettingsSection.Overlay(settings.Value, new JObject(values.Select(v => new JProperty(v.Key, v.Value))).ToString(), StaySettings.SectionName);
            return StaySettingsModel.From(saved, payments != null && await payments.CanBookAsync(cancellationToken));
        }
    }
}
