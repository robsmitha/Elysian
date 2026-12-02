using System.Text.Json;
using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Security;
using FluentValidation;
using MediatR;

namespace Elysian.Application.Features.Assistant.Commands
{
    /// <summary>
    /// One request on a plan page (docs/agent-first-plan.md §4). Anyone who can read budgets can ask and see the draft;
    /// applying it needs budget write (C10).
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record AskPlannerCommand(string Request, List<AssistantTurn>? History, DateOnly? Today, string? Page, string? PageMonth, Guid? DraftId, Guid? ConversationId)
        : IRequest<PlannerReply>;

    public class AskPlannerCommandValidator : AbstractValidator<AskPlannerCommand>
    {
        /// <summary>Longer than a drawer question: a plan is often a paragraph</summary>
        public const int MaxRequest = 2000;

        public AskPlannerCommandValidator()
        {
            RuleFor(c => c.Request).NotEmpty().WithMessage("Say what you’d like to plan.")
                .MaximumLength(MaxRequest).WithMessage($"Keep requests under {MaxRequest} characters.");
            RuleFor(c => c.History).Must(h => h == null || h.Count <= AskAssistantCommandValidator.MaxHistory).WithMessage("The conversation is too long; start a new one.");
            RuleForEach(c => c.History).ChildRules(turn =>
            {
                turn.RuleFor(t => t.Role).Must(r => r is "user" or "assistant").WithMessage("Unknown role.");
                turn.RuleFor(t => t.Text).NotNull().MaximumLength(MaxRequest);
            });
            RuleFor(c => c.Page).MaximumLength(40);
            RuleFor(c => c.PageMonth).Matches(@"^\d{4}-\d{2}$").When(c => c.PageMonth != null);
        }
    }

    public class AskPlannerCommandHandler(IAssistantService assistant, IClaimsPrincipalAccessor principal, IIdentityService identity)
        : IRequestHandler<AskPlannerCommand, PlannerReply>
    {
        public async Task<PlannerReply> Handle(AskPlannerCommand request, CancellationToken cancellationToken)
        {
            var user = await identity.GetOrCreateAsync(principal.Principal!);
            var canChange = await identity.AuthorizeAsync(user, PolicyNames.BudgetWrite);
            return await assistant.AskPlannerAsync(principal.UserId!,
                new AskPlannerRequest(request.Request, request.History, request.Today, request.Page, request.PageMonth, request.DraftId, request.ConversationId, canChange),
                cancellationToken);
        }
    }

    // ---- drafts ----

    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetAssistantDraftQuery(Guid DraftId, DateOnly? Today = null) : IRequest<AssistantDraftModel>;

    public class GetAssistantDraftQueryHandler(IAssistantDraftService drafts, IClaimsPrincipalAccessor principal, IIdentityService identity)
        : IRequestHandler<GetAssistantDraftQuery, AssistantDraftModel>
    {
        public async Task<AssistantDraftModel> Handle(GetAssistantDraftQuery request, CancellationToken cancellationToken)
        {
            var user = await identity.GetOrCreateAsync(principal.Principal!);
            var canChange = await identity.AuthorizeAsync(user, PolicyNames.BudgetWrite);
            return await drafts.GetDraftAsync(principal.UserId!, request.DraftId, canChange, request.Today, cancellationToken);
        }
    }

    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record ListAssistantDraftsQuery : IRequest<List<AssistantDraftSummary>>;

    public class ListAssistantDraftsQueryHandler(IAssistantDraftService drafts, IClaimsPrincipalAccessor principal)
        : IRequestHandler<ListAssistantDraftsQuery, List<AssistantDraftSummary>>
    {
        public Task<List<AssistantDraftSummary>> Handle(ListAssistantDraftsQuery request, CancellationToken cancellationToken) =>
            drafts.ListDraftsAsync(principal.UserId!, cancellationToken);
    }

    /// <summary>The person tapped Apply. Needs budget write. Claude never calls this; only the plan pages do.</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record ConfirmAssistantDraftCommand(Guid DraftId, List<Guid>? Without, DateOnly? Today = null) : IRequest<AssistantDraftResult>;

    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record CancelAssistantDraftCommand(Guid DraftId) : IRequest<AssistantDraftResult>;

    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record UndoAssistantDraftCommand(Guid DraftId) : IRequest<AssistantDraftResult>;

    /// <summary>The person edited one change in a draft (an amount, a date). It's checked and worked out again.</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record ReviseAssistantDraftCommand(Guid DraftId, Guid ActionId, JsonElement Patch, DateOnly? Today = null) : IRequest<AssistantDraftModel>;

    public class ConfirmAssistantDraftCommandValidator : AbstractValidator<ConfirmAssistantDraftCommand>
    {
        public ConfirmAssistantDraftCommandValidator()
        {
            RuleFor(c => c.DraftId).NotEmpty();
            RuleFor(c => c.Without).Must(w => w == null || w.Count <= 100);
        }
    }

