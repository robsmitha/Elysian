using Elysian.Domain.Constants;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Elysian.Application.Features.Merchants.Models
{
    /// <param name="DescriptionDoc">
    /// The description as a document (the "site" kind of formatted words). When it is sent, it is what is
    /// kept, and <paramref name="Description"/> is made from it as plain text. When it is left out, an older
    /// client edited the plain text: that is kept and any document is cleared.
    /// </param>
    public record SaveProductRequest(string Name, string Description, string SerialNumber,
            string Grade, List<SaveProductImage> AddImages, int? ProductId = null,
            string Code = "", string Sku = "", string LookupCode = "",
            int ProductTypeId = (int)ProductTypes.Trackables, int UnitTypeId = (int)UnitTypes.Quantity,
            int PriceTypeId = (int)PriceTypes.Fixed, decimal? Price = null, SaveProductSession? Session = null,
            System.Text.Json.JsonElement? DescriptionDoc = null);
    public record SaveProductImage(string FileName, long FileSize, Guid StorageId);

    /// <summary>
    /// Session details, required when <see cref="SaveProductRequest.ProductTypeId"/> is <see cref="ProductTypes.Session"/>.
    /// The product's serial number is the session's URL slug.
    /// </summary>
    public record SaveProductSession(int DurationMinutes, string? Location, string Collection, List<string>? Features,
        string? PortfolioCategory, Guid? CoverPhotoId, int SortOrder, bool IsBookable, int? DepositCents = null);
}
