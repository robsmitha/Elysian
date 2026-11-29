using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking.Models;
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
    public record GetBookingSessionsQuery(string? PreviewKey = null) : IRequest<List<BookingSessionModel>>
    {
        // Keeps the key out of logging
        public override string ToString() => nameof(GetBookingSessionsQuery);
    }

    public class GetBookingSessionsQueryHandler(ElysianContext context, IPhotoStorage photoStorage,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, Payments.Deposits deposits)
        : IRequestHandler<GetBookingSessionsQuery, List<BookingSessionModel>>
    {
        public async Task<List<BookingSessionModel>> Handle(GetBookingSessionsQuery request, CancellationToken cancellationToken)
        {
            var tenantIdentifier = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;
            var rows = await context.QuerySessions().ToListAsync(cancellationToken);
            var deposit = await deposits.ActiveAsync(deposits.Opens(request.PreviewKey), cancellationToken);
            return rows.Select(r => r.ToModel(photoStorage, tenantIdentifier, deposit)).ToList();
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
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, Payments.Deposits deposits)
        : IRequestHandler<GetBookingSessionQuery, BookingSessionModel>
    {
        public async Task<BookingSessionModel> Handle(GetBookingSessionQuery request, CancellationToken cancellationToken)
        {
            var tenantIdentifier = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;
            var row = await context.FindSessionAsync(request.Slug, cancellationToken) ?? throw new NotFoundException();
            return row.ToModel(photoStorage, tenantIdentifier, await deposits.ActiveAsync(deposits.Opens(request.PreviewKey), cancellationToken));
        }
    }
}
