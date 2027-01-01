using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.MailingList;
using Elysian.Application.Features.Sites;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.Shop
{
    public static class ShopStockWatches
    {
        /// <summary>Where the link that stops these emails leads: the order page, which every shop's site has and no search engine lists</summary>
        public static string Stop(string site, Guid watch) => $"{site}{ShopLinks.OrderPath}#stop={watch:N}";

        /// <summary>
        /// Which of these things a customer can buy somewhere right now: there are some, nobody counts them, or
        /// orders are taken past nought
        /// </summary>
        public static async Task<HashSet<Guid>> BuyableAsync(this ElysianContext context, IReadOnlyCollection<Guid> variants, DateOnly today, CancellationToken cancellationToken)
        {
            var things = await context.ShopVariants.AsNoTracking().Include(v => v.Item)
                .Where(v => variants.Contains(v.ShopVariantId) && !v.IsHidden && !v.IsSoldOut && v.Item.Status == ShopItemStatuses.Active).ToListAsync(cancellationToken);
            var places = await context.BusinessLocations.AsNoTracking().Where(l => !l.IsHidden).Select(l => l.BusinessLocationId).ToListAsync(cancellationToken);
            var stock = (await context.ShopStock.AsNoTracking().Where(s => variants.Contains(s.ShopVariantId)).ToListAsync(cancellationToken)).ToDictionary(s => (s.ShopVariantId, s.BusinessLocationId));
            bool Here(ShopVariant variant, Guid place)
            {
                if (!variant.Item.TracksStock || stock.GetValueOrDefault((variant.ShopVariantId, place)) is not { } row)
                {
                    return true;
                }
                return row is { NotSold: false, IsSoldOut: false }
                    && (row.Available is null or > 0 || (variant.Item.PastZero(today) != null && variant.Item.RoomPastZero(row.Available.Value) is null or > 0));
            }
            return [.. things.Where(v => places.Any(p => Here(v, p))).Select(v => v.ShopVariantId)];
        }
    }

    /// <summary>A visitor asks to be told when a thing that has run out is back. It is one email, not a mailing list.</summary>
    /// <param name="Website">Honeypot</param>
    public record WatchShopStockCommand(Guid ItemId, Guid VariantId, string? Email, string? TurnstileToken, string? Website) : IRequest<ShopStockWatchModel>
    {
        /// <summary>Caller's IP, passed to the verification provider. Set by the host, never read from the request body.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string? RemoteIp { get; init; }

        public bool IsBot => !string.IsNullOrWhiteSpace(Website);

        // Keeps the address and the single-use token out of request logging
        public override string ToString() => $"{nameof(WatchShopStockCommand)} {{ VariantId = {VariantId}, IsBot = {IsBot} }}";
    }

    /// <summary>The same whether or not the address was waiting already: it tells nobody who asked for what</summary>
    public sealed record ShopStockWatchModel(bool Ok = true);

    public class WatchShopStockCommandValidator : AbstractValidator<WatchShopStockCommand>
    {
        public WatchShopStockCommandValidator()
        {
            When(v => !v.IsBot, () =>
            {
                RuleFor(v => v.Email).Must(e => !string.IsNullOrWhiteSpace(e)).WithMessage("Type your email address.")
                    .MaximumLength(254).WithMessage("That email address is too long.")
                    .EmailAddress().WithMessage("That doesn't look like an email address.");
                RuleFor(v => v.TurnstileToken).NotEmpty().WithMessage(ShopOrders.NotHuman);
            });
        }
    }

    public class WatchShopStockCommandHandler(ElysianContext context, IHumanVerificationService human, TimeProvider clock, ILogger<WatchShopStockCommandHandler> logger)
        : IRequestHandler<WatchShopStockCommand, ShopStockWatchModel>
    {
        public async Task<ShopStockWatchModel> Handle(WatchShopStockCommand request, CancellationToken cancellationToken)
        {
            if (request.IsBot)
            {
                logger.LogInformation("Back in stock request dropped by honeypot");
                return new();
            }
            if (!await human.VerifyAsync(request.TurnstileToken!, request.RemoteIp, cancellationToken))
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.TurnstileToken), ShopOrders.NotHuman)]);
            }
            var known = await context.ShopVariants.AnyAsync(v => v.ShopVariantId == request.VariantId && v.ShopItemId == request.ItemId && !v.IsHidden
                && v.Item.Status == ShopItemStatuses.Active && v.Item.Kind == ShopItemKinds.Good, cancellationToken);
            if (!known || !(await context.ShopSettingAsync(cancellationToken)).TellWhenBack)
            {
                throw new NotFoundException();
            }

            var email = request.Email!.Trim().ToLowerInvariant();
            var now = clock.GetUtcNow();
            var from = now.AddDays(-1);
            if (await context.ShopStockWatches.AnyAsync(w => w.ShopVariantId == request.VariantId && w.Email == email, cancellationToken)
                || await context.ShopStockWatches.CountAsync(w => w.Email == email && w.CreatedAt > from, cancellationToken) >= ShopStockWatch.MaxADay)
            {
                return new();
            }
            context.ShopStockWatches.Add(new ShopStockWatch
            {
                ShopStockWatchId = Guid.NewGuid(), ShopItemId = request.ItemId, ShopVariantId = request.VariantId, Email = email, CreatedAt = now,
            });
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 })
            {
                // Pressed twice: they are waiting already
            }
            return new();
        }
    }

    /// <summary>Someone who was told of one thing wants none of the other emails they asked this shop for. The id is one of theirs, from the link in that email.</summary>
    public record StopShopStockWatchCommand(Guid Id) : IRequest<ShopStockWatchModel>;

    public class StopShopStockWatchCommandHandler(ElysianContext context) : IRequestHandler<StopShopStockWatchCommand, ShopStockWatchModel>
    {
        public async Task<ShopStockWatchModel> Handle(StopShopStockWatchCommand request, CancellationToken cancellationToken)
        {
            var email = await context.ShopStockWatches.Where(w => w.ShopStockWatchId == request.Id && w.ToldAt == null).Select(w => w.Email).FirstOrDefaultAsync(cancellationToken);
            if (email != null)
            {
                context.ShopStockWatches.RemoveRange(await context.ShopStockWatches.Where(w => w.Email == email && w.ToldAt == null).ToListAsync(cancellationToken));
                await context.SaveChangesAsync(cancellationToken);
            }
            return new();
        }
    }

    /// <summary>
    /// Tells people that what they waited for is back. A thing is seen to be back on one run and told of on the
    /// next, so a count put right in between sends nothing. Every quarter of an hour, for a shop somebody waits on.
    /// </summary>
    public record TellShopBackInStockCommand : IRequest<string>;

    public class TellShopBackInStockCommandHandler(ElysianContext context, BookingMailer mailer, ShopPayments payments, IOptions<PlatformEmailSettings> platform, TimeProvider clock)
        : IRequestHandler<TellShopBackInStockCommand, string>
    {
        /// <summary>The most one run sends: a run stays well inside a job's time</summary>
        public const int BatchSize = 40;

        /// <summary>After so many that couldn't be sent in a row, the sender has had enough for now</summary>
        public const int GiveUpAfter = 3;

        /// <summary>Between two emails, to stay under what the email provider takes in a second</summary>
        public TimeSpan Pause { get; set; } = TimeSpan.FromMilliseconds(600);

        public async Task<string> Handle(TellShopBackInStockCommand request, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var (old, told) = (now.AddDays(-ShopStockWatch.KeepDays), now.AddDays(-2));
            context.ShopStockWatches.RemoveRange(await context.ShopStockWatches.Where(w => w.CreatedAt < old || w.ToldAt < told).Take(1000).ToListAsync(cancellationToken));
            await context.SaveChangesAsync(cancellationToken);

            var wanted = await context.ShopStockWatches.Where(w => w.ToldAt == null).Select(w => w.ShopVariantId).Distinct().ToListAsync(cancellationToken);
            if (wanted.Count == 0)
            {
                return "nobody is waiting";
            }
            var here = await context.BuyableAsync(wanted, await context.ShopTodayAsync(clock, cancellationToken), cancellationToken);
            foreach (var gone in await context.ShopStockWatches.Where(w => w.ToldAt == null && w.BackAt != null && !here.Contains(w.ShopVariantId)).ToListAsync(cancellationToken))
            {
                gone.BackAt = null;
            }
            await context.SaveChangesAsync(cancellationToken);
            // Seen before this run, so it has been back a while
            var site = await context.PrimaryUrlAsync(cancellationToken);
            var room = site == null ? 0 : Math.Min(BatchSize, platform.Value.DailyListEmailsPerTenant - await context.SentTodayAsync(now, cancellationToken) - await ToldTodayAsync(now, cancellationToken));
            var due = room <= 0 ? [] : await context.ShopStockWatches.Where(w => w.ToldAt == null && w.BackAt != null && w.BackAt < now)
                .OrderBy(w => w.BackAt).ThenBy(w => w.CreatedAt).ThenBy(w => w.ShopStockWatchId).Take(room).ToListAsync(cancellationToken);
            foreach (var back in await context.ShopStockWatches.Where(w => w.ToldAt == null && w.BackAt == null && here.Contains(w.ShopVariantId)).ToListAsync(cancellationToken))
            {
                back.BackAt = now;
            }
            await context.SaveChangesAsync(cancellationToken);

            var ids = due.Select(w => w.ShopVariantId).Distinct().ToList();
            var things = await context.ShopVariants.AsNoTracking().Include(v => v.Item).Where(v => ids.Contains(v.ShopVariantId)).ToDictionaryAsync(v => v.ShopVariantId, cancellationToken);
            var (sent, failed) = (0, 0);
            foreach (var watch in due)
            {
                var thing = things[watch.ShopVariantId];
                var other = await context.ShopStockWatches.AsNoTracking().Where(w => w.Email == watch.Email && w.ToldAt == null && w.ShopStockWatchId != watch.ShopStockWatchId)
                    .OrderBy(w => w.CreatedAt).Select(w => (Guid?)w.ShopStockWatchId).FirstOrDefaultAsync(cancellationToken);
                // Written before it is sent: told twice is worse than told late
                if (!await ClaimAsync(watch, now, cancellationToken))
                {
                    continue;
                }
                var ok = await mailer.TellClientAsync("back-in-stock", now, () => ShopEmails.BackInStock(payments.SiteName, thing.Item.Name,
                    ShopOptions.Label(ShopOptions.Read(thing.Item.OptionsJson), thing.Key), $"{site}/item/{thing.Item.Slug}", other is { } id ? ShopStockWatches.Stop(site!, id) : null,
                    watch.Email, watch.ShopStockWatchId, mailer.Settings), cancellationToken);
                if (ok)
                {
                    // The address has done what it was given for. What is left counts toward the day's emails, and goes in two days.
                    watch.Email = watch.ShopStockWatchId.ToString("N");
                }
                else
                {
                    // Behind everyone else, so one address that can't be reached holds nobody up
                    (watch.ToldAt, watch.BackAt) = (null, now);
                }
                await context.SaveChangesAsync(cancellationToken);
                (sent, failed) = ok ? (sent + 1, 0) : (sent, failed + 1);
                if (failed == GiveUpAfter)
                {
                    break;
                }
                await Task.Delay(Pause, cancellationToken);
            }
            return $"{sent} told";
        }

        private Task<int> ToldTodayAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            var from = Mailings.DayStart(now);
            return context.ShopStockWatches.CountAsync(w => w.ToldAt >= from, cancellationToken);
        }

        private async Task<bool> ClaimAsync(ShopStockWatch watch, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (context.Database.IsRelational())
            {
                var claimed = await context.ShopStockWatches.Where(w => w.ShopStockWatchId == watch.ShopStockWatchId && w.ToldAt == null)
                    .ExecuteUpdateAsync(set => set.SetProperty(w => w.ToldAt, now), cancellationToken);
                if (claimed == 0)
                {
                    return false;
                }
                await context.Entry(watch).ReloadAsync(cancellationToken);
                return true;
            }
            // The in-memory database tests run on has no conditional update; nothing is concurrent there
            watch.ToldAt = now;
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
    }
}
