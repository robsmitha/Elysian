using Elysian.Application.Exceptions;
using Elysian.Application.Features.Briefings.Commands;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.Briefings
{
    // The Briefings page (robsmitha.com /markets/briefings), the full briefing, and the stop link. A person sees and
    // changes only their own; someone else's briefing is "not found", never "forbidden".

    // ---- Settings

    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetBriefingSettingsQuery : IRequest<BriefingSettingsModel>;

    public class GetBriefingSettingsQueryHandler(BriefingPages pages) : IRequestHandler<GetBriefingSettingsQuery, BriefingSettingsModel>
    {
        public Task<BriefingSettingsModel> Handle(GetBriefingSettingsQuery request, CancellationToken cancellationToken) => pages.SettingsAsync(cancellationToken);
    }

    /// <summary>Each field left out is left as it is</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SaveBriefingSettingsCommand(bool? On = null, bool? EmailOn = null, List<string>? Days = null, string? SendAt = null,
        List<string>? Sections = null, int? Length = null, bool? NothingNewLine = null, bool? ShowAmounts = null, decimal? HoldingMovePercent = null,
        decimal? WatchMovePercent = null, decimal? InsiderMinDollars = null, decimal? InsiderMinPercent = null, decimal? StockLimitPercent = null,
        bool? AiWriting = null, decimal? MonthlyLimit = null, bool? AlertsOn = null, List<string>? AlertKinds = null, int? AlertsPerDay = null,
        string? QuietFrom = null, string? QuietTo = null, bool? ScansOn = null)
        : IRequest<BriefingSettingsModel>;

    public class SaveBriefingSettingsCommandValidator : AbstractValidator<SaveBriefingSettingsCommand>
    {
        public SaveBriefingSettingsCommandValidator()
        {
            RuleForEach(c => c.Days).Must(d => BriefingSchedule.Weekdays.Any(w => w.Name == d)).WithMessage("Days are mon, tue, wed, thu and fri.");
            RuleFor(c => c.SendAt).Must(t => TimeOnly.TryParseExact(t, "HH:mm", out var time) && BriefingSchedule.IsAllowedTime(time))
                .When(c => c.SendAt != null).WithMessage("Pick a time from 5:00 AM to 9:00 PM, on the quarter hour.");
            RuleForEach(c => c.Sections).Must(s => BriefingSections.All.Contains(s)).WithMessage($"Sections are {string.Join(", ", BriefingSections.All)}.");
            RuleFor(c => c.Length).Must(l => l is 5 or 8).When(c => c.Length != null).WithMessage("An email holds 5 or 8 items.");
            RuleFor(c => c.HoldingMovePercent).InclusiveBetween(1, 25).When(c => c.HoldingMovePercent != null);
            RuleFor(c => c.WatchMovePercent).InclusiveBetween(1, 25).When(c => c.WatchMovePercent != null);
            RuleFor(c => c.InsiderMinDollars).InclusiveBetween(0, 100_000_000).When(c => c.InsiderMinDollars != null);
            RuleFor(c => c.InsiderMinPercent).InclusiveBetween(0, 1000).When(c => c.InsiderMinPercent != null);
            RuleFor(c => c.StockLimitPercent).InclusiveBetween(5, 100).When(c => c.StockLimitPercent != null);
            RuleFor(c => c.MonthlyLimit).Must(l => BriefingWriter.LimitChoices.Contains(l!.Value)).When(c => c.MonthlyLimit != null)
                .WithMessage($"The monthly limit is {string.Join(", ", BriefingWriter.LimitChoices.Select(BriefingText.Dollars))}.");
            RuleFor(c => c.AlertKinds).Must(k => k!.Count > 0).When(c => c.AlertKinds != null).WithMessage("Pick at least one kind of alert, or turn alerts off.");
            RuleForEach(c => c.AlertKinds).Must(k => BriefingAlertKinds.All.Contains(k)).WithMessage($"Alert kinds are {string.Join(", ", BriefingAlertKinds.All)}.");
            RuleFor(c => c.AlertsPerDay).InclusiveBetween(1, BriefingAlerts.MostPerDay).When(c => c.AlertsPerDay != null)
                .WithMessage($"Alerts a day are 1 to {BriefingAlerts.MostPerDay}.");
            RuleFor(c => c.QuietFrom).Must(t => BriefingPages.IsChoice(t, BriefingAlerts.QuietFromChoices)).When(c => c.QuietFrom != null)
                .WithMessage("Quiet hours start from 6:00 PM to 11:00 PM.");
            RuleFor(c => c.QuietTo).Must(t => BriefingPages.IsChoice(t, BriefingAlerts.QuietToChoices)).When(c => c.QuietTo != null)
                .WithMessage("Quiet hours end from 5:00 AM to 9:00 AM.");
        }
    }

    public class SaveBriefingSettingsCommandHandler(ElysianContext context, BriefingPages pages, TimeProvider clock)
        : IRequestHandler<SaveBriefingSettingsCommand, BriefingSettingsModel>
    {
        public const string AlertsNeedAddress = "Alerts only come by email. Confirm your address first.";
        public const string ScansNeedAddress = "Scanner results only come by email. Confirm your address first.";

        public async Task<BriefingSettingsModel> Handle(SaveBriefingSettingsCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var now = clock.GetUtcNow();
            var person = await pages.SettingsRowAsync(cancellationToken);
            if (request.On is bool on)
            {
                // Turning them on again is the person's answer to "paused"
                if (on && (!person.On || person.PausedReason != null)) person.PausedReason = null;
                person.On = on;
            }
            if (request.EmailOn is bool emailOn) person.EmailOn = emailOn;
            if (request.Days != null) person.Days = BriefingSchedule.Mask(request.Days);
            if (request.SendAt != null) person.SendAt = TimeOnly.ParseExact(request.SendAt, "HH:mm");
            if (request.Sections != null) person.Sections = BriefingSections.Join(request.Sections);
            if (request.Length is int length) person.Length = length;
            if (request.NothingNewLine is bool nothingNew) person.NothingNewLine = nothingNew;
            if (request.ShowAmounts is bool amounts) person.ShowAmounts = amounts;
            if (request.HoldingMovePercent is decimal holding) person.HoldingMovePercent = holding;
            if (request.WatchMovePercent is decimal watch) person.WatchMovePercent = watch;
            if (request.InsiderMinDollars is decimal dollars) person.InsiderMinDollars = dollars;
            if (request.InsiderMinPercent is decimal percent) person.InsiderMinPercent = percent;
            if (request.StockLimitPercent is decimal limit) person.StockLimitPercent = limit;
            if (request.AiWriting is bool writing) person.AiWriting = writing;
            if (request.MonthlyLimit is decimal monthly)
            {
                // The site's limit stays above every person's
                if (!pages.LimitChoices.Contains(monthly)) throw new ConflictException("That limit is above this site's own. Pick a lower one.");
                person.MonthlyLimit = monthly;
            }
            if (request.AlertsOn is bool alertsOn)
            {
                // Alerts are only ever emails: to the sign-in address, once it's confirmed
                if (alertsOn && !person.AlertsOn && !await IsConfirmedAsync(person, cancellationToken)) throw new ConflictException(AlertsNeedAddress);
                person.AlertsOn = alertsOn;
            }
            if (request.ScansOn is bool scansOn)
            {
                if (scansOn && !person.ScansOn && !await IsConfirmedAsync(person, cancellationToken)) throw new ConflictException(ScansNeedAddress);
                person.ScansOn = scansOn;
            }
            if (request.AlertKinds != null) person.AlertKinds = BriefingAlertKinds.Join(request.AlertKinds);
            if (request.AlertsPerDay is int perDay) person.AlertsPerDay = perDay;
            if (request.QuietFrom != null) person.QuietFrom = TimeOnly.ParseExact(request.QuietFrom, "HH:mm");
            if (request.QuietTo != null) person.QuietTo = TimeOnly.ParseExact(request.QuietTo, "HH:mm");
            person.UpdatedAt = now;
            person.NextDueAt = person.On && person.PausedReason == null ? BriefingSchedule.Next(person.Days, person.SendAt, now)?.DueAt : null;
            await context.SaveChangesAsync(cancellationToken);
            return await pages.SettingsAsync(cancellationToken);
        }

        private async Task<bool> IsConfirmedAsync(BriefingSettings person, CancellationToken cancellationToken) =>
            person.ConfirmedEmail != null && person.ConfirmedEmail == BriefingBuilder.Normalize((await pages.UserAsync(cancellationToken)).Email);
    }

    // ---- The address

    /// <summary>Sends a six-digit code to the person's sign-in address, never to one in the request</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SendBriefingCodeCommand : IRequest<BriefingSettingsModel>;

    public class SendBriefingCodeCommandHandler(ElysianContext context, BriefingPages pages, BriefingBuilder builder, IEmailService email,
        IMultiTenantContextAccessor<ElysianTenantInfo> tenants, TimeProvider clock) : IRequestHandler<SendBriefingCodeCommand, BriefingSettingsModel>
    {
        public static readonly TimeSpan Lasts = TimeSpan.FromMinutes(15);
        public static readonly TimeSpan Between = TimeSpan.FromMinutes(1);
        public const int MostADay = 5;

        public const string CantSend = "This site can't send email yet, so briefings stay on this page.";
        public const string NoAddress = "Your account has no email address.";

        public async Task<BriefingSettingsModel> Handle(SendBriefingCodeCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var now = clock.GetUtcNow();
            var today = MarketTime.NewYorkDate(now);
            var user = await pages.UserAsync(cancellationToken);
            var address = BriefingBuilder.Normalize(user.Email) ?? throw new ConflictException(NoAddress);
            if (builder.Sender is not string from || await builder.SiteAsync(cancellationToken) == null) throw new ConflictException(CantSend);

            var person = await pages.SettingsRowAsync(cancellationToken);
            if (person.CodeSentAt is DateTimeOffset last && now - last < Between)
            {
                throw new TooManyRequestsException("A code was just sent. Wait a minute, then ask again.", last + Between);
            }
            if (person.CodesSentOn == today && person.CodesSent >= MostADay)
            {
                throw new TooManyRequestsException("That's the most codes for today. Try again tomorrow.", BriefingSchedule.At(today.AddDays(1), TimeOnly.MinValue));
            }

            var code = BriefingTokens.NewCode();
            var tenant = tenants.MultiTenantContext?.TenantInfo?.Id ?? "";
            person.CodeHash = BriefingTokens.HashCode(tenant, person.UserId, address, code);
            person.CodeEmail = address;
            person.CodeExpiresAt = now + Lasts;
            person.CodeAttempts = 0;
            person.CodeSentAt = now;
            person.CodesSent = person.CodesSentOn == today ? person.CodesSent + 1 : 1;
            person.CodesSentOn = today;
            person.UpdatedAt = now;
            await context.SaveChangesAsync(cancellationToken);

            await email.SendAsync(new OutgoingEmail(user.Email!, "Your code for market briefings",
                $"""<p style="font-family: -apple-system, 'Segoe UI', Roboto, Helvetica, Arial, sans-serif; font-size: 16px;">Your code is <strong>{code}</strong>. It works for 15 minutes.</p><p style="font-family: -apple-system, 'Segoe UI', Roboto, Helvetica, Arial, sans-serif; font-size: 14px; color: #555555;">You asked for market briefings by email. If you didn't, ignore this email: nothing changes until the code is typed in.</p>""",
                $"Your code is {code}. It works for 15 minutes.\n\nYou asked for market briefings by email. If you didn't, ignore this email: nothing changes until the code is typed in.\n",
                From: from), cancellationToken);
            return await pages.SettingsAsync(cancellationToken);
        }
    }

    /// <summary>The code from the email. Never logged: the request says only its name.</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record ConfirmBriefingAddressCommand(string Code) : IRequest<BriefingSettingsModel>
    {
        public override string ToString() => nameof(ConfirmBriefingAddressCommand);
    }

    public class ConfirmBriefingAddressCommandValidator : AbstractValidator<ConfirmBriefingAddressCommand>
    {
        public ConfirmBriefingAddressCommandValidator()
        {
            RuleFor(c => c.Code).NotEmpty().Matches("^[0-9]{6}$").WithMessage("The code is six digits.");
        }
    }

    public class ConfirmBriefingAddressCommandHandler(ElysianContext context, BriefingPages pages, IMultiTenantContextAccessor<ElysianTenantInfo> tenants,
        TimeProvider clock) : IRequestHandler<ConfirmBriefingAddressCommand, BriefingSettingsModel>
    {
        public const int MostTries = 5;
        public const string NoCode = "There's no code waiting. Ask for a new one.";
        public const string Expired = "That code has expired. Ask for a new one.";
        public const string TooManyTries = "Too many wrong codes. Ask for a new one.";
        public const string AddressChanged = "Your sign-in address changed since the code was sent. Ask for a new one.";

        public async Task<BriefingSettingsModel> Handle(ConfirmBriefingAddressCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var now = clock.GetUtcNow();
            var user = await pages.UserAsync(cancellationToken);
            var person = await pages.FindSettingsAsync(cancellationToken);
            if (person?.CodeHash == null) throw new ConflictException(NoCode);
            if (person.CodeExpiresAt < now) throw new ConflictException(Expired);
            if (person.CodeAttempts >= MostTries) throw new ConflictException(TooManyTries);
            var address = BriefingBuilder.Normalize(user.Email);
            if (address == null || address != person.CodeEmail) throw new ConflictException(AddressChanged);

            var tenant = tenants.MultiTenantContext?.TenantInfo?.Id ?? "";
            if (!BriefingTokens.CodeMatches(person.CodeHash, tenant, person.UserId, address, request.Code))
            {
                person.CodeAttempts++;
                person.UpdatedAt = now;
                await context.SaveChangesAsync(cancellationToken);
                var left = MostTries - person.CodeAttempts;
                throw new ConflictException(left > 0 ? $"That code isn't right. {BriefingText.Plural(left, "try", "tries")} left." : TooManyTries);
            }

            person.ConfirmedEmail = address;
            person.ConfirmedAt = now;
            person.EmailOn = true;
            person.CodeHash = null;
            person.CodeEmail = null;
            person.CodeExpiresAt = null;
            person.CodeAttempts = 0;
            person.UpdatedAt = now;
            await context.SaveChangesAsync(cancellationToken);
            return await pages.SettingsAsync(cancellationToken);
        }
    }

    // ---- Briefings

    /// <summary>"See today's on the page": built now from saved data, never emailed, and nothing in it counts as told</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record BuildBriefingPreviewCommand : IRequest<PastBriefingModel>;

    public class BuildBriefingPreviewCommandHandler(ElysianContext context, BriefingPages pages, BriefingBuilder builder, ISender sender,
        TimeProvider clock) : IRequestHandler<BuildBriefingPreviewCommand, PastBriefingModel>
    {
        public const int MostADay = 10;

        /// <summary>Below the 95 seconds the site's Worker gives BuildBriefingPreview, so the page hears why</summary>
        public static readonly TimeSpan MostTime = TimeSpan.FromSeconds(85);

        /// <summary>The assistant's writing ends this long before <see cref="MostTime"/>, so the code version still comes back</summary>
        public static readonly TimeSpan WritingMargin = TimeSpan.FromSeconds(10);

        public const string TookTooLong = "Building it took too long. Try again in a few minutes.";

        public async Task<PastBriefingModel> Handle(BuildBriefingPreviewCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var now = clock.GetUtcNow();
            var today = MarketTime.NewYorkDate(now);
            var user = await pages.UserAsync(cancellationToken);
            var person = await pages.FindSettingsAsync(cancellationToken) ?? BriefingPages.Defaults(user.ExternalUserId);
            var dayStart = BriefingSchedule.At(today, TimeOnly.MinValue);
            if (await context.Briefings.CountAsync(b => b.UserId == person.UserId && b.Kind == BriefingKinds.Preview && b.CreatedAt >= dayStart, cancellationToken) >= MostADay)
            {
                throw new TooManyRequestsException("That's the most previews for today. Your digest still comes as usual.", BriefingSchedule.At(today.AddDays(1), TimeOnly.MinValue));
            }

            var row = new Briefing
            {
                PublicId = BriefingTokens.NewPublicId(),
                UserId = person.UserId,
                Kind = BriefingKinds.Preview,
                Period = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fff"),
                State = BriefingStates.Building,
                Attempts = 1,
                AttemptedAt = now,
                CreatedAt = now,
                DueAt = now,
                SendBy = now,
            };
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                limit.CancelAfter(MostTime);
                try
                {
                    await builder.BuildAsync(row, person, user, today, now, now, (query, ct) => sender.Send(query, ct), limit.Token,
                        writeBy: clock.GetUtcNow() + MostTime - WritingMargin);
                }
                catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    // What the assistant's calls cost is kept, though the preview isn't
                    if (context.ChangeTracker.Entries<BriefingUsage>().Any(e => e.State == EntityState.Added)) await context.SaveChangesAsync(CancellationToken.None);
                    throw new ConflictException(TookTooLong);
                }
            }
            row.State = BriefingStates.OnPage;
            row.DeliveredAt = now;
            context.Briefings.Add(row);
            await context.SaveChangesAsync(cancellationToken);
            return BriefingPages.Past(row);
        }
    }

    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetBriefingQuery(string Id) : IRequest<BriefingPageModel>;

    public class GetBriefingQueryHandler(ElysianContext context, IClaimsPrincipalAccessor principal, ISender sender)
        : IRequestHandler<GetBriefingQuery, BriefingPageModel>
    {
        public async Task<BriefingPageModel> Handle(GetBriefingQuery request, CancellationToken cancellationToken)
        {
            var userId = principal.UserId!;
            var row = await FindAsync(context, userId, request.Id, cancellationToken);
            if (BriefingBuilder.Deserialize(row.Content) is not { } content) throw new NotFoundException();
            var corrections = await context.BriefingCorrections.AsNoTracking().Where(c => c.BriefingId == row.BriefingId && c.UserId == userId)
                .OrderBy(c => c.CorrectedAt)
                .Select(c => new CorrectionModel(c.ItemNumber, c.CorrectedAt, c.Was, c.Now))
                .ToListAsync(cancellationToken);
            var marks = await BriefingItemMarks.ForAsync(context, userId, row.BriefingId, cancellationToken);
            var questions = await context.AssistantConversations.AsNoTracking().Where(c => c.UserId == userId && c.BriefingId == row.BriefingId)
                .OrderByDescending(c => c.LastAt).Take(MaxQuestions)
                .Select(c => new BriefingQuestionModel(c.AssistantConversationId, c.Title, c.LastAt))
                .ToListAsync(cancellationToken);
            var sameDay = new List<PastBriefingModel>();
            if (row.Kind == BriefingKinds.Alert)
            {
                var day = MarketTime.NewYorkDate(row.CreatedAt);
                var (from, to) = (BriefingSchedule.At(day, TimeOnly.MinValue), BriefingSchedule.At(day.AddDays(1), TimeOnly.MinValue));
                var others = await context.Briefings.AsNoTracking()
                    .Where(b => b.UserId == userId && b.Kind == BriefingKinds.Alert && b.BriefingId != row.BriefingId && b.CreatedAt >= from && b.CreatedAt < to)
                    .OrderBy(b => b.CreatedAt).ToListAsync(cancellationToken);
                sameDay = [.. others.Select(BriefingPages.Past)];
            }
            return new BriefingPageModel
            {
                Id = row.PublicId,
                Kind = row.Kind,
                State = row.State,
                Reason = row.Reason,
                DeliveredAt = row.DeliveredAt,
                Emailed = row.State == BriefingStates.Sent,
                Content = content,
                Corrections = corrections,
                Now = await NowAsync(content, cancellationToken),
                Marks = marks,
                Starters = BriefingStarters.ForBriefing(content),
                ItemStarters = [.. content.Items.Select(i => new ItemStartersModel(i.Number, BriefingStarters.ForItem(i)))],
                Questions = questions,
                SameDay = sameDay,
            };
        }

        /// <summary>The kept conversations listed under a briefing</summary>
        public const int MaxQuestions = 20;

        /// <summary>A briefing of the signed-in person's that has a page: built, and not one that failed</summary>
        public static async Task<Briefing> FindAsync(ElysianContext context, string userId, string publicId, CancellationToken cancellationToken)
        {
            if (!BriefingTokens.IsPublicId(publicId)) throw new NotFoundException();
            var row = await context.Briefings.AsNoTracking().FirstOrDefaultAsync(b => b.PublicId == publicId && b.UserId == userId, cancellationToken)
                ?? throw new NotFoundException();
            if (row.State is BriefingStates.Building or BriefingStates.Failed || row.Content == null) throw new NotFoundException();
            return row;
        }

        /// <summary>The stocks' prices now, beside the briefing's: from the investments page's own query; none when it can't answer</summary>
        private async Task<NowModel?> NowAsync(BriefingContent content, CancellationToken cancellationToken)
        {
            var symbols = content.Items.Where(i => i.Symbol != null).Select(i => i.Symbol!).ToHashSet(StringComparer.Ordinal);
            if (symbols.Count == 0) return null;
            InvestmentsModel investments;
            try
            {
                investments = await sender.Send(new GetInvestmentsQuery(), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            var stocks = BriefingEvents.Stocks(investments);
            var prices = symbols.Where(stocks.ContainsKey).Select(s => stocks[s]).Where(s => s.Price != null)
                .Select(s => new NowPriceModel(s.Symbol, s.Price!.Value, s.DayChangePercent, s.Worth)).ToList();
            return new NowModel(investments.PricesAsOf, prices);
        }
    }

    // ---- Marks: Useful or Not useful, on one item

    /// <summary>Marks one item of the person's own briefing Useful or Not useful; null takes the mark off. Returns the briefing's marks.</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record MarkBriefingItemCommand(string Id, int Item, bool? Useful) : IRequest<List<BriefingMarkModel>>;

    public class MarkBriefingItemCommandValidator : AbstractValidator<MarkBriefingItemCommand>
    {
        public MarkBriefingItemCommandValidator()
        {
            RuleFor(c => c.Item).InclusiveBetween(1, 200).WithMessage("That isn't an item.");
        }
    }

    public class MarkBriefingItemCommandHandler(ElysianContext context, IClaimsPrincipalAccessor principal, TimeProvider clock)
        : IRequestHandler<MarkBriefingItemCommand, List<BriefingMarkModel>>
    {
        public async Task<List<BriefingMarkModel>> Handle(MarkBriefingItemCommand request, CancellationToken cancellationToken)
        {
            var userId = principal.UserId!;
            var row = await GetBriefingQueryHandler.FindAsync(context, userId, request.Id, cancellationToken);
            var content = BriefingBuilder.Deserialize(row.Content);
            var item = content?.Items.FirstOrDefault(i => i.Number == request.Item);
            // A topic's update has items of its own (Phase 5)
            var topicItem = item == null ? content?.Topic?.Items.FirstOrDefault(i => i.Number == request.Item) : null;
            var block = request.Item == BriefingBlocks.Signals && (content?.Signals != null || content?.Scan != null) ? BriefingSections.Signals
                : request.Item == BriefingBlocks.Reasons && content?.Reasons != null ? BriefingSections.Reasons : null;
            if (item == null && topicItem == null && block == null) throw new NotFoundException("That item isn't in this briefing.");
            var mark = await context.BriefingFeedback
                .FirstOrDefaultAsync(f => f.UserId == userId && f.BriefingId == row.BriefingId && f.ItemNumber == request.Item, cancellationToken);
            var now = clock.GetUtcNow();
            if (request.Useful is not bool useful)
            {
                if (mark != null) context.BriefingFeedback.Remove(mark);
            }
            else
            {
                if (mark == null)
                {
                    mark = context.BriefingFeedback.Add(new BriefingFeedback
                    {
                        UserId = userId,
                        BriefingId = row.BriefingId,
                        ItemNumber = request.Item,
                        CreatedAt = now,
                    }).Entity;
                }
                mark.Useful = useful;
                mark.Section = item?.Lines.FirstOrDefault() is { } lead ? BriefingSections.Of(lead.Kind) : topicItem != null ? BriefingKinds.Topic : block;
                mark.Symbol = item?.Symbol ?? topicItem?.Symbol;
                mark.UpdatedAt = now;
            }
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Two taps at once: the unique index kept one, and the marks below are what was saved
                context.ChangeTracker.Clear();
            }
            return await BriefingItemMarks.ForAsync(context, userId, row.BriefingId, cancellationToken);
        }
    }

    public static class BriefingItemMarks
    {
        public static Task<List<BriefingMarkModel>> ForAsync(ElysianContext context, string userId, int briefingId, CancellationToken cancellationToken) =>
            context.BriefingFeedback.AsNoTracking().Where(f => f.UserId == userId && f.BriefingId == briefingId)
                .OrderBy(f => f.ItemNumber).Select(f => new BriefingMarkModel(f.ItemNumber, f.Useful)).ToListAsync(cancellationToken);
    }

    /// <summary>Tells the person about a section for a stock again. Taking off a mute that isn't there is fine.</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record UnmuteBriefingCommand(string Section, string Symbol) : IRequest<BriefingSettingsModel>;

    public class UnmuteBriefingCommandValidator : AbstractValidator<UnmuteBriefingCommand>
    {
        public UnmuteBriefingCommandValidator()
        {
            RuleFor(c => c.Section).Must(s => BriefingSections.PerStock.Contains(s)).WithMessage("That isn't a section about one stock.");
            RuleFor(c => c.Symbol).Must(s => InvestmentMath.IsSymbol(s?.Trim().ToUpperInvariant())).WithMessage("That isn't a symbol.");
        }
    }

    public class UnmuteBriefingCommandHandler(ElysianContext context, IClaimsPrincipalAccessor principal, BriefingPages pages)
        : IRequestHandler<UnmuteBriefingCommand, BriefingSettingsModel>
    {
        public async Task<BriefingSettingsModel> Handle(UnmuteBriefingCommand request, CancellationToken cancellationToken)
        {
            var userId = principal.UserId!;
            var symbol = InvestmentMath.Normalize(request.Symbol);
            var mute = await context.BriefingMutes.FirstOrDefaultAsync(m => m.UserId == userId && m.Section == request.Section && m.Symbol == symbol, cancellationToken);
            if (mute != null)
            {
                context.BriefingMutes.Remove(mute);
                await context.SaveChangesAsync(cancellationToken);
            }
            return await pages.SettingsAsync(cancellationToken);
        }
    }

    // ---- The stop link (signed out)

    /// <summary>What a stop link would stop. Opening the link stops nothing: only the page's button (or a mail app's one-click) does.</summary>
    public record CheckBriefingStopQuery(string? Token) : IRequest<BriefingStopModel>
    {
        public override string ToString() => nameof(CheckBriefingStopQuery);
    }

    public class CheckBriefingStopQueryHandler(ElysianContext context) : IRequestHandler<CheckBriefingStopQuery, BriefingStopModel>
    {
        public async Task<BriefingStopModel> Handle(CheckBriefingStopQuery request, CancellationToken cancellationToken)
        {
            var token = await BriefingPages.StopTokenAsync(context, request.Token, cancellationToken);
            var person = await context.BriefingSettings.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == token.UserId, cancellationToken);
            var stopped = token.Kind switch
            {
                BriefingKinds.Alert => person is not { AlertsOn: true },
                BriefingKinds.Scan => person is not { ScansOn: true },
                BriefingKinds.Topic => !await context.BriefingTopics.AnyAsync(t => t.UserId == token.UserId && t.OwnEmail, cancellationToken),
                _ => person is not { EmailOn: true },
            };
            return new BriefingStopModel(token.Kind, stopped);
        }
    }

    /// <summary>
    /// Stops the link's kind of email for its person: a digest's link stops the digest's email (the digest stays on the
    /// page), an alert's stops alerts, a scanner briefing's stops those, and a topic's moves every topic with its own email into
    /// the digest. None can stop another.
    /// </summary>
    public record StopBriefingsCommand(string? Token) : IRequest<BriefingStopModel>
    {
        public override string ToString() => nameof(StopBriefingsCommand);
    }

    public class StopBriefingsCommandHandler(ElysianContext context, TimeProvider clock) : IRequestHandler<StopBriefingsCommand, BriefingStopModel>
    {
        public async Task<BriefingStopModel> Handle(StopBriefingsCommand request, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var token = await BriefingPages.StopTokenAsync(context, request.Token, cancellationToken);
            var person = await context.BriefingSettings.FirstOrDefaultAsync(s => s.UserId == token.UserId, cancellationToken);
            if (token.Kind == BriefingKinds.Alert && person is { AlertsOn: true })
            {
                person.AlertsOn = false;
                person.UpdatedAt = now;
            }
            else if (token.Kind == BriefingKinds.Scan && person is { ScansOn: true })
            {
                person.ScansOn = false;
                person.UpdatedAt = now;
            }
            else if (token.Kind == BriefingKinds.Topic)
            {
                foreach (var topic in await context.BriefingTopics.Where(t => t.UserId == token.UserId && t.OwnEmail).ToListAsync(cancellationToken))
                {
                    topic.OwnEmail = false;
                    topic.UpdatedAt = now;
                }
            }
            else if (token.Kind is not (BriefingKinds.Alert or BriefingKinds.Scan) && person is { EmailOn: true })
            {
                person.EmailOn = false;
                person.UpdatedAt = now;
            }
            var tracked = await context.BriefingStopTokens.FirstAsync(t => t.BriefingStopTokenId == token.BriefingStopTokenId, cancellationToken);
            tracked.UsedAt ??= now;
            await context.SaveChangesAsync(cancellationToken);
            return new BriefingStopModel(token.Kind, true);
        }
    }

    // ---- Shared

    /// <summary>What the settings page shows, and the person's own row</summary>
    public class BriefingPages(ElysianContext context, IClaimsPrincipalAccessor principal, BriefingBuilder builder, IOptions<BriefingsSettings> hostSettings,
        IMultiTenantContextAccessor<ElysianTenantInfo> tenants, TimeProvider clock, IOptions<ScannersSettings>? scanners = null)
    {
        public const string NotAvailable = "Market briefings aren't on for this site.";
        public const string LinkGone = "This link has expired. You can turn off briefing emails on the Briefings page.";
        public const int PastShown = 30;

        public bool Available => SendDueBriefingsCommandHandler.IsListed(hostSettings.Value, tenants);

        /// <summary>The monthly limits a person may pick: those the site's own limit is above</summary>
        public List<decimal> LimitChoices => [.. BriefingWriter.LimitChoices.Where(c => c < hostSettings.Value.TenantMonthlyDollars)];

        public void RequireAvailable()
        {
            if (!Available) throw new ConflictException(NotAvailable);
        }

        public static BriefingSettings Defaults(string userId) => new()
        {
            UserId = userId,
            Sections = BriefingSections.Join(BriefingSections.Default),
        };

        public async Task<User> UserAsync(CancellationToken cancellationToken)
        {
            var userId = principal.UserId!;
            return await context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.ExternalUserId == userId, cancellationToken)
                ?? throw new ForbiddenAccessException();
        }

        /// <summary>The person's row, made (unsaved) when they have none yet</summary>
        public async Task<BriefingSettings> SettingsRowAsync(CancellationToken cancellationToken)
        {
            var row = await FindSettingsAsync(cancellationToken);
            if (row != null) return row;
            var now = clock.GetUtcNow();
            row = Defaults(principal.UserId!);
            row.CreatedAt = now;
            row.UpdatedAt = now;
            context.BriefingSettings.Add(row);
            return row;
        }

        public Task<BriefingSettings?> FindSettingsAsync(CancellationToken cancellationToken)
        {
            var userId = principal.UserId!;
            return context.BriefingSettings.FirstOrDefaultAsync(s => s.UserId == userId, cancellationToken);
        }

        public async Task<BriefingSettingsModel> SettingsAsync(CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var user = await UserAsync(cancellationToken);
            var person = await FindSettingsAsync(cancellationToken) ?? Defaults(user.ExternalUserId);
            var address = BriefingBuilder.Normalize(user.Email);
            // The last 30 digests and previews, and the last 30 each of alerts, topic updates and scanner briefings, so a busy
            // week of one doesn't push the others off. A topic's preview isn't listed: it was shown once.
            var past = (await context.Briefings.AsNoTracking()
                    .Where(b => b.UserId == person.UserId && (b.Kind == BriefingKinds.Digest || b.Kind == BriefingKinds.Preview))
                    .OrderByDescending(b => b.DueAt).Take(PastShown).ToListAsync(cancellationToken))
                .Concat(await context.Briefings.AsNoTracking().Where(b => b.UserId == person.UserId && b.Kind == BriefingKinds.Alert)
                    .OrderByDescending(b => b.DueAt).Take(PastShown).ToListAsync(cancellationToken))
                .Concat(await context.Briefings.AsNoTracking().Where(b => b.UserId == person.UserId && b.Kind == BriefingKinds.Topic)
                    .OrderByDescending(b => b.DueAt).Take(PastShown).ToListAsync(cancellationToken))
                .Concat(await context.Briefings.AsNoTracking().Where(b => b.UserId == person.UserId && b.Kind == BriefingKinds.Scan)
                    .OrderByDescending(b => b.DueAt).Take(PastShown).ToListAsync(cancellationToken))
                .OrderByDescending(b => b.DueAt).ThenByDescending(b => b.BriefingId).ToList();
            var pastIds = past.Select(b => b.BriefingId).ToList();
            var marks = (await context.BriefingFeedback.AsNoTracking().Where(f => f.UserId == person.UserId && pastIds.Contains(f.BriefingId))
                    .Select(f => new { f.BriefingId, f.Useful }).ToListAsync(cancellationToken))
                .GroupBy(f => f.BriefingId).ToDictionary(g => g.Key, g => (Useful: g.Count(f => f.Useful), Not: g.Count(f => !f.Useful)));
            var mutes = await context.BriefingMutes.AsNoTracking().Where(m => m.UserId == person.UserId)
                .OrderByDescending(m => m.CreatedAt).ToListAsync(cancellationToken);
            var monthStart = BriefingSchedule.At(new DateOnly(MarketTime.NewYorkDate(now).Year, MarketTime.NewYorkDate(now).Month, 1), TimeOnly.MinValue);
            var month = await context.Briefings.AsNoTracking()
                .Where(b => b.UserId == person.UserId && b.Kind == BriefingKinds.Digest && b.DueAt >= monthStart)
                .Select(b => b.State).ToListAsync(cancellationToken);
            var dayStart = BriefingSchedule.At(MarketTime.NewYorkDate(now), TimeOnly.MinValue);
            var monthAlerts = await context.Briefings.AsNoTracking()
                .Where(b => b.UserId == person.UserId && b.Kind == BriefingKinds.Alert && b.CreatedAt >= monthStart)
                .Select(b => new { b.State, b.Reason, b.CreatedAt }).ToListAsync(cancellationToken);
            var spend = await BriefingWriter.SpendAsync(context, person.UserId, now, cancellationToken);
            var outcomes = await context.BriefingUsage.AsNoTracking()
                .Where(u => u.UserId == person.UserId && u.CreatedAt >= monthStart && u.Kind == BriefingKinds.Digest)
                .Select(u => u.Outcome).ToListAsync(cancellationToken);
            var today = MarketTime.NewYorkDate(now);
            return new BriefingSettingsModel
            {
                Available = Available,
                On = person.On,
                EmailOn = person.EmailOn,
                Days = BriefingSchedule.Names(person.Days),
                SendAt = person.SendAt.ToString("HH:mm"),
                TimeZone = person.TimeZone,
                Sections = BriefingSections.Parse(person.Sections),
                Length = person.Length,
                NothingNewLine = person.NothingNewLine,
                ShowAmounts = person.ShowAmounts,
                HoldingMovePercent = person.HoldingMovePercent,
                WatchMovePercent = person.WatchMovePercent,
                InsiderMinDollars = person.InsiderMinDollars,
                InsiderMinPercent = person.InsiderMinPercent,
                StockLimitPercent = person.StockLimitPercent,
                Address = BriefingText.Mask(user.Email),
                Confirmed = person.ConfirmedEmail != null && person.ConfirmedEmail == address,
                ConfirmedAt = person.ConfirmedEmail != null && person.ConfirmedEmail == address ? person.ConfirmedAt : null,
                AddressChanged = person.ConfirmedEmail != null && person.ConfirmedEmail != address,
                CodeExpiresAt = person.CodeHash != null && person.CodeExpiresAt > now && person.CodeAttempts < ConfirmBriefingAddressCommandHandler.MostTries
                    ? person.CodeExpiresAt : null,
                CanEmail = builder.Sender != null && await builder.SiteAsync(cancellationToken) != null,
                NextDueAt = person.On && person.PausedReason == null ? BriefingSchedule.Next(person.Days, person.SendAt, now)?.DueAt : null,
                CheckedAt = person.CheckedAt,
                PausedReason = person.PausedReason,
                Past = [.. past.Select(b => Past(b, marks.GetValueOrDefault(b.BriefingId)))],
                Mutes = [.. mutes.Select(m => new BriefingMuteModel(m.Section, m.Symbol, MuteWords(m.Section, m.Symbol), m.CreatedAt))],
                MonthBriefings = month.Count(BriefingStates.Delivered),
                MonthEmailed = month.Count(s => s == BriefingStates.Sent),
                AiWriting = person.AiWriting,
                WritingAvailable = hostSettings.Value.Writing,
                MonthlyLimit = person.MonthlyLimit,
                LimitChoices = this.LimitChoices,
                MonthSpent = decimal.Round(spend.Person, 2, MidpointRounding.AwayFromZero),
                LimitReached = spend.Person + BriefingWriter.ReservePerCall > person.MonthlyLimit,
                SiteLimitReached = spend.Site + BriefingWriter.ReservePerCall > hostSettings.Value.TenantMonthlyDollars,
                LimitResetsOn = new DateOnly(today.Year, today.Month, 1).AddMonths(1),
                MonthWritten = outcomes.Count(o => o == BriefingUsageOutcomes.Written),
                MonthFallbacks = outcomes.Count(o => o is BriefingUsageOutcomes.Fallback or BriefingUsageOutcomes.Refused or BriefingUsageOutcomes.Error
                    or BriefingUsageOutcomes.Time),
                AlertsOn = person.AlertsOn,
                AlertKinds = BriefingAlertKinds.Parse(person.AlertKinds),
                AlertsPerDay = person.AlertsPerDay,
                QuietFrom = person.QuietFrom.ToString("HH:mm"),
                QuietTo = person.QuietTo.ToString("HH:mm"),
                QuietFromChoices = [.. BriefingAlerts.QuietFromChoices.Select(t => t.ToString("HH:mm"))],
                QuietToChoices = [.. BriefingAlerts.QuietToChoices.Select(t => t.ToString("HH:mm"))],
                ScansOn = person.ScansOn,
                ScansAvailable = scanners != null && ScannerPages.IsListed(scanners.Value, tenants),
                AnyScannerOn = await context.Scanners.AsNoTracking().AnyAsync(s => s.UserId == person.UserId && s.IsOn && s.ArchivedAt == null, cancellationToken),
                AlertsToday = monthAlerts.Count(a => a.State == BriefingStates.Sent && a.CreatedAt >= dayStart),
                MonthAlerts = monthAlerts.Count(a => a.State == BriefingStates.Sent),
                MonthAlertsHeld = monthAlerts.Count(a => a.Reason is BriefingReasons.AlertCap or BriefingReasons.SameStock),
            };
        }

        public static PastBriefingModel Past(Briefing row) => Past(row, default);

        public static PastBriefingModel Past(Briefing row, (int Useful, int Not) marks) => new(
            row.Content != null && row.State is not (BriefingStates.Building or BriefingStates.Failed) ? row.PublicId : null,
            row.Kind, row.Period, MarketTime.NewYorkDate(row.DueAt), row.State, row.Reason, row.ItemCount, row.DeliveredAt, row.BuiltAt,
            marks.Useful, marks.Not);

        /// <summary>"ACME's price moves and 52-week highs and lows"</summary>
        public static string MuteWords(string section, string symbol) => $"{symbol}'s {BriefingSections.Words(section)}";

        /// <summary>A time given as "HH:mm" that's one of the choices</summary>
        public static bool IsChoice(string? value, IReadOnlyList<TimeOnly> choices) =>
            TimeOnly.TryParseExact(value, "HH:mm", out var time) && choices.Contains(time);

        public static async Task<BriefingStopToken> StopTokenAsync(ElysianContext context, string? token, CancellationToken cancellationToken)
        {
            if (!BriefingTokens.IsStopToken(token)) throw new NotFoundException(LinkGone);
            var hash = BriefingTokens.HashStopToken(token!);
            return await context.BriefingStopTokens.AsNoTracking().FirstOrDefaultAsync(t => t.TokenHash == hash, cancellationToken)
                ?? throw new NotFoundException(LinkGone);
        }
    }
}
