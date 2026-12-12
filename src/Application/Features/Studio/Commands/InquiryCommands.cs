using Elysian.Application.Exceptions;
using Elysian.Application.Features.Studio.Models;
using Elysian.Application.Features.Studio.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Studio.Commands
{
    /// <summary>
    /// Files a message: new, replied, booked or archived
    /// </summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record SetStudioInquiryStatusCommand(Guid InquiryId, string? Status) : IRequest<StudioInquiryModel>;

    public class SetStudioInquiryStatusCommandValidator : AbstractValidator<SetStudioInquiryStatusCommand>
    {
        public SetStudioInquiryStatusCommandValidator()
        {
            RuleFor(v => v.Status)
                .Must(status => StudioInquiryStatuses.Find(status) != null)
                .WithMessage("Choose New, Replied, Booked or Archived.");
        }
    }

    public class SetStudioInquiryStatusCommandHandler(ElysianContext context, ITenantSettings<ResendSettings> resendSettings)
        : IRequestHandler<SetStudioInquiryStatusCommand, StudioInquiryModel>
    {
        public async Task<StudioInquiryModel> Handle(SetStudioInquiryStatusCommand request, CancellationToken cancellationToken)
        {
            var inquiry = await context.StudioInquiries.FirstOrDefaultAsync(i => i.InquiryId == request.InquiryId, cancellationToken)
                ?? throw new NotFoundException(StudioInquiryReads.NotFound);

            inquiry.Status = StudioInquiryStatuses.Find(request.Status)!;
            await context.SaveChangesAsync(cancellationToken);

            return await context.ToInquiryModelAsync(inquiry, resendSettings.Value, cancellationToken);
        }
    }

    /// <summary>
    /// Answers a message by email, from the site's address. The client's answer goes to the photographer's
    /// own inbox (Reply-To), not back here. The reply is kept with the message once it has been sent; one
    /// that couldn't be sent is not kept, and the photographer is told.
    /// </summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record ReplyToStudioInquiryCommand(Guid InquiryId, string? Body) : IRequest<StudioInquiryModel>
    {
        // Keeps what was written out of request logging
        public override string ToString() => $"{nameof(ReplyToStudioInquiryCommand)} {{ InquiryId = {InquiryId} }}";
    }

    public class ReplyToStudioInquiryCommandValidator : AbstractValidator<ReplyToStudioInquiryCommand>
    {
        public ReplyToStudioInquiryCommandValidator()
        {
            RuleFor(v => v.Body)
                .NotEmpty().WithMessage("Write your reply first.")
                .MaximumLength(StudioInquiryMessage.MaxBodyLength).WithMessage($"A reply must be {StudioInquiryMessage.MaxBodyLength} characters or fewer.");
        }
    }

    public class ReplyToStudioInquiryCommandHandler(ElysianContext context, IEmailService emailService, ITenantSettings<ResendSettings> resendSettings,
        TimeProvider timeProvider) : IRequestHandler<ReplyToStudioInquiryCommand, StudioInquiryModel>
    {
        public const string NoAddress = "Your site has no contact email yet, so a reply would have nowhere to come back to. Set one under Settings first.";

        public async Task<StudioInquiryModel> Handle(ReplyToStudioInquiryCommand request, CancellationToken cancellationToken)
        {
            var inquiry = await context.StudioInquiries.FirstOrDefaultAsync(i => i.InquiryId == request.InquiryId, cancellationToken)
                ?? throw new NotFoundException(StudioInquiryReads.NotFound);

            var replyTo = await context.OwnerAddressAsync(resendSettings.Value, cancellationToken)
                ?? throw new ConflictException(NoAddress);

            var body = request.Body!.Trim();
            var emailId = await emailService.SendAsync(StudioInquiries.ReplyEmail(inquiry, body, replyTo), cancellationToken);

            context.StudioInquiryMessages.Add(new StudioInquiryMessage
            {
                MessageId = Guid.NewGuid(),
                InquiryId = inquiry.InquiryId,
                Body = body,
                SentAt = timeProvider.GetUtcNow(),
                EmailId = emailId is { Length: > 100 } ? emailId[..100] : emailId,
            });
            // Answering a message that was booked or filed away doesn't bring it back to the top
            if (inquiry.Status == StudioInquiryStatuses.New)
            {
                inquiry.Status = StudioInquiryStatuses.Replied;
            }
            await context.SaveChangesAsync(cancellationToken);

            return await context.ToInquiryModelAsync(inquiry, resendSettings.Value, cancellationToken);
        }
    }

    /// <summary>
    /// Removes a message and the replies sent to it, for good
    /// </summary>
    [Authorize(Policy = PolicyNames.ClientDelete)]
    public record DeleteStudioInquiryCommand(Guid InquiryId) : IRequest<bool>;

    public class DeleteStudioInquiryCommandHandler(ElysianContext context) : IRequestHandler<DeleteStudioInquiryCommand, bool>
    {
        public async Task<bool> Handle(DeleteStudioInquiryCommand request, CancellationToken cancellationToken)
        {
            var inquiry = await context.StudioInquiries.FirstOrDefaultAsync(i => i.InquiryId == request.InquiryId, cancellationToken)
                ?? throw new NotFoundException(StudioInquiryReads.NotFound);

            context.StudioInquiryMessages.RemoveRange(await context.StudioInquiryMessages.Where(m => m.InquiryId == inquiry.InquiryId).ToListAsync(cancellationToken));
            context.StudioInquiries.Remove(inquiry);
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
    }
}
