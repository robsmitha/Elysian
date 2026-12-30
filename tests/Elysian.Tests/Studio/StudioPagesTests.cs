using Elysian.Application.Features.Studio;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;

namespace Elysian.Tests.Studio
{
    /// <summary>
    /// Where each part's page is, and what it is called, on every kind of site. The templates draw these
    /// addresses: a change here without one there sends people to a page that isn't there.
    /// </summary>
    public class StudioPagesTests
    {
        [Theory]
        [InlineData(null, "/client/contract", "/client/invoice", "/client")]
        [InlineData(PlatformNames.Photography, "/client/contract", "/client/invoice", "/client")]
        [InlineData(PlatformNames.Personal, "/client/contract", "/client/invoice", "/client")]
        [InlineData(PlatformNames.Stays, "/agreement", "/client/invoice", "/client")]
        [InlineData(PlatformNames.Shop, "/client/contract", "/invoice", "/client")]
        public void Each_part_has_its_address_on_each_kind_of_site(string? platform, string contract, string invoice, string portal)
        {
            using var host = new TestHost();
            var context = host.AsTenant(new ElysianTenantInfo { Id = "t", Identifier = "t", Name = "T", Platform = platform }).Context;

            Assert.Equal([contract, invoice, portal],
                new[] { StudioPartNames.Contracts, StudioPartNames.Invoices, StudioPartNames.ClientPortal }.Select(context.PagePath));
        }

        [Fact]
        public void A_part_nobody_draws_a_page_for_has_no_address() => Assert.Throws<ArgumentOutOfRangeException>(() => StudioPages.PathOf("inbox", null));

        [Fact]
        public void A_stays_site_says_agreement_and_every_other_says_what_it_did()
        {
            const string sentence = "A contract that is out is kept. This contract came from a contract template. Contracts";
            Assert.Equal("An agreement that is out is kept. This agreement came from an agreement template. Agreements", StudioPages.ContractWords(sentence, PlatformNames.Stays));
            foreach (var platform in new[] { null, PlatformNames.Photography, PlatformNames.Personal, PlatformNames.Shop })
            {
                Assert.Equal(sentence, StudioPages.ContractWords(sentence, platform));
            }
        }
    }
}
