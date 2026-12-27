using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using MediatR;

namespace Elysian.Application.Features.Samples
{
    /// <summary>What on the site is still a sample, and whether it could be filled with some</summary>
    [Authorize(Policy = PolicyNames.SiteRead)]
    public record GetSampleContentQuery : IRequest<SampleContentModel>;

    public class GetSampleContentQueryHandler(SampleContentService samples) : IRequestHandler<GetSampleContentQuery, SampleContentModel>
    {
        public Task<SampleContentModel> Handle(GetSampleContentQuery request, CancellationToken cancellationToken) => samples.SummaryAsync(cancellationToken);
    }

    /// <summary>Fills the site's empty places with samples. Nothing the owner has is changed.</summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record AddSampleContentCommand(string? Specialty, string? FirstName = null, string? City = null) : IRequest<SampleContentModel>
    {
        // Keeps the owner's name out of request logging
        public override string ToString() => nameof(AddSampleContentCommand);
    }

    public class AddSampleContentCommandValidator : AbstractValidator<AddSampleContentCommand>
    {
        public AddSampleContentCommandValidator(SampleContentCatalog catalog, IMultiTenantContextAccessor<ElysianTenantInfo>? tenant = null)
        {
            // The set a site of this one's kind is filled from, looked up when asked: a validator may outlive a request
            SampleContentCatalog Own() => catalog.Of(tenant?.MultiTenantContext?.TenantInfo?.Platform);
            // A set with one kind of site has nothing to choose, so nothing need be said
            RuleFor(v => v.Specialty).Must(s => string.IsNullOrEmpty(s) ? Own().Specialties.Count == 1 : Own().Specialties.ContainsKey(s))
                .WithMessage("Choose what you mostly photograph.");
            RuleFor(v => v.FirstName).MaximumLength(30).WithMessage("Your first name must be 30 characters or fewer.");
            RuleFor(v => v.City).MaximumLength(40).WithMessage("The city must be 40 characters or fewer.");
        }
    }

    public class AddSampleContentCommandHandler(SampleContentService samples) : IRequestHandler<AddSampleContentCommand, SampleContentModel>
    {
        public async Task<SampleContentModel> Handle(AddSampleContentCommand request, CancellationToken cancellationToken)
        {
            await samples.AddAsync(new SampleAsk(request.Specialty, request.FirstName, request.City), cancellationToken);
            return await samples.SummaryAsync(cancellationToken);
        }
    }

    /// <summary>Removes everything that is still a sample, or one page's sample wording</summary>
    /// <param name="Wording">The page whose wording to remove (<see cref="SampleItem.Id"/> of a "wording" item); left out, everything goes</param>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record RemoveSampleContentCommand(string? Wording = null) : IRequest<SampleContentModel>;

    public class RemoveSampleContentCommandHandler(SampleContentService samples) : IRequestHandler<RemoveSampleContentCommand, SampleContentModel>
    {
        public async Task<SampleContentModel> Handle(RemoveSampleContentCommand request, CancellationToken cancellationToken)
        {
            await samples.RemoveAsync(string.IsNullOrWhiteSpace(request.Wording) ? null : request.Wording, republish: true, cancellationToken);
            return await samples.SummaryAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Gives a new site the samples that were asked for when it was made. Sent by the host's tenant-jobs
    /// queue, never from a route, so it carries no [Authorize]. Safe to run twice.
    /// </summary>
    public record SeedSampleContentCommand : IRequest<string>;

    public class SeedSampleContentCommandHandler(SampleContentService samples) : IRequestHandler<SeedSampleContentCommand, string>
    {
        public async Task<string> Handle(SeedSampleContentCommand request, CancellationToken cancellationToken)
        {
            try
            {
                return await samples.AddAsync(null, cancellationToken) ? "Added the samples" : "The samples were already there";
            }
            catch (ConflictException ex)
            {
                // No template or no samples on this host: trying again would say the same
                return $"Skipped: {ex.Message}";
            }
        }
    }
}
