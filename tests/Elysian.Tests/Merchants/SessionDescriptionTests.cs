using System.Text.Json;
using Elysian.Application.Features.Merchants.Commands;
using Elysian.Application.Features.Merchants.Models;
using Elysian.Application.Features.Merchants.Queries;
using Elysian.Application.Features.RichText;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Tests.RichText;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace Elysian.Tests.Merchants
{
    using RichText = Elysian.Application.Features.RichText.RichText;

    /// <summary>
    /// A session's description as formatted words: kept as a document with its plain text beside it, and
    /// left exactly as it was for a client that only knows the plain text.
    /// </summary>
    public sealed class SessionDescriptionTests : IDisposable
    {
        private readonly TestHost host = new();

        public SessionDescriptionTests()
        {
            host.Context.Merchants.Add(new Merchant { MerchantIdentifier = TestHost.Tenant.Identifier!, Name = "Test", Description = "Test", WebsiteUrl = "https://example.com" });
            host.Context.SaveChanges();
        }

        public void Dispose() => host.Dispose();

        private Task<Product> Save(string description, JsonElement? doc, int? id = null)
        {
            var user = new Mock<IClaimsPrincipalAccessor>();
            user.SetupGet(u => u.IsAuthenticated).Returns(true);
            user.SetupGet(u => u.UserId).Returns("owner");
            return new SaveProductCommandHandler(host.Context, user.Object, host.TenantAccessor).Handle(new SaveProductCommand(Request(description, doc, id)), default);
        }

        private static SaveProductRequest Request(string description, JsonElement? doc, int? id = null) =>
            new("Family Session", description, "family-session", "", [], id, ProductTypeId: (int)ProductTypes.Session, Price: 450m,
                Session: new SaveProductSession(60, null, "Portraits", null, null, null, 0, true, null), DescriptionDoc: doc);

        [Fact]
        public async Task A_description_sent_as_a_document_is_kept_with_its_plain_words_and_one_sent_as_words_alone_drops_the_document()
        {
            // Saved by an admin app from before there was an editor: plain text, as it always was
            var product = await Save("An hour outdoors.\n\nBring the dog.", null);
            Assert.Equal(("An hour outdoors.\n\nBring the dog.", (string?)null, (string?)null), (product.Description, product.DescriptionJson, Docs.Stored(product.DescriptionDoc)));

            var doc = Docs.Doc(Docs.H(3, Docs.T("What to expect")), Docs.P(Docs.T("An hour "), Docs.T("outdoors", "bold"), Docs.T(". <script>alert(1)</script>")),
                Docs.Ul(Docs.P(Docs.T("Bring the dog")), Docs.P(Docs.T("See "), Docs.T("the guide", "https://example.com/guide"))));
            // The words sent beside a document are not taken: they are made from it
            var saved = await Save("ignored", Docs.Json(doc), product.ProductId);
            const string words = "What to expect\n\nAn hour outdoors. <script>alert(1)</script>\n\n- Bring the dog\n- See the guide";
            Assert.Equal((words, doc, doc), (saved.Description, saved.DescriptionJson, Docs.Stored(saved.DescriptionDoc)));

            host.Context.ChangeTracker.Clear();
            var row = await host.Context.Products.AsNoTracking().SingleAsync();
            Assert.Equal((words, doc), (row.Description, row.DescriptionJson));
            // What a response carries is the document under descriptionDoc, never the column it is stored in
            var json = JsonSerializer.Serialize(saved, new JsonSerializerOptions(JsonSerializerDefaults.Web) { ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles });
            Assert.Contains("\"descriptionDoc\":{\"type\":\"doc\"", json);
            Assert.DoesNotContain("descriptionJson", json);
            var listed = Assert.Single(await new GetProductsQueryHander(host.Context).Handle(new GetProductsQuery(), default));
            Assert.Equal(doc, Docs.Stored(listed.DescriptionDoc));

            // Words alone again: the document goes, so the two can never disagree
            var plain = await Save("Only words now.", null, product.ProductId);
            Assert.Equal(("Only words now.", (string?)null, (string?)null), (plain.Description, plain.DescriptionJson, Docs.Stored(plain.DescriptionDoc)));

            // An emptied document empties both
            await Save("ignored", Docs.Json(doc), product.ProductId);
            var emptied = await Save("ignored", Docs.Of(Docs.P()), product.ProductId);
            Assert.Equal(("", (string?)null), (emptied.Description, emptied.DescriptionJson));
        }

        [Fact]
        public async Task A_description_that_cannot_be_drawn_is_refused_under_its_own_name()
        {
            var validator = new SaveProductCommandValidator(host.Context);
            async Task<string[]> Problems(JsonElement? doc) => [.. (await validator.ValidateAsync(new SaveProductCommand(Request("x", doc)))).Errors
                .Where(e => e.PropertyName.EndsWith(nameof(SaveProductRequest.DescriptionDoc))).Select(e => e.ErrorMessage)];

            Assert.Empty(await Problems(null));
            Assert.Empty(await Problems(Docs.Of(Docs.H(3, Docs.T("Fine")), Docs.Ul(Docs.P(Docs.T("One"))))));
            Assert.Equal([RichText.Broken], await Problems(Docs.Json("""{"type":"doc","content":[{"type":"html","html":"<b>"}]}""")));
            Assert.Equal([RichText.NotHere("A photo")], await Problems(Docs.Of(Docs.Photo(Guid.NewGuid()))));
            Assert.Equal([RichText.NotHere("A button")], await Problems(Docs.Of(Docs.Button("Go", "/contact"))));
            Assert.Equal([RichText.LinkRule(RichTextPreset.Site.Links)], await Problems(Docs.Of(Docs.P(Docs.T("x", "javascript:alert(1)")))));
            Assert.Equal([RichText.TooLong(4001, 4000)], await Problems(Docs.Words(new string('a', 4001))));
        }
    }
}
