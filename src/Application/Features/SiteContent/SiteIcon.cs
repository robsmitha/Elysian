using Elysian.Application.Exceptions;
using Elysian.Application.Features.Placements.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation.Results;
using MediatR;

namespace Elysian.Application.Features.SiteContent
{
    /// <summary>
    /// Where a site's icon files are and what one may be. They live beside its logo, in the folder of the
    /// site's reserved images, under a name no slot has.
    /// </summary>
    public static class SiteIconPaths
    {
        /// <summary>The most an upload may weigh, as a logo's</summary>
        public const int MaxUploadBytes = SiteLogoPaths.MaxUploadBytes;

        /// <summary>
        /// The sides the files are made in, in pixels: 32 for a browser tab, 48 for a search result, 180 for an
        /// iPhone's home screen and 192 for an Android one. One is made only when the upload is at least that large.
        /// </summary>
        public static readonly IReadOnlyList<int> Sizes = [32, 48, 180, 192];

        /// <summary>Smaller than this on its shorter side, an upload can't make even the smallest file</summary>
        public const int MinSide = 32;

        /// <summary>An icon is square. An upload this much longer than it is wide, or the other way, is a logo or a photo.</summary>
        public const double MaxStretch = 1.5;

        /// <summary>{tenant}/icon-{version}-{size}.png</summary>
        public static string File(string tenantIdentifier, long version, int size) => $"{tenantIdentifier}/icon-{version}-{size}.png";

        /// <summary>The sizes there are files for, for an icon whose largest is <paramref name="size"/></summary>
        public static IEnumerable<int> SizesUpTo(int size) => Sizes.Where(s => s <= size);

        public static bool IsWellFormed(SiteContentIcon icon) =>
            icon.Version is > 0 and < 100_000_000_000 && Sizes.Contains(icon.Size);
    }

    /// <summary>
    /// Sets the site's icon from an uploaded picture, in the draft. Visitors' browsers show it once the draft is
    /// published. The upload is drawn again as a few small PNG files and never served as it arrived.
    /// </summary>
    /// <param name="Content">The file as uploaded: a PNG, JPEG or WebP image, or an .ico file</param>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record UploadSiteIconCommand(byte[]? Content) : IRequest<SiteContentDocument>;

    public class UploadSiteIconCommandHandler(ElysianContext context, SiteContentReader reader, ISiteIconRenderer renderer,
        TimeProvider timeProvider, IPlacementStore? store = null) : IRequestHandler<UploadSiteIconCommand, SiteContentDocument>
    {
        public async Task<SiteContentDocument> Handle(UploadSiteIconCommand request, CancellationToken cancellationToken)
        {
            var template = reader.Template();
            if (store == null)
            {
                throw new ConflictException("Images can't be stored on this host, so an icon can't be uploaded.");
            }
            if (request.Content is not { Length: > 0 })
            {
                throw new CustomValidationException([new ValidationFailure("icon", "Choose an image to upload.")]);
            }
            if (request.Content.Length > SiteIconPaths.MaxUploadBytes)
            {
                throw new CustomValidationException([new ValidationFailure("icon", $"An icon must be {SiteIconPaths.MaxUploadBytes / 1024 / 1024} MB or smaller.")]);
            }

            var files = await renderer.RenderAsync(request.Content, cancellationToken);

            // A new name every time: the files of the icon visitors see now are left exactly as they are
            var now = timeProvider.GetUtcNow();
            var icon = new SiteContentIcon(now.ToUnixTimeSeconds(), files.Size);
            var tenant = reader.Tenant.Identifier!;
            var metadata = new PlacementMetadata("icon", PlacementSource.Explicit, null, files.Size, now);
            // The largest last, as a placement's are
            foreach (var (size, png) in files.Files.OrderBy(f => f.Key))
            {
                await store.UploadAsync(SiteIconPaths.File(tenant, icon.Version, size), png, metadata, cancellationToken);
            }

            return await SiteLogoDraft.SetAsync(context, reader, template, content => content.WithIcon(icon), cancellationToken);
        }
    }

    /// <summary>
    /// Takes the icon out of the draft, so browsers show their own blank one again once published. The files
    /// stay: the published site may still be using them, and an earlier version can be gone back to.
    /// </summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record RemoveSiteIconCommand : IRequest<SiteContentDocument>;

    public class RemoveSiteIconCommandHandler(ElysianContext context, SiteContentReader reader) : IRequestHandler<RemoveSiteIconCommand, SiteContentDocument>
    {
        public Task<SiteContentDocument> Handle(RemoveSiteIconCommand request, CancellationToken cancellationToken) =>
            SiteLogoDraft.SetAsync(context, reader, reader.Template(), content => content.WithIcon(null), cancellationToken);
    }
}