    public class ReviseAssistantDraftCommandValidator : AbstractValidator<ReviseAssistantDraftCommand>
    {
        public ReviseAssistantDraftCommandValidator()
        {
            RuleFor(c => c.DraftId).NotEmpty();
            RuleFor(c => c.ActionId).NotEmpty();
            RuleFor(c => c.Patch).Must(p => p.ValueKind == JsonValueKind.Object && p.GetRawText().Length <= 8000).WithMessage("Nothing to change.");
        }
    }

    public class ConfirmAssistantDraftCommandHandler(IAssistantDraftService drafts, IClaimsPrincipalAccessor principal)
        : IRequestHandler<ConfirmAssistantDraftCommand, AssistantDraftResult>
    {
        public Task<AssistantDraftResult> Handle(ConfirmAssistantDraftCommand request, CancellationToken cancellationToken) =>
            drafts.ConfirmDraftAsync(principal.UserId!, request.DraftId, request.Without, request.Today, cancellationToken);
    }

    public class CancelAssistantDraftCommandHandler(IAssistantDraftService drafts, IClaimsPrincipalAccessor principal)
        : IRequestHandler<CancelAssistantDraftCommand, AssistantDraftResult>
    {
        public Task<AssistantDraftResult> Handle(CancelAssistantDraftCommand request, CancellationToken cancellationToken) =>
            drafts.CancelDraftAsync(principal.UserId!, request.DraftId, cancellationToken);
    }

    public class UndoAssistantDraftCommandHandler(IAssistantDraftService drafts, IClaimsPrincipalAccessor principal)
        : IRequestHandler<UndoAssistantDraftCommand, AssistantDraftResult>
    {
        public Task<AssistantDraftResult> Handle(UndoAssistantDraftCommand request, CancellationToken cancellationToken) =>
            drafts.UndoDraftAsync(principal.UserId!, request.DraftId, cancellationToken);
    }

    public class ReviseAssistantDraftCommandHandler(IAssistantDraftService drafts, IClaimsPrincipalAccessor principal)
        : IRequestHandler<ReviseAssistantDraftCommand, AssistantDraftModel>
    {
        public Task<AssistantDraftModel> Handle(ReviseAssistantDraftCommand request, CancellationToken cancellationToken) =>
            drafts.ReviseDraftAsync(principal.UserId!, request.DraftId, request.ActionId, request.Patch, request.Today, cancellationToken);
    }

    // ---- history (docs/agent-first-plan.md §12) ----

    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record ListAssistantHistoryQuery : IRequest<List<AssistantConversationSummary>>;

    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetAssistantConversationQuery(Guid ConversationId) : IRequest<AssistantConversationModel>;

    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record DeleteAssistantConversationCommand(Guid ConversationId) : IRequest<Unit>;

    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record DeleteAssistantHistoryCommand : IRequest<int>;

    /// <summary>"Keep my history" on or off, for the person asking</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record SetAssistantKeepHistoryCommand(bool Keep) : IRequest<Unit>;

    /// <summary>For the nightly timer: removes conversations older than the kept period, for every person</summary>
    public record CleanUpAssistantHistoryCommand(int Months = 12) : IRequest<int>;

    public class AssistantHistoryHandlers(IAssistantHistoryService history, IClaimsPrincipalAccessor principal) :
        IRequestHandler<ListAssistantHistoryQuery, List<AssistantConversationSummary>>,
        IRequestHandler<GetAssistantConversationQuery, AssistantConversationModel>,
        IRequestHandler<DeleteAssistantConversationCommand, Unit>,
        IRequestHandler<DeleteAssistantHistoryCommand, int>,
        IRequestHandler<SetAssistantKeepHistoryCommand, Unit>,
        IRequestHandler<CleanUpAssistantHistoryCommand, int>
    {
        public Task<List<AssistantConversationSummary>> Handle(ListAssistantHistoryQuery request, CancellationToken cancellationToken) =>
            history.ListAsync(principal.UserId!, cancellationToken);

        public Task<AssistantConversationModel> Handle(GetAssistantConversationQuery request, CancellationToken cancellationToken) =>
            history.GetAsync(principal.UserId!, request.ConversationId, cancellationToken);

        public async Task<Unit> Handle(DeleteAssistantConversationCommand request, CancellationToken cancellationToken)
        {
            await history.DeleteAsync(principal.UserId!, request.ConversationId, cancellationToken);
            return Unit.Value;
        }

        public Task<int> Handle(DeleteAssistantHistoryCommand request, CancellationToken cancellationToken) =>
            history.DeleteAllAsync(principal.UserId!, cancellationToken);

        public async Task<Unit> Handle(SetAssistantKeepHistoryCommand request, CancellationToken cancellationToken)
        {
            await history.SetKeepAsync(principal.UserId!, request.Keep, cancellationToken);
            return Unit.Value;
        }

        public Task<int> Handle(CleanUpAssistantHistoryCommand request, CancellationToken cancellationToken) =>
            history.CleanupAsync(request.Months, cancellationToken);
    }
}
