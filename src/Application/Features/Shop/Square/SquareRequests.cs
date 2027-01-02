using Elysian.Application.Exceptions;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Shop
{
    /// <summary>How the shop's Square account stands. Never includes a token.</summary>
    /// <param name="Available">Square is set up on this platform; without it the page doesn't mention it</param>
    /// <param name="Account">The business's name at Square</param>
    public sealed record SquareConnectionModel(bool Available, bool Connected, string? Account, DateTimeOffset? ConnectedAt, DateTimeOffset? CheckedAt, string? Error);

    public sealed record SquareAuthorizationModel(string Url);

    /// <summary>The shop's one Square account: its tokens, kept encrypted and renewed while they are used</summary>
    public class SquareAccounts(ElysianContext context, ISquareClient square, IAccessTokenProtector protector, ILogger<SquareAccounts> logger, TimeProvider? timeProvider = null)
    {
        /// <summary>Square's tokens last 30 days, and it asks for them to be renewed weekly</summary>
        public static readonly TimeSpan Renew = TimeSpan.FromDays(7);

        public const string Refused = "Square has stopped allowing this connection. Connect Square again under Integrations. Items already copied are not affected.";
        public const string NotReached = "Square couldn't be reached just now. Please try again in a few minutes.";
        public const string NotConnected = "Connect Square under Integrations first.";

        public DateTimeOffset Now => (timeProvider ?? TimeProvider.System).GetUtcNow();

        public bool Available => square.CanAuthorize && protector.CanProtect;

        public Task<OAuthToken?> RowAsync(CancellationToken cancellationToken) =>
            context.OAuthTokens.Where(t => t.OAuthProvider == OAuthProviders.Square).OrderByDescending(t => t.CreatedAt).FirstOrDefaultAsync(cancellationToken);

        public async Task SaveAsync(SquareGrant grant, CancellationToken cancellationToken)
        {
            // One account for a shop: connecting another replaces it
            var rows = await context.OAuthTokens.Where(t => t.OAuthProvider == OAuthProviders.Square).ToListAsync(cancellationToken);
            var row = rows.FirstOrDefault(t => t.UserId == grant.MerchantId);
            context.OAuthTokens.RemoveRange(rows.Where(t => t != row));
            if (row == null)
            {
                context.OAuthTokens.Add(row = new OAuthToken { OAuthProvider = OAuthProviders.Square, UserId = grant.MerchantId, TokenType = "bearer", Scope = "read" });
            }
            row.CreatedAt = Now.UtcDateTime;
            Put(row, grant);
            await context.SaveChangesAsync(cancellationToken);
        }

        private void Put(OAuthToken row, SquareGrant grant)
        {
            (row.AccessToken, row.RefreshToken) = (protector.Protect(grant.AccessToken), protector.Protect(grant.RefreshToken));
            (row.LastValidatedAt, row.ExpiresAt) = (Now.UtcDateTime, grant.ExpiresAt?.UtcDateTime);
        }

        /// <summary>Asks Square something with the shop's token, renewed first when it is due. What goes wrong is said in words its owner can act on.</summary>
        public async Task<T> AskAsync<T>(Func<string, Task<T>> ask, CancellationToken cancellationToken)
        {
            var row = Available ? await RowAsync(cancellationToken) : null;
            if (row == null)
            {
                throw new ConflictException(NotConnected);
            }
            try
            {
                return await ask(await TokenAsync(row, cancellationToken));
            }
            catch (SquareApiException ex)
            {
                logger.LogWarning("Square could not be read: {Error}", ex.Message);
                throw new ConflictException(ex.IsRefused ? Refused : NotReached);
            }
        }

        private async Task<string> TokenAsync(OAuthToken row, CancellationToken cancellationToken)
        {
            // LastValidatedAt is when Square last gave this token out
            if (row.RefreshToken == null || row.LastValidatedAt > Now.UtcDateTime - Renew)
            {
                return protector.Unprotect(row.AccessToken);
            }
            try
            {
                var grant = await square.RefreshAsync(protector.Unprotect(row.RefreshToken), cancellationToken);
                Put(row, grant);
                await context.SaveChangesAsync(cancellationToken);
                return grant.AccessToken;
            }
            catch (SquareApiException ex) when (row.ExpiresAt > Now.UtcDateTime)
            {
                // The one there is still works for now; if Square has taken access away, the next call says so
                logger.LogWarning("Square's token could not be renewed: {Error}", ex.Message);
                return protector.Unprotect(row.AccessToken);
            }
            catch (SquareApiException ex) when (ex.StatusCode == 400)
            {
                throw new SquareApiException(ex.Message, 401, ex.Code, ex);
            }
        }
    }

    /// <summary>Asks Square whether the connection still works, at most once an hour while it does</summary>
    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetSquareConnectionQuery : IRequest<SquareConnectionModel>;

    public class GetSquareConnectionQueryHandler(SquareAccounts accounts, ISquareClient square, IMemoryCache cache, IMultiTenantContextAccessor<ElysianTenantInfo> tenant)
        : IRequestHandler<GetSquareConnectionQuery, SquareConnectionModel>
    {
        private sealed record Seen(string Account, DateTimeOffset At);

        public async Task<SquareConnectionModel> Handle(GetSquareConnectionQuery request, CancellationToken cancellationToken)
        {
            var row = accounts.Available ? await accounts.RowAsync(cancellationToken) : null;
            if (row == null)
            {
                return new(accounts.Available, false, null, null, null, null);
            }
            var connectedAt = new DateTimeOffset(DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc));
            var key = $"square:account:{tenant.MultiTenantContext.TenantInfo!.Identifier}:{row.UserId}:{row.CreatedAt.Ticks}";
            if (cache.TryGetValue(key, out Seen? seen))
            {
                return new(true, true, seen!.Account, connectedAt, seen.At, null);
            }
            try
            {
                var places = await accounts.AskAsync(token => square.LocationsAsync(token, cancellationToken), cancellationToken);
                seen = new(places.Select(p => p.BusinessName).FirstOrDefault(n => n != null) ?? places.FirstOrDefault()?.Name ?? "Square", accounts.Now);
                cache.Set(key, seen, TimeSpan.FromHours(1));
                return new(true, true, seen.Account, connectedAt, seen.At, null);
            }
            catch (ConflictException ex)
            {
                return new(true, true, null, connectedAt, null, ex.Message);
            }
        }
    }

    /// <summary>Step one of connecting Square: where to send the owner so they can allow it there</summary>
    [Authorize(Policy = PolicyNames.MemberWrite)]
    [Elysian.Domain.Platforms.NotInSandbox("Square can't be connected")]
    public record StartSquareConnectionCommand : IRequest<SquareAuthorizationModel>;

    public class StartSquareConnectionCommandHandler(ElysianContext context, SquareAccounts accounts, ISquareClient square, IClaimsPrincipalAccessor user, IMultiTenantContextAccessor<ElysianTenantInfo> tenant)
        : IRequestHandler<StartSquareConnectionCommand, SquareAuthorizationModel>
    {
        public async Task<SquareAuthorizationModel> Handle(StartSquareConnectionCommand request, CancellationToken cancellationToken)
        {
            if (!accounts.Available)
            {
                throw new ConflictException("Connecting Square isn't set up on this platform yet.");
            }
            var (userId, now) = (user.UserId!, accounts.Now.UtcDateTime);
            // One attempt at a time for each person, and nothing left behind by those that were abandoned
            context.OAuthStates.RemoveRange(await context.OAuthStates
                .Where(s => s.OAuthProvider == OAuthProviders.Square && (s.UserId == userId || s.CreatedAt < now - OAuthConnectionState.Lifetime)).ToListAsync(cancellationToken));
            var state = OAuthConnectionState.Create(tenant.MultiTenantContext.TenantInfo!.Identifier!);
            context.OAuthStates.Add(new OAuthState { OAuthProvider = OAuthProviders.Square, UserId = userId, State = state, CreatedAt = now });
            await context.SaveChangesAsync(cancellationToken);
            return new(square.AuthorizationUrl(state));
        }
    }

    /// <summary>
    /// Step two: Square sent the owner back with a code. It is exchanged and the account is read before anything is
    /// kept, so an attempt that fails never replaces a connection that works.
    /// </summary>
    [Authorize(Policy = PolicyNames.MemberWrite)]
    [Elysian.Domain.Platforms.NotInSandbox("Square can't be connected")]
    public record CompleteSquareConnectionCommand(string? Code, string? State) : IRequest<SquareConnectionModel>
    {
        // Request logging prints commands; the code is a credential until it is used
        public override string ToString() => $"{nameof(CompleteSquareConnectionCommand)} {{ Code = [redacted] }}";
    }

    public class CompleteSquareConnectionCommandHandler(ElysianContext context, SquareAccounts accounts, ISquareClient square, IClaimsPrincipalAccessor user, ISender mediator,
        ILogger<CompleteSquareConnectionCommandHandler> logger) : IRequestHandler<CompleteSquareConnectionCommand, SquareConnectionModel>
    {
        public const string TryAgain = "That sign-in can't be used any more. Choose Connect Square to start again.";

        public async Task<SquareConnectionModel> Handle(CompleteSquareConnectionCommand request, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(request.Code) || string.IsNullOrWhiteSpace(request.State) || !accounts.Available)
            {
                throw Invalid(TryAgain);
            }
            // The attempt this person started, on this site. Used up now, whatever happens next.
            var attempts = await context.OAuthStates.Where(s => s.OAuthProvider == OAuthProviders.Square && s.UserId == user.UserId).ToListAsync(cancellationToken);
            if (attempts.FirstOrDefault(s => OAuthConnectionState.Matches(s.State, request.State)) is not { } attempt)
            {
                throw Invalid(TryAgain);
            }
            context.OAuthStates.Remove(attempt);
            await context.SaveChangesAsync(cancellationToken);
            if (attempt.CreatedAt < accounts.Now.UtcDateTime - OAuthConnectionState.Lifetime)
            {
                throw Invalid(TryAgain);
            }

            try
            {
                var grant = await square.ExchangeCodeAsync(request.Code, cancellationToken);
                await square.LocationsAsync(grant.AccessToken, cancellationToken);
                await accounts.SaveAsync(grant, cancellationToken);
                logger.LogInformation("Square account {MerchantId} connected", grant.MerchantId);
            }
            catch (SquareApiException ex)
            {
                logger.LogWarning("Square connection could not be completed: {Error}", ex.Message);
                throw Invalid(ex.StatusCode is >= 400 and < 429 ? TryAgain : SquareAccounts.NotReached);
            }
            return await mediator.Send(new GetSquareConnectionQuery(), cancellationToken);
        }

        private static CustomValidationException Invalid(string message) => new([new ValidationFailure("Square", message)]);
    }

    /// <summary>Tells Square to end this platform's access, and forgets the tokens whether or not it could be told. Copied items stay.</summary>
    [Authorize(Policy = PolicyNames.MemberWrite)]
    public record DisconnectSquareCommand : IRequest<SquareConnectionModel>;

    public class DisconnectSquareCommandHandler(ElysianContext context, SquareAccounts accounts, ISquareClient square, ILogger<DisconnectSquareCommandHandler> logger)
        : IRequestHandler<DisconnectSquareCommand, SquareConnectionModel>
    {
        public async Task<SquareConnectionModel> Handle(DisconnectSquareCommand request, CancellationToken cancellationToken)
        {
            var rows = await context.OAuthTokens.Where(t => t.OAuthProvider == OAuthProviders.Square).ToListAsync(cancellationToken);
            foreach (var row in square.CanAuthorize ? rows : [])
            {
                try
                {
                    await square.RevokeAsync(row.UserId, cancellationToken);
                }
                catch (SquareApiException ex)
                {
                    // Already ended there, or out of reach. What is forgotten here can't be used again either way.
                    logger.LogWarning("Square could not be told to end access: {Error}", ex.Message);
                }
            }
            context.OAuthTokens.RemoveRange(rows);
            await context.SaveChangesAsync(cancellationToken);
            return new(accounts.Available, false, null, null, null, null);
        }
    }

    /// <summary>
    /// Reads everything the connected account sells into an import that waits to be looked over, the same as a file's.
    /// Nothing is added to the shop yet, and nothing is ever changed at Square.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    [Elysian.Domain.Platforms.NotInSandbox("Square can't be connected")]
    public record CopySquareItemsCommand : IRequest<ShopImportModel>;

    public class CopySquareItemsCommandHandler(ElysianContext context, SquareAccounts accounts, ISquareClient square, ShopImportReader reader, IClaimsPrincipalAccessor? user = null)
        : IRequestHandler<CopySquareItemsCommand, ShopImportModel>
    {
        /// <summary>Several times what a shop here can hold: past it the owner is better served by a file with only what they want</summary>
        public const int Most = 5_000;

        public const string TooMany = "That Square account has more than 5,000 items, which is more than can be copied at once. Export the ones you want from Square and import that file.";
        public const string Nothing = "There are no items in that Square account to copy.";

        public async Task<ShopImportModel> Handle(CopySquareItemsCommand request, CancellationToken cancellationToken)
        {
            var (catalog, places, counts) = await accounts.AskAsync(async token =>
            {
                var places = await square.LocationsAsync(token, cancellationToken);
                var catalog = await square.CatalogAsync(token, Most, cancellationToken);
                var counted = catalog.TooMany ? [] : catalog.Items.Where(i => !i.Archived).SelectMany(i => i.Variations).Where(v => v.Counted || v.CountedAt.Values.Any(c => c)).Select(v => v.Id).ToList();
                return (catalog, places, await square.CountsAsync(token, counted, [.. places.Select(p => p.Id)], cancellationToken));
            }, cancellationToken);
            if (catalog.TooMany)
            {
                throw new ConflictException(TooMany);
            }
            var (sheet, mapping) = SquareItems.Sheet(catalog, places, counts, await context.ShopLocationNamesAsync(cancellationToken));
            if (sheet.Rows.Count == 0)
            {
                throw new ConflictException(Nothing);
            }
            if (sheet.Rows.Count > ShopImportFiles.MaxRows)
            {
                throw new ConflictException(TooMany);
            }
            return await ReadShopImportCommandHandler.ReadAsync(context, reader, mapping, sheet, null, user?.UserName, cancellationToken);
        }
    }

    // ---- One item, by its barcode or name

    public sealed record ShopFoundItem(Guid Id, string Name, bool ByCode);

    /// <param name="Choices">How many combinations it comes in at Square: this is one of them</param>
    public sealed record ShopSquareFound(string Name, string? Description, long PriceCents, string? Sku, string? Barcode, string? Category, int Choices);

    /// <param name="Barcode">What was typed, when it is a barcode: to fill in whether anything was found or not</param>
    /// <param name="Note">Why Square couldn't be asked, when it is connected and couldn't</param>
    public sealed record ShopFindModel(IReadOnlyList<ShopFoundItem> Yours, IReadOnlyList<ShopSquareFound> Square, bool AskedSquare, string? Barcode, string? Note);

    /// <summary>Looks in the shop first, for something it already has, and then in the connected Square account</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record FindShopItemQuery(string? Text) : IRequest<ShopFindModel>;

    public class FindShopItemQueryHandler(ElysianContext context, SquareAccounts accounts, ISquareClient square) : IRequestHandler<FindShopItemQuery, ShopFindModel>
    {
        public const int MostLength = 120;
        private const int Shown = 5;

        public async Task<ShopFindModel> Handle(FindShopItemQuery request, CancellationToken cancellationToken)
        {
            var text = Testimonials.SiteTestimonials.CleanLine(request.Text);
            if (text is null or { Length: < 2 or > MostLength })
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.Text), "Type a barcode, or part of a name.")]);
            }
            var (barcode, key) = (ShopBarcodes.Clean(text), ShopImportText.CodeKey(text));
            var items = await context.ShopItems.AsNoTracking().Select(i => new { i.ShopItemId, i.Name, Codes = i.Variants.Where(v => !v.IsDeleted).Select(v => new { v.Sku, v.Barcode }).ToList() }).ToListAsync(cancellationToken);
            var byCode = items.Where(i => i.Codes.Any(c => (c.Sku != null && ShopImportText.CodeKey(c.Sku) == key) || (c.Barcode != null && ShopImportText.CodeKey(c.Barcode) == key))).ToList();
            var yours = byCode.Concat(items.Except(byCode).Where(i => i.Name.Contains(text, StringComparison.OrdinalIgnoreCase)).OrderBy(i => i.Name)).Take(Shown)
                .Select(i => new ShopFoundItem(i.ShopItemId, i.Name, byCode.Contains(i))).ToList();

            // Its own code answers it. Otherwise Square may know something the shop doesn't.
            if (byCode.Count > 0 || !accounts.Available || await accounts.RowAsync(cancellationToken) == null)
            {
                return new(yours, [], false, barcode, null);
            }
            try
            {
                var catalog = await accounts.AskAsync(token => square.FindAsync(token, text, cancellationToken), cancellationToken);
                return new(yours, [.. catalog.Items.Where(i => !i.Archived && i.Variations.Count > 0 && SquareItems.Things.Contains(i.ProductType)).Take(Shown).Select(i => Found(catalog, i, key))], true, barcode, null);
            }
            catch (ConflictException ex)
            {
                return new(yours, [], false, barcode, ex.Message);
            }
        }

        private static ShopSquareFound Found(SquareCatalog catalog, SquareItem item, string key)
        {
            var one = item.Variations.FirstOrDefault(v => (v.Upc != null && ShopImportText.CodeKey(v.Upc) == key) || (v.Sku != null && ShopImportText.CodeKey(v.Sku) == key))
                ?? item.Variations.FirstOrDefault(v => catalog.Matched.Contains(v.Id)) ?? item.Variations[0];
            // Shortened to what the form takes: it is there to be looked over
            string? Fit(string? value, int most) => value == null ? null : value.Length > most ? ShopImportText.Shorten(value, most) : value;
            return new(Fit(Testimonials.SiteTestimonials.CleanLine(item.Name), ShopItem.MaxNameLength) ?? string.Empty, Fit(ShopImportText.Plain(item.Description), ShopItem.MaxDescriptionLength),
                string.Equals(one.Currency, "USD", StringComparison.OrdinalIgnoreCase) && one.Amount is { } cents and > 0 and <= ShopItem.MaxPriceCents ? cents : 0,
                one.Sku is { Length: <= ShopVariant.MaxSkuLength } sku ? sku : null, ShopBarcodes.Clean(one.Upc), item.CategoryId is { } category ? catalog.Categories.GetValueOrDefault(category) : null, item.Variations.Count);
        }
    }
}
