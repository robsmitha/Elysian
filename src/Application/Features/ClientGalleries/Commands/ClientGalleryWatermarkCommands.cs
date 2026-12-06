using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.ClientGalleries.Commands
{
    /// <summary>
    /// The rules for a site's watermark, each with the words the photographer reads. The admin app checks the
    /// same rules with the same words before it saves.
    /// </summary>
    public static class ClientGalleryWatermarkRules
    {
        public const string Kind = "Choose your logo or a line of text.";
        public const string Position = "Choose where the watermark goes.";
        public const string Size = "Choose a size from 5% to 80%.";
        public const string Opacity = "Choose an opacity from 10% to 100%.";
        public const string Text = "Type the text for your watermark (up to 60 characters).";
        public const string TextColor = "Choose white or black text.";
        public const string NoImage = "Choose your logo file.";
        public const string Changed = "Someone changed the watermark while you were editing. Reload to see their change.";

        public const int MinSize = 5;
        public const int MaxSize = 80;
        public const int MinOpacity = 10;
        public const int MaxOpacity = 100;

        public static readonly IReadOnlyList<string> TextColors = ["white", "black"];
    }

    /// <summary>The site's watermark and every gallery that has "Show my watermark" on, with how far each has got</summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryWatermarkQuery : IRequest<ClientGalleryWatermarkPageModel>;

    public class GetClientGalleryWatermarkQueryHandler(ClientGalleryWatermarkPage page) : IRequestHandler<GetClientGalleryWatermarkQuery, ClientGalleryWatermarkPageModel>
    {
        public Task<ClientGalleryWatermarkPageModel> Handle(GetClientGalleryWatermarkQuery request, CancellationToken cancellationToken) =>
            page.BuildAsync(cancellationToken);
    }

    /// <summary>
    /// A watermark version's image, the PNG the server made, for the admin app's form and preview. Never served
    /// by the images host. Not found for a version of another site, or one whose image has gone.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryWatermarkImageQuery(int Version) : IRequest<byte[]>;

    public class GetClientGalleryWatermarkImageQueryHandler(ElysianContext context, IClientGalleryStorage storage)
        : IRequestHandler<GetClientGalleryWatermarkImageQuery, byte[]>
    {
        public async Task<byte[]> Handle(GetClientGalleryWatermarkImageQuery request, CancellationToken cancellationToken)
        {
            // Inside this site: the query filter and row-level security see to it
            var name = await context.ClientGalleryWatermarks.AsNoTracking()
                .Where(w => w.Version == request.Version && w.ImageName != null)
                .Select(w => w.ImageName)
                .FirstOrDefaultAsync(cancellationToken);
            return (name == null ? null : await storage.ReadWatermarkImageAsync(name, cancellationToken))
                ?? throw new NotFoundException("Watermark image", request.Version);
        }
    }

    /// <summary>
    /// Saves the site's watermark as a new version. The image, when sent, is checked and kept as the server's
    /// own PNG; left out, the current image is kept (a change of position, size or opacity). Every gallery
    /// with the switch on that can be seen is drawn again; each shows the previous version until it is done.
    /// </summary>
    /// <param name="BaseVersion">The version the form was made from; 0 when the site had none</param>
    /// <param name="Kind">"logo" or "text". Text is drawn by the admin app into the image.</param>
    /// <param name="Image">The PNG or WebP, or null to keep the current image</param>
    /// <param name="Size">The mark's longer side as a share of the photo's shorter side, 5 to 80</param>
    /// <param name="Opacity">10 to 100</param>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record SaveClientGalleryWatermarkCommand(int? BaseVersion, string? Kind, string? Text, string? TextColor, byte[]? Image, string? Position,
        int? Size, int? Opacity) : IRequest<ClientGalleryWatermarkPageModel>
    {
        // Keeps the image out of request logging
        public override string ToString() => $"{nameof(SaveClientGalleryWatermarkCommand)} {{ BaseVersion = {BaseVersion}, Kind = {Kind} }}";
    }

    public class SaveClientGalleryWatermarkCommandValidator : AbstractValidator<SaveClientGalleryWatermarkCommand>
    {
        public SaveClientGalleryWatermarkCommandValidator()
        {
            RuleFor(v => v.Kind)
                .Must(k => k is ClientGalleryWatermarkKinds.Logo or ClientGalleryWatermarkKinds.Text)
                .WithMessage(ClientGalleryWatermarkRules.Kind);
            RuleFor(v => v.Position)
                .Must(p => p != null && ClientGalleryWatermarkPositions.All.Contains(p))
                .WithMessage(ClientGalleryWatermarkRules.Position);
            RuleFor(v => v.Size)
                .Must(s => s is >= ClientGalleryWatermarkRules.MinSize and <= ClientGalleryWatermarkRules.MaxSize)
                .WithMessage(ClientGalleryWatermarkRules.Size);
            RuleFor(v => v.Opacity)
                .Must(o => o is >= ClientGalleryWatermarkRules.MinOpacity and <= ClientGalleryWatermarkRules.MaxOpacity)
                .WithMessage(ClientGalleryWatermarkRules.Opacity);
            When(v => v.Kind == ClientGalleryWatermarkKinds.Text, () =>
            {
                RuleFor(v => v.Text)
                    .Must(t => !string.IsNullOrWhiteSpace(t) && t.Trim().Length <= ClientGalleryWatermark.MaxText)
                    .WithMessage(ClientGalleryWatermarkRules.Text);
                RuleFor(v => v.TextColor)
                    .Must(c => c != null && ClientGalleryWatermarkRules.TextColors.Contains(c))
                    .WithMessage(ClientGalleryWatermarkRules.TextColor);
            });
        }
    }

    public class SaveClientGalleryWatermarkCommandHandler(ElysianContext context, IClientGalleryStorage storage, IClientGalleryWatermarkImages images,
        ClientGalleryMarks marks, ClientGalleryWatermarkPage page, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        ILogger<SaveClientGalleryWatermarkCommandHandler> logger)
        : IRequestHandler<SaveClientGalleryWatermarkCommand, ClientGalleryWatermarkPageModel>
    {
        public async Task<ClientGalleryWatermarkPageModel> Handle(SaveClientGalleryWatermarkCommand request, CancellationToken cancellationToken)
        {
            var current = await ClientGalleryWatermarkVersions.RequireBaseAsync(marks, request.BaseVersion, cancellationToken);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            string imageName;
            int width, height;
            bool opaque;
            if (request.Image is { } upload)
            {
                var (image, refusal) = await images.PrepareAsync(upload, cancellationToken);
                if (image == null)
                {
                    throw new CustomValidationException([new ValidationFailure("image", refusal)]);
                }
                // A new name every time: an image a gallery is drawn with is never written over
                imageName = ClientGalleryPaths.WatermarkImage(tenant, Guid.NewGuid());
                await storage.WriteWatermarkImageAsync(imageName, image.Png, cancellationToken);
                (width, height, opaque) = (image.Width, image.Height, image.Opaque);
            }
            // Kept only when it still shows what is asked for: the same logo, or the same words in the same colour
            else if (current is { ImageName: { } kept, ImageWidth: int keptWidth, ImageHeight: int keptHeight } && current.Kind == request.Kind
                && (request.Kind != ClientGalleryWatermarkKinds.Text || (current.Text == request.Text!.Trim() && current.TextColor == request.TextColor)))
            {
                (imageName, width, height, opaque) = (kept, keptWidth, keptHeight, current.ImageOpaque);
            }
            else
            {
                throw new CustomValidationException([request.Kind == ClientGalleryWatermarkKinds.Text
                    ? new ValidationFailure("text", ClientGalleryWatermarkRules.Text)
                    : new ValidationFailure("image", ClientGalleryWatermarkRules.NoImage)]);
            }

            var text = request.Kind == ClientGalleryWatermarkKinds.Text;
            await ClientGalleryWatermarkVersions.AddAsync(context, new ClientGalleryWatermark
            {
                WatermarkId = Guid.NewGuid(),
                Version = (current?.Version ?? 0) + 1,
                Kind = request.Kind!,
                Text = text ? request.Text!.Trim() : null,
                TextColor = text ? request.TextColor : null,
                ImageName = imageName,
                ImageWidth = width,
                ImageHeight = height,
                ImageOpaque = opaque,
                Position = request.Position!,
                SizePercent = request.Size!.Value,
                OpacityPercent = request.Opacity!.Value,
            }, cancellationToken);

            var queued = await marks.QueueAllAsync(cancellationToken);
            logger.LogInformation("Saved watermark version {Version} of {Tenant}; {Count} galleries queued to be drawn", (current?.Version ?? 0) + 1, tenant, queued);
            return await page.BuildAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Removes the site's watermark (a "none" version). Every gallery that shows one shows its photos clean at
    /// once; the switches stay as they were and say that there is no watermark.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record RemoveClientGalleryWatermarkCommand(int? BaseVersion) : IRequest<ClientGalleryWatermarkPageModel>;

    public class RemoveClientGalleryWatermarkCommandHandler(ElysianContext context, ClientGalleryMarks marks, ClientGalleryWatermarkPage page)
        : IRequestHandler<RemoveClientGalleryWatermarkCommand, ClientGalleryWatermarkPageModel>
    {
        public async Task<ClientGalleryWatermarkPageModel> Handle(RemoveClientGalleryWatermarkCommand request, CancellationToken cancellationToken)
        {
            var current = await ClientGalleryWatermarkVersions.RequireBaseAsync(marks, request.BaseVersion, cancellationToken);
            if (current is { Kind: not ClientGalleryWatermarkKinds.None })
            {
                await ClientGalleryWatermarkVersions.AddAsync(context, new ClientGalleryWatermark
                {
                    WatermarkId = Guid.NewGuid(),
                    Version = current.Version + 1,
                    Kind = ClientGalleryWatermarkKinds.None,
                    Position = current.Position,
                    SizePercent = current.SizePercent,
                    OpacityPercent = current.OpacityPercent,
                }, cancellationToken);
                await marks.ShowAllCleanAsync(cancellationToken);
            }
            return await page.BuildAsync(cancellationToken);
        }
    }

    public static class ClientGalleryWatermarkVersions
    {
        /// <summary>The current version, when it is the one the form was made from</summary>
        /// <exception cref="ConflictException">Another save got there first</exception>
        public static async Task<ClientGalleryWatermark?> RequireBaseAsync(ClientGalleryMarks marks, int? baseVersion, CancellationToken cancellationToken)
        {
            var current = await marks.CurrentAsync(cancellationToken);
            return (current?.Version ?? 0) == (baseVersion ?? 0) ? current : throw new ConflictException(ClientGalleryWatermarkRules.Changed);
        }

        /// <summary>Adds a version; two saves made from the same version at the same moment collide on the unique index, and the second is told</summary>
        public static async Task AddAsync(ElysianContext context, ClientGalleryWatermark row, CancellationToken cancellationToken)
        {
            context.ClientGalleryWatermarks.Add(row);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (ex.InnerException?.Message.Contains("AK_ClientGalleryWatermark_Version", StringComparison.Ordinal) == true)
            {
                context.Entry(row).State = EntityState.Detached;
                throw new ConflictException(ClientGalleryWatermarkRules.Changed);
            }
        }
    }

    /// <summary>The Watermark page's answer, the same after a read, a save and a removal</summary>
    public class ClientGalleryWatermarkPage(ElysianContext context, ClientGalleryMarks marks)
    {
        public async Task<ClientGalleryWatermarkPageModel> BuildAsync(CancellationToken cancellationToken)
        {
            var current = await marks.CurrentAsync(cancellationToken);
            var galleries = (await context.ClientGalleries.AsNoTracking().OrderByDescending(g => g.CreatedAt).ToListAsync(cancellationToken))
                .Where(g => g.Privacy.Marks).ToList();
            var states = await marks.StatesAsync(galleries, current, cancellationToken);
            return new ClientGalleryWatermarkPageModel(
                current == null ? null : new ClientGalleryWatermarkModel(current.Version, current.Kind, current.Text, current.TextColor, current.Position,
                    current.SizePercent, current.OpacityPercent,
                    current is { ImageName: not null, ImageWidth: int width, ImageHeight: int height } ? new ClientGalleryWatermarkImageModel(width, height, current.ImageOpaque) : null,
                    current.Problem),
                [.. galleries.Select(g => new ClientGalleryWatermarkGalleryModel(g.GalleryId, g.Title, ClientGalleryHeads.StatusName(g.Status),
                    states[g.GalleryId].State, states[g.GalleryId].Done, states[g.GalleryId].Total))]);
        }
    }
}
