using Elysian.Application.Exceptions;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Studio;
using Elysian.Application.Features.Testimonials.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Testimonials.Commands
{
    // What the photographer does with testimonials. Each change that alters what the site shows puts it on
    // the site at once (SiteExtrasPublisher), the way a change to a story does: there is no draft of these.

    public interface ITestimonialWords
    {
        string? Quote { get; }
        string? Name { get; }
        string? Detail { get; }
    }

    public static class TestimonialRules
    {
        public const string NoPhoto = "That photo isn't in your library any more. Choose another.";

        /// <summary>The photo to keep beside a testimonial: one of this site's, or none</summary>
        public static async Task<Guid?> PhotoAsync(ElysianContext context, Guid? photoId, CancellationToken cancellationToken) =>
            photoId is not { } id ? null
                : await context.Photos.AnyAsync(p => p.PhotoId == id, cancellationToken) ? id : throw new ConflictException(NoPhoto);

        public static void Apply<T>(AbstractValidator<T> validator) where T : ITestimonialWords
        {
            validator.RuleFor(v => v.Quote)
                .Must(q => SiteTestimonials.CleanQuote(q).Length > 0).WithMessage("Enter what they said.")
                .Must(q => SiteTestimonials.CleanQuote(q).Length <= Testimonial.MaxQuoteLength).WithMessage($"Keep it to {Testimonial.MaxQuoteLength:N0} characters or fewer.")
                .Must(q => !(q ?? string.Empty).Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))).WithMessage("It has characters that can't be shown.");
            validator.RuleFor(v => v.Name)
                .Must(n => SiteTestimonials.CleanLine(n) != null).WithMessage("Enter the name to show with it.")
                .Must(n => (SiteTestimonials.CleanLine(n)?.Length ?? 0) <= Testimonial.MaxNameLength).WithMessage($"A name must be {Testimonial.MaxNameLength} characters or fewer.")
                .Must(n => !(n ?? string.Empty).Any(char.IsControl)).WithMessage("A name must be a single line.");
            validator.RuleFor(v => v.Detail)
                .Must(d => (SiteTestimonials.CleanLine(d)?.Length ?? 0) <= Testimonial.MaxDetailLength).WithMessage($"The line under the name must be {Testimonial.MaxDetailLength} characters or fewer.")
                .Must(d => !(d ?? string.Empty).Any(char.IsControl)).WithMessage("The line under the name must be a single line.");
        }

        public static void Set(Testimonial testimonial, ITestimonialWords words)
        {
            testimonial.Quote = SiteTestimonials.CleanQuote(words.Quote);
            testimonial.Name = SiteTestimonials.CleanLine(words.Name)!;
            testimonial.Detail = SiteTestimonials.CleanLine(words.Detail);
        }

        /// <exception cref="ConflictException">The site already shows as many as it can</exception>
        public static async Task RequireRoomAsync(ElysianContext context, Guid except, CancellationToken cancellationToken)
        {
            if (await context.Testimonials.CountAsync(t => t.Status == TestimonialStatuses.Shown && !t.IsSample && t.TestimonialId != except, cancellationToken) >= Testimonial.MaxShown)
            {
                throw new ConflictException(SiteTestimonials.TooMany);
            }
        }

        public static async Task<int> NextOrderAsync(ElysianContext context, CancellationToken cancellationToken) =>
            (await context.Testimonials.MaxAsync(t => (int?)t.SortOrder, cancellationToken) ?? 0) + 1;
    }

    /// <summary>What the manage commands share: save, put it on the site, answer with the whole list</summary>
    public abstract class TestimonialChange(ElysianContext context, TimeProvider timeProvider, SiteExtrasPublisher? publisher)
    {
        protected ElysianContext Context => context;

        protected async Task<TestimonialsModel> SavedAsync(CancellationToken cancellationToken)
        {
            await context.SaveChangesAsync(cancellationToken);
            var onSite = publisher != null && await publisher.PublishAsync(cancellationToken);
            return await context.ToTestimonialsModelAsync(timeProvider, publisher, onSite, cancellationToken);
        }

        protected async Task<Testimonial> RequireAsync(Guid id, CancellationToken cancellationToken) =>
            await context.Testimonials.FirstOrDefaultAsync(t => t.TestimonialId == id, cancellationToken) ?? throw new NotFoundException(SiteTestimonials.NotFound);
    }

    /// <summary>A testimonial the photographer types in themselves. Shown at once unless they say otherwise.</summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record CreateTestimonialCommand(string? Quote, string? Name, string? Detail = null, bool Show = true, Guid? PhotoId = null) : IRequest<TestimonialsModel>, ITestimonialWords;

    public class CreateTestimonialCommandValidator : AbstractValidator<CreateTestimonialCommand>
    {
        public CreateTestimonialCommandValidator() => TestimonialRules.Apply(this);
    }

    public class CreateTestimonialCommandHandler(ElysianContext context, TimeProvider timeProvider, SiteExtrasPublisher? publisher = null)
        : TestimonialChange(context, timeProvider, publisher), IRequestHandler<CreateTestimonialCommand, TestimonialsModel>
    {
        public async Task<TestimonialsModel> Handle(CreateTestimonialCommand request, CancellationToken cancellationToken)
        {
            if (request.Show)
            {
                await TestimonialRules.RequireRoomAsync(Context, Guid.Empty, cancellationToken);
            }
            var testimonial = new Testimonial
            {
                TestimonialId = Guid.NewGuid(),
                Status = request.Show ? TestimonialStatuses.Shown : TestimonialStatuses.Hidden,
                Source = TestimonialSources.Owner,
                SortOrder = await TestimonialRules.NextOrderAsync(Context, cancellationToken),
            };
            TestimonialRules.Set(testimonial, request);
            testimonial.PhotoId = await TestimonialRules.PhotoAsync(Context, request.PhotoId, cancellationToken);
            Context.Testimonials.Add(testimonial);
            return await SavedAsync(cancellationToken);
        }
    }

    /// <summary>Changes the words. A client's own may be tidied before they are shown.</summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record UpdateTestimonialCommand(Guid TestimonialId, string? Quote, string? Name, string? Detail = null, Guid? PhotoId = null) : IRequest<TestimonialsModel>, ITestimonialWords;

    public class UpdateTestimonialCommandValidator : AbstractValidator<UpdateTestimonialCommand>
    {
        public UpdateTestimonialCommandValidator() => TestimonialRules.Apply(this);
    }

    public class UpdateTestimonialCommandHandler(ElysianContext context, TimeProvider timeProvider, SiteExtrasPublisher? publisher = null)
        : TestimonialChange(context, timeProvider, publisher), IRequestHandler<UpdateTestimonialCommand, TestimonialsModel>
    {
        public async Task<TestimonialsModel> Handle(UpdateTestimonialCommand request, CancellationToken cancellationToken)
        {
            var testimonial = await RequireAsync(request.TestimonialId, cancellationToken);
            if (testimonial is { IsSample: true, Status: TestimonialStatuses.Shown })
            {
                await TestimonialRules.RequireRoomAsync(Context, testimonial.TestimonialId, cancellationToken);
            }
            TestimonialRules.Set(testimonial, request);
            // Whoever edits a sample has made it their own
            testimonial.IsSample = false;
            testimonial.PhotoId = await TestimonialRules.PhotoAsync(Context, request.PhotoId, cancellationToken);
            return await SavedAsync(cancellationToken);
        }
    }

    /// <summary>Shows one on the site, or takes it off. Showing a waiting one is how a client's words are approved.</summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record SetTestimonialStatusCommand(Guid TestimonialId, string? Status) : IRequest<TestimonialsModel>;

    public class SetTestimonialStatusCommandValidator : AbstractValidator<SetTestimonialStatusCommand>
    {
        public SetTestimonialStatusCommandValidator()
        {
            RuleFor(v => v.Status)
                .Must(s => TestimonialStatuses.Find(s) is TestimonialStatuses.Shown or TestimonialStatuses.Hidden)
                .WithMessage("Choose to show it or to hide it.");
        }
    }

    public class SetTestimonialStatusCommandHandler(ElysianContext context, TimeProvider timeProvider, SiteExtrasPublisher? publisher = null)
        : TestimonialChange(context, timeProvider, publisher), IRequestHandler<SetTestimonialStatusCommand, TestimonialsModel>
    {
        public async Task<TestimonialsModel> Handle(SetTestimonialStatusCommand request, CancellationToken cancellationToken)
        {
            var testimonial = await RequireAsync(request.TestimonialId, cancellationToken);
            var status = TestimonialStatuses.Find(request.Status)!;
            if (status == TestimonialStatuses.Shown && testimonial.Status != TestimonialStatuses.Shown)
            {
                if (!testimonial.IsSample)
                {
                    await TestimonialRules.RequireRoomAsync(Context, testimonial.TestimonialId, cancellationToken);
                }
                // Newly shown goes last
                testimonial.SortOrder = await TestimonialRules.NextOrderAsync(Context, cancellationToken);
            }
            testimonial.Status = status;
            return await SavedAsync(cancellationToken);
        }
    }

    /// <summary>The order the site shows them in: every shown one's id, first to last</summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record ReorderTestimonialsCommand(IReadOnlyList<Guid>? Order) : IRequest<TestimonialsModel>;

    public class ReorderTestimonialsCommandHandler(ElysianContext context, TimeProvider timeProvider, SiteExtrasPublisher? publisher = null)
        : TestimonialChange(context, timeProvider, publisher), IRequestHandler<ReorderTestimonialsCommand, TestimonialsModel>
    {
        public async Task<TestimonialsModel> Handle(ReorderTestimonialsCommand request, CancellationToken cancellationToken)
        {
            var order = (request.Order ?? []).Distinct().ToList();
            var shown = await Context.Testimonials.Where(t => t.Status == TestimonialStatuses.Shown).ToListAsync(cancellationToken);
            // One left out of the list keeps its place after the ones that were named
            var place = 0;
            foreach (var testimonial in shown.OrderBy(t => order.IndexOf(t.TestimonialId) is var at && at < 0 ? int.MaxValue : at).ThenBy(t => t.SortOrder))
            {
                testimonial.SortOrder = ++place;
            }
            return await SavedAsync(cancellationToken);
        }
    }

    /// <summary>Removes one for good</summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record DeleteTestimonialCommand(Guid TestimonialId) : IRequest<TestimonialsModel>;

    public class DeleteTestimonialCommandHandler(ElysianContext context, TimeProvider timeProvider, SiteExtrasPublisher? publisher = null)
        : TestimonialChange(context, timeProvider, publisher), IRequestHandler<DeleteTestimonialCommand, TestimonialsModel>
    {
        public async Task<TestimonialsModel> Handle(DeleteTestimonialCommand request, CancellationToken cancellationToken)
        {
            var testimonial = await Context.Testimonials.FirstOrDefaultAsync(t => t.TestimonialId == request.TestimonialId, cancellationToken);
            if (testimonial != null)
            {
                Context.Testimonials.Remove(testimonial);
            }
            return await SavedAsync(cancellationToken);
        }
    }

    // ---- Asking a client

    /// <summary>
    /// Emails a client a link to a page on the site where they can write a few words. The link works once,
    /// for <see cref="TestimonialRequest.DaysToAnswer"/> days. What they write waits for the photographer.
    /// </summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record AskForTestimonialCommand(string? Name, string? Email, string? Note = null, Guid? ContactId = null) : IRequest<TestimonialsModel>
    {
        public override string ToString() => nameof(AskForTestimonialCommand);
    }

    public class AskForTestimonialCommandValidator : AbstractValidator<AskForTestimonialCommand>
    {
        public const int MaxNoteLength = 1000;

        public AskForTestimonialCommandValidator()
        {
            RuleFor(v => v.Name).NotEmpty().WithMessage("Enter their name.").MaximumLength(StudioContact.MaxNameLength).WithMessage($"A name must be {StudioContact.MaxNameLength} characters or fewer.");
            RuleFor(v => v.Email)
                .NotEmpty().WithMessage("Enter their email.")
                .MaximumLength(StudioContact.MaxEmailLength).WithMessage("Enter a valid email address.")
                .EmailAddress().WithMessage("Enter a valid email address.");
            RuleFor(v => v.Note).MaximumLength(MaxNoteLength).WithMessage($"A note must be {MaxNoteLength:N0} characters or fewer.");
        }
    }

    public class AskForTestimonialCommandHandler(ElysianContext context, IEmailService emailService, ITenantSettings<ResendSettings> resendSettings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider, SiteExtrasPublisher? publisher = null)
        : IRequestHandler<AskForTestimonialCommand, TestimonialsModel>
    {
        public const string NoAddress = "Your site has no address yet, so there is nowhere for the link to lead.";
        public const string PagePath = "/client/testimonial";

        public async Task<TestimonialsModel> Handle(AskForTestimonialCommand request, CancellationToken cancellationToken)
        {
            var site = await context.PrimaryUrlAsync(cancellationToken) ?? throw new ConflictException(NoAddress);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!;
            var siteName = string.IsNullOrWhiteSpace(tenant.Name) ? tenant.Identifier! : tenant.Name.Trim();
            var now = timeProvider.GetUtcNow();
            var email = StudioContacts.NormalizeEmail(request.Email);
            var name = request.Name!.Trim();

            var token = BookingLinkTokens.New();
            var asked = new TestimonialRequest
            {
                RequestId = Guid.NewGuid(),
                TokenHash = BookingLinkTokens.Hash(token),
                Name = name,
                Email = email,
                ContactId = request.ContactId,
                ExpiresAt = now.AddDays(TestimonialRequest.DaysToAnswer),
            };

            // The token is in the fragment, which a browser never sends to a server: it stays out of logs
            var link = $"{site}{PagePath}#{token}";
            var replyTo = await context.OwnerAddressAsync(resendSettings.Value, cancellationToken);
            // Sent first: a request whose email never left is not kept
            await emailService.SendAsync(SiteTestimonials.AskEmail(siteName, email, name, link, request.Note, replyTo), cancellationToken);

            context.TestimonialRequests.Add(asked);
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToTestimonialsModelAsync(timeProvider, publisher, null, cancellationToken);
        }
    }

    /// <summary>Takes back a request that hasn't been answered: its link stops working</summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record CancelTestimonialRequestCommand(Guid RequestId) : IRequest<TestimonialsModel>;

    public class CancelTestimonialRequestCommandHandler(ElysianContext context, TimeProvider timeProvider, SiteExtrasPublisher? publisher = null)
        : IRequestHandler<CancelTestimonialRequestCommand, TestimonialsModel>
    {
        public async Task<TestimonialsModel> Handle(CancelTestimonialRequestCommand request, CancellationToken cancellationToken)
        {
            var asked = await context.TestimonialRequests.FirstOrDefaultAsync(r => r.RequestId == request.RequestId && r.AnsweredAt == null, cancellationToken);
            if (asked != null)
            {
                context.TestimonialRequests.Remove(asked);
                await context.SaveChangesAsync(cancellationToken);
            }
            return await context.ToTestimonialsModelAsync(timeProvider, publisher, null, cancellationToken);
        }
    }

    /// <summary>
    /// What a client sends from the page their link opens. Open to whoever holds the link, once. It is kept
    /// as plain text and waits: nothing here reaches the site until the photographer shows it.
    /// </summary>
    public record SubmitTestimonialCommand(string? Token, string? Quote, string? Name, string? Detail = null, string? Website = null) : IRequest<bool>, ITestimonialWords
    {
        public override string ToString() => nameof(SubmitTestimonialCommand);
    }

    public class SubmitTestimonialCommandValidator : AbstractValidator<SubmitTestimonialCommand>
    {
        public SubmitTestimonialCommandValidator() => TestimonialRules.Apply(this);
    }

    public class SubmitTestimonialCommandHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<SubmitTestimonialCommand, bool>
    {
        public async Task<bool> Handle(SubmitTestimonialCommand request, CancellationToken cancellationToken)
        {
            // The field no person sees was filled in: a bot. It is told it worked.
            if (!string.IsNullOrWhiteSpace(request.Website))
            {
                return true;
            }

            var now = timeProvider.GetUtcNow();
            var asked = await context.OpenRequestAsync(request.Token, now, cancellationToken)
                ?? throw new NotFoundException(GetTestimonialRequestQueryHandler.NotFound);

            var testimonial = new Testimonial
            {
                TestimonialId = Guid.NewGuid(),
                Status = TestimonialStatuses.Waiting,
                Source = TestimonialSources.Client,
                SortOrder = await TestimonialRules.NextOrderAsync(context, cancellationToken),
                ContactId = asked.ContactId,
                RequestId = asked.RequestId,
                SubmittedAt = now,
            };
            TestimonialRules.Set(testimonial, request);
            context.Testimonials.Add(testimonial);
            asked.AnsweredAt = now;
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
    }
}
