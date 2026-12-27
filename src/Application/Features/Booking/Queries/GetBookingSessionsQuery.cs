using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking.Models;
using Elysian.Application.Features.Samples;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Booking.Queries
{
    /// <summary>
    /// Public, anonymous list of every session product (bookable or not) in display order
    /// </summary>
    /// <param name="PreviewKey">The key of the site's payments preview link, when the visitor's browser holds one. Set by the host from a header.</param>
    /// <param name="Samples">
    /// Sample sessions too, where visitors don't see them yet: for the owner's own list. They are the same
    /// stock wording on every site, so there is nothing in them to keep from anyone who asks.
    /// </param>
    public record GetBookingSessionsQuery(string? PreviewKey = null, bool Samples = false) : IRequest<List<BookingSessionModel>>
    {
        // Keeps the key out of logging
        public override string ToString() => nameof(GetBookingSessionsQuery);
    }

    public class GetBookingSessionsQueryHandler(ElysianContext context, IPhotoStorage photoStorage,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, Payments.Deposits deposits, SampleContentCatalog? samples = null)
        : IRequestHandler<GetBookingSessionsQuery, List<BookingSessionModel>>
    {
        public async Task<List<BookingSessionModel>> Handle(GetBookingSessionsQuery request, CancellationToken cancellationToken)
        {
            var tenantIdentifier = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;
            var rows = await context.QuerySessions().ToListAsync(cancellationToken);
            if (!request.Samples && rows.Any(r => r.Session.IsSample) && !await context.SamplesShownAsync(cancellationToken))
            {
                rows.RemoveAll(r => r.Session.IsSample);
            }
            var test = deposits.Tests(request.PreviewKey);
            var deposit = await deposits.ActiveAsync(test, cancellationToken);
            return rows.Select(r => r.ToModel(photoStorage, tenantIdentifier, deposit, samples) with { IsTest = test }).ToList();
        }
    }

    /// <summary>
    /// Public, anonymous read of one session by its slug; 404 when there's no such session
    /// </summary>
    /// <param name="PreviewKey">As on <see cref="GetBookingSessionsQuery"/></param>
    public record GetBookingSessionQuery(string Slug, string? PreviewKey = null) : IRequest<BookingSessionModel>
    {
        // Keeps the key out of logging
        public override string ToString() => $"{nameof(GetBookingSessionQuery)} {{ Slug = {Slug} }}";
    }

    public class GetBookingSessionQueryHandler(ElysianContext context, IPhotoStorage photoStorage,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, Payments.Deposits deposits, SampleContentCatalog? samples = null)
        : IRequestHandler<GetBookingSessionQuery, BookingSessionModel>
    {
        public async Task<BookingSessionModel> Handle(GetBookingSessionQuery request, CancellationToken cancellationToken)
        {
            var tenantIdentifier = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;
            var row = await context.FindSessionAsync(request.Slug, cancellationToken) ?? throw new NotFoundException();
            if (row.Session.IsSample && !await context.SamplesShownAsync(cancellationToken))
            {
                throw new NotFoundException();
            }
            var test = deposits.Tests(request.PreviewKey);
            return row.ToModel(photoStorage, tenantIdentifier, await deposits.ActiveAsync(test, cancellationToken), samples) with { IsTest = test };
        }
    }
}
