using Elysian.Application.Exceptions;
using Elysian.Application.Features.Investments;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Scanners
{
    public static class MarkWords
    {
        public const string LiveOnly = "A backtest's match was never a live signal, so there was nothing to trade.";
        public const string NoteTooLong = "Keep the note to 500 characters.";
        public const string DayOutOfRange = "The day you traded it is on or after the day the signal fired, and not later than today.";
        public const string Split = "Your own record of which signals you traded, against the ones you passed on. With few in either row a difference "
            + "between them says little: the ranges show how little.";
        public const string RecordOnly = "A record for you only. Nothing is sent to a brokerage, and no order or size is kept.";
    }

    /// <param name="TradedOn">The day they say they traded it, when they gave one</param>
    public record TradeMarkModel(DateOnly? TradedOn, string? Note, DateTimeOffset MarkedAt);

    /// <summary>A scanner's live signals split by whether the person marked them as traded</summary>
    public record TradedSplitModel(ScanRecordModel Traded, ScanRecordModel PassedOn, string Explain);

    /// <summary>
    /// "I traded this": marks one of the person's own live signals, with an optional day and note, or takes the mark
    /// off. The signal and its outcome don't change. The note is never logged.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record MarkSignalCommand(int SignalId, bool Traded, DateOnly? TradedOn, string? Note) : IRequest<SignalPageModel>;

    public class MarkSignalCommandHandler(ElysianContext context, ScannerPages pages, TimeProvider clock) : IRequestHandler<MarkSignalCommand, SignalPageModel>
    {
        public async Task<SignalPageModel> Handle(MarkSignalCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var userId = pages.UserId;
            var signal = await context.Signals.AsNoTracking().FirstOrDefaultAsync(s => s.SignalId == request.SignalId && s.UserId == userId, cancellationToken)
                ?? throw new NotFoundException();
            if (signal.Source != Signal.Live) throw new ConflictException(MarkWords.LiveOnly);

            var mark = await context.SignalMarks.FirstOrDefaultAsync(m => m.UserId == userId && m.SignalId == signal.SignalId, cancellationToken);
            if (!request.Traded)
            {
                if (mark != null) context.SignalMarks.Remove(mark);
            }
            else
            {
                var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
                if (note?.Length > SignalMark.NoteLength) throw new CustomValidationException([new ValidationFailure(nameof(request.Note), MarkWords.NoteTooLong)]);
                var now = clock.GetUtcNow();
                if (request.TradedOn is DateOnly on && (on < signal.FiredOn || on > MarketTime.NewYorkDate(now)))
                {
                    throw new CustomValidationException([new ValidationFailure(nameof(request.TradedOn), MarkWords.DayOutOfRange)]);
                }
                if (mark == null)
                {
                    mark = new SignalMark { UserId = userId, SignalId = signal.SignalId, MarkedAt = now };
                    context.SignalMarks.Add(mark);
                }
                mark.TradedOn = request.TradedOn;
                mark.Note = note;
                mark.UpdatedAt = now;
            }
            await context.SaveChangesAsync(cancellationToken);
            return await pages.SignalAsync(signal.SignalId, cancellationToken);
        }
    }
}
