using Elysian.Application.Exceptions;
using Elysian.Application.Features.Photos;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Stays
{
    /// <summary>
    /// The picture of a property's area. Only its town, state and ZIP code are ever sent, and the picture is
    /// kept with the site's own images at an address that never changes, so a page never waits on a map service.
    /// </summary>
    public class StayMaps(ElysianContext context, IMapPictures pictures, IPhotoProcessor processor, IPhotoStorage storage,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, ILogger<StayMaps> logger)
    {
        public const int Width = 1200;
        public const int Height = 600;
        public static readonly IReadOnlyList<int> Widths = [480, 800, 1200];

        public bool CanDraw => pictures.Available;

        public static string? Area(StayProperty property) => property.City == null ? null
            : string.Join(", ", new[] { property.City, property.Region, property.PostalCode }.Where(p => p != null));

        /// <summary>Draws the area when it has changed, or never was drawn. Nothing is saved here, and a map that can't be drawn never stops a save.</summary>
        public async Task DrawAsync(StayProperty property, CancellationToken cancellationToken)
        {
            var entry = context.Entry(property);
            var moved = entry.Property(p => p.City).IsModified || entry.Property(p => p.Region).IsModified || entry.Property(p => p.PostalCode).IsModified;
            if (moved)
            {
                // A map of somewhere else is worse than none
                property.MapKey = null;
            }
            if (property.MapOff || property.MapKey != null || !CanDraw || Area(property) is not { } area)
            {
                return;
            }
            try
            {
                if (await pictures.DrawAsync(area, Width, Height, cancellationToken) is not { } bytes)
                {
                    return;
                }
                using var stream = new MemoryStream(bytes);
                var made = await processor.ProcessAsync(stream, [.. Widths], cancellationToken);
                if (made.Variants.Count != Widths.Count)
                {
                    return;
                }
                var (id, tenant) = (Guid.NewGuid(), multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!);
                foreach (var variant in made.Variants)
                {
                    await storage.UploadVariantAsync(PhotoPaths.Variant(tenant, id, 1, variant.Width), variant.Content, variant.ContentType, cancellationToken);
                }
                property.MapKey = id.ToString("D");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("A property's map couldn't be made ({Kind}); it is tried again the next time its location is saved", ex.GetType().Name);
            }
        }
    }
}
