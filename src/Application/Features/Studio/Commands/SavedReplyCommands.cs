using Elysian.Application.Exceptions;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Studio.Commands
{
    public sealed record SavedReplyModel(Guid SavedReplyId, string Name, string Body);

    /// <param name="Most">How many a site may keep</param>
    public sealed record SavedRepliesModel(IReadOnlyList<SavedReplyModel> Items, int Most);

    public static class SavedReplies
    {
        public const string NotFound = "That saved reply is gone.";
        public static readonly string Full = $"You can keep up to {SavedReply.MaxPerSite} saved replies. Delete one first.";

        public static async Task<SavedRepliesModel> ToSavedRepliesModelAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            new([.. (await context.SavedReplies.AsNoTracking().OrderBy(r => r.Name).ToListAsync(cancellationToken))
                .Select(r => new SavedReplyModel(r.SavedReplyId, r.Name, r.Body))], SavedReply.MaxPerSite);
    }

    /// <summary>The replies a site keeps to use again in its inbox, by name</summary>
    [Authorize(Policy = PolicyNames.ClientRead)]
    public record GetSavedRepliesQuery : IRequest<SavedRepliesModel>;

    public class GetSavedRepliesQueryHandler(ElysianContext context) : IRequestHandler<GetSavedRepliesQuery, SavedRepliesModel>
    {
        public Task<SavedRepliesModel> Handle(GetSavedRepliesQuery request, CancellationToken cancellationToken) => context.ToSavedRepliesModelAsync(cancellationToken);
    }

    /// <summary>Keeps a reply to use again, or changes one</summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record SaveSavedReplyCommand(Guid? SavedReplyId, string? Name, string? Body) : IRequest<SavedRepliesModel>
    {
        // Keeps what was written out of request logging
        public override string ToString() => nameof(SaveSavedReplyCommand);
    }

    public class SaveSavedReplyCommandValidator : AbstractValidator<SaveSavedReplyCommand>
    {
        public SaveSavedReplyCommandValidator()
        {
            RuleFor(v => v.Name)
                .NotEmpty().WithMessage("Give it a name to find it by.")
                .MaximumLength(SavedReply.MaxNameLength).WithMessage($"A name must be {SavedReply.MaxNameLength} characters or fewer.");
            RuleFor(v => v.Body)
                .NotEmpty().WithMessage("Write the reply.")
                .MaximumLength(StudioInquiryMessage.MaxBodyLength).WithMessage($"A reply must be {StudioInquiryMessage.MaxBodyLength} characters or fewer.");
        }
    }

    public class SaveSavedReplyCommandHandler(ElysianContext context) : IRequestHandler<SaveSavedReplyCommand, SavedRepliesModel>
    {
        public async Task<SavedRepliesModel> Handle(SaveSavedReplyCommand request, CancellationToken cancellationToken)
        {
            SavedReply reply;
            if (request.SavedReplyId is { } id)
            {
                reply = await context.SavedReplies.FirstOrDefaultAsync(r => r.SavedReplyId == id, cancellationToken) ?? throw new NotFoundException(SavedReplies.NotFound);
            }
            else
            {
                if (await context.SavedReplies.CountAsync(cancellationToken) >= SavedReply.MaxPerSite)
                {
                    throw new ConflictException(SavedReplies.Full);
                }
                reply = new SavedReply { SavedReplyId = Guid.NewGuid() };
                context.SavedReplies.Add(reply);
            }
            reply.Name = request.Name!.Trim();
            reply.Body = request.Body!.Trim();
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToSavedRepliesModelAsync(cancellationToken);
        }
    }

    [Authorize(Policy = PolicyNames.ClientDelete)]
    public record DeleteSavedReplyCommand(Guid SavedReplyId) : IRequest<SavedRepliesModel>;

    public class DeleteSavedReplyCommandHandler(ElysianContext context) : IRequestHandler<DeleteSavedReplyCommand, SavedRepliesModel>
    {
        public async Task<SavedRepliesModel> Handle(DeleteSavedReplyCommand request, CancellationToken cancellationToken)
        {
            var reply = await context.SavedReplies.FirstOrDefaultAsync(r => r.SavedReplyId == request.SavedReplyId, cancellationToken)
                ?? throw new NotFoundException(SavedReplies.NotFound);
            context.SavedReplies.Remove(reply);
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToSavedRepliesModelAsync(cancellationToken);
        }
    }
}
