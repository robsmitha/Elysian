using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments.Models;
using Elysian.Domain.Data;
using static Elysian.Tests.Briefings.BriefingKit;

namespace Elysian.Tests.Briefings
{
    public class BriefingEmailTests
    {
        private const string Id = "AbCdEfGhIjKlMnOpQrStUv";
        private static readonly string Token = new('x', 43);

        private static BriefingContent Content(string name = "Acme Tools Inc.")
        {
            var investments = Portfolio(alerts: [new("ACMT", AlertKinds.BigMove, true, 50m, -4.2m, null, null, null)]) with
            {
                Holdings = [Held("ACMT", name, 100, 50m, 30m, -4.2m), Held("BRCH", "Birch Foods Co.", 200, 20m, 20m)],
            };
            var facts = Facts(investments) with { Economy = new EconomyModel { Inflation = new InflationModel(2.9m, new DateOnly(2026, 12, 1), Monday, 3.1m) } };
            var rules = Rules(BriefingSections.Moves, BriefingSections.Economy);
            var context = new ComposeContext(BriefingKinds.Digest, Tuesday, new DateTimeOffset(2027, 1, 11, 12, 30, 0, TimeSpan.Zero), TuesdayDue,
                TuesdayDue.AddMinutes(-30), rules, 8, false, Monday, false);
            return BriefingComposer.Compose(facts, BriefingEvents.Find(facts, rules, Monday, NothingTold), context)!;
        }

        [Fact]
        public void Links_go_to_the_page_and_the_stop_link_stops_only_on_a_press()
        {
            var email = BriefingEmail.Render(Content(), Id, "https://example.com/", Token, false);

            Assert.Equal($"<https://example.com/api/briefings/stop/{Token}>", email.Headers["List-Unsubscribe"]);
            Assert.Equal("List-Unsubscribe=One-Click", email.Headers["List-Unsubscribe-Post"]);
            Assert.Contains($"Read the full briefing:\nhttps://example.com/markets/briefings/{Id}\n", email.Text.ReplaceLineEndings("\n"));
            Assert.Contains($"Open: https://example.com/markets/briefings/{Id}#item-1", email.Text);
            Assert.Contains($"Stop these emails: https://example.com/briefings/stop#t.{Token}", email.Text);
            Assert.Contains("Settings: https://example.com/markets/briefings", email.Text);
            Assert.Contains($"href=\"https://example.com/briefings/stop#t.{Token}\"", email.Html);
        }

        [Fact]
        public void The_footer_says_facts_not_advice_and_credits_FRED()
        {
            var email = BriefingEmail.Render(Content(), Id, "https://example.com", Token, false);

            Assert.Contains(BriefingEmail.NotAdvice, email.Text);
            Assert.Contains(BriefingEmail.FredNotice, email.Text);
            Assert.Contains("Sources: Finnhub and FRED.", email.Text);
            Assert.Contains("1. Acme Tools Inc., ACMT (you hold it, 30% of your portfolio)", email.Text);
            Assert.Contains("   Closed down 4.2% on Mon Jan 11.", email.Text);
        }

        [Fact]
        public void Everything_is_encoded_and_nothing_loads_from_elsewhere()
        {
            var email = BriefingEmail.Render(Content("Acme <b>Tools</b> & Co."), Id, "https://example.com", Token, false);

            Assert.Contains("Acme &lt;b&gt;Tools&lt;/b&gt; &amp; Co., ACMT", email.Html);
            Assert.DoesNotContain("<b>Tools", email.Html);
            Assert.DoesNotContain("<img", email.Html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<script", email.Html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("src=", email.Html, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Amounts_only_when_the_person_asked_for_them()
        {
            Assert.DoesNotContain("Your shares:", BriefingEmail.Render(Content(), Id, "https://example.com", Token, false).Text);
            Assert.Contains("Your shares: 100, worth $5,000 at Monday's close.", BriefingEmail.Render(Content(), Id, "https://example.com", Token, true).Text);
        }

        [Fact]
        public void Nothing_in_a_headline_becomes_a_link() =>
            Assert.Equal("Read more at [link] or [link] today", BriefingEmail.Unlinked("Read more at https://bad.example/x or www.bad.example today"));

        [Fact]
        public void The_email_goes_from_the_sites_sender_with_the_briefings_key()
        {
            var email = BriefingEmail.Render(Content(), Id, "https://example.com", Token, false);
            var outgoing = BriefingEmail.Outgoing("pat@example.com", "Example <briefings@example.com>", "briefing-" + Id, email.Subject, email.Html, email.Text, email.Headers);

            Assert.Equal("Example <briefings@example.com>", outgoing.From);
            Assert.Equal("briefing-" + Id, outgoing.IdempotencyKey);
            Assert.Equal("Market briefing · Tue, Jan 12 · 2 updates", outgoing.Subject);
        }
    }

    public class BriefingTokensTests
    {
        [Fact]
        public void A_public_id_is_22_random_characters()
        {
            var id = BriefingTokens.NewPublicId();
            Assert.Equal(22, id.Length);
            Assert.True(BriefingTokens.IsPublicId(id));
            Assert.NotEqual(id, BriefingTokens.NewPublicId());
            Assert.False(BriefingTokens.IsPublicId("../../etc"));
            Assert.False(BriefingTokens.IsPublicId(null));
        }

        [Fact]
        public void A_code_is_kept_salted_and_proves_only_its_own_address()
        {
            var code = BriefingTokens.NewCode();
            Assert.Matches("^[0-9]{6}$", code);

            var stored = BriefingTokens.HashCode("tenant-1", "person-1", "pat@example.com", code);
            Assert.Equal(96, stored.Length);
            Assert.DoesNotContain(code, stored);
            Assert.NotEqual(stored, BriefingTokens.HashCode("tenant-1", "person-1", "pat@example.com", code));

            Assert.True(BriefingTokens.CodeMatches(stored, "tenant-1", "person-1", "pat@example.com", code));
            var wrong = code == "000000" ? "000001" : "000000";
            Assert.False(BriefingTokens.CodeMatches(stored, "tenant-1", "person-1", "pat@example.com", wrong));
            Assert.False(BriefingTokens.CodeMatches(stored, "tenant-1", "person-1", "someone@example.com", code));
            Assert.False(BriefingTokens.CodeMatches(stored, "tenant-1", "person-2", "pat@example.com", code));
            Assert.False(BriefingTokens.CodeMatches(stored, "tenant-2", "person-1", "pat@example.com", code));
            Assert.False(BriefingTokens.CodeMatches(null, "tenant-1", "person-1", "pat@example.com", code));
        }

        [Fact]
        public void A_stop_token_is_kept_only_as_its_hash()
        {
            var token = BriefingTokens.NewStopToken();
            Assert.True(BriefingTokens.IsStopToken(token));
            var hash = BriefingTokens.HashStopToken(token);
            Assert.Equal(64, hash.Length);
            Assert.Equal(hash, BriefingTokens.HashStopToken(token));
            Assert.DoesNotContain(token, hash);
        }
    }
}
