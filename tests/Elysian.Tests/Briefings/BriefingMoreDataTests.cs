using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Briefings.Queries;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services.Edgar;
using Elysian.Infrastructure.Services.Market;
using Elysian.Tests.Investments;
using Microsoft.Extensions.Logging.Abstractions;
using static Elysian.Tests.Briefings.BriefingKit;

namespace Elysian.Tests.Briefings
{
    /// <summary>
    /// Phase 6 of the market briefings (robsmitha.com docs/market-briefings-review.md): more data in the digest. Every
    /// company, person, filing, bill and figure here is made up.
    /// </summary>
    public class BriefingMoreDataTests
    {
        private static List<EventLine> Find(BriefingFacts facts, IReadOnlyDictionary<string, ToldEvent>? told = null, DateOnly? since = null,
            BriefingRules? rules = null) =>
            BriefingEvents.Find(facts, rules ?? Rules(), since ?? Monday, told ?? NothingTold);

        private static readonly DateOnly December = new(2026, 12, 1);

        // ---- The economy: payrolls, PCE, GDP and GDPNow

        [Fact]
        public void The_jobs_report_adds_payrolls_without_changing_what_was_told()
        {
            var without = Facts() with { Economy = new EconomyModel { Unemployment = new UnemploymentModel(4.1m, December, Monday) } };
            var with = without with { Economy = without.Economy! with { Payrolls = new PayrollsModel(150m, December, Monday) } };
            var lost = without with { Economy = without.Economy! with { Payrolls = new PayrollsModel(-20m, December, Monday) } };
            var otherMonth = without with { Economy = without.Economy! with { Payrolls = new PayrollsModel(90m, December.AddMonths(-1), Monday) } };

            var plain = Assert.Single(Find(without, rules: Rules(BriefingSections.Economy))).Line;
            var added = Assert.Single(Find(with, rules: Rules(BriefingSections.Economy))).Line;

            Assert.Equal("The jobs report for December came out Mon Jan 11: the economy added 150,000 jobs, and unemployment was 4.1%.", added.Text);
            Assert.Equal("The jobs report for December came out Mon Jan 11: the economy lost 20,000 jobs, and unemployment was 4.1%.",
                Assert.Single(Find(lost, rules: Rules(BriefingSections.Economy))).Line.Text);
            // Payrolls for another month are never given as this one's
            Assert.Equal(plain.Text, Assert.Single(Find(otherMonth, rules: Rules(BriefingSections.Economy))).Line.Text);
            // A report told before payrolls were kept isn't told again as an update
            Assert.Equal(plain.Hash, added.Hash);
            Assert.Empty(Find(with, Told((added.Key, plain.Hash, Monday)), rules: Rules(BriefingSections.Economy)));
        }

        [Fact]
        public void PCE_and_GDP_are_told_with_the_month_or_quarter_they_cover()
        {
            var facts = Facts() with
            {
                Economy = new EconomyModel
                {
                    Pce = new InflationModel(2.6m, December, Monday, 2.8m),
                    Gdp = new GdpModel(2.3m, new DateOnly(2026, 10, 1), Monday),
                },
            };

            var lines = Find(facts, rules: Rules(BriefingSections.Economy));

            var pce = Assert.Single(lines, l => l.Line.Key.StartsWith("pce:", StringComparison.Ordinal)).Line;
            Assert.Equal("PCE inflation for December came out Mon Jan 11: prices were 2.6% higher than a year before; 2.8% higher leaving out food and energy.", pce.Text);
            Assert.Equal("December's figures. FRED (BEA).", pce.Source);
            var gdp = Assert.Single(lines, l => l.Line.Key.StartsWith("gdp:", StringComparison.Ordinal)).Line;
            Assert.Equal("GDP for the fourth quarter of 2026 came out Mon Jan 11: adjusted for inflation, the economy grew at a 2.3% annual rate.", gdp.Text);
            Assert.Equal("Figure for the fourth quarter of 2026. FRED (BEA).", gdp.Source);

            var shrank = Facts() with { Economy = new EconomyModel { Gdp = new GdpModel(-0.6m, new DateOnly(2026, 10, 1), Monday) } };
            Assert.EndsWith("the economy shrank at a 0.6% annual rate.", Assert.Single(Find(shrank, rules: Rules(BriefingSections.Economy))).Line.Text);

            // FRED still has the quarter before: the old figure is never given as new
            var waiting = Facts() with { Economy = new EconomyModel { Gdp = new GdpModel(3.0m, new DateOnly(2026, 7, 1), Monday) } };
            var early = Assert.Single(Find(waiting, rules: Rules(BriefingSections.Economy))).Line;
            Assert.Equal("GDP came out Mon Jan 11. FRED doesn't have the fourth quarter of 2026's figure yet.", early.Text);
            Assert.Equal("waiting", early.Hash);
        }

        [Fact]
        public void PCE_and_GDP_tomorrow_are_reminders_and_GDPNow_is_named_as_a_model_for_that_quarter_only()
        {
            var wednesday = new DateOnly(2027, 1, 13);
            var facts = Facts() with
            {
                Economy = new EconomyModel
                {
                    Pce = new InflationModel(2.6m, new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 23), 2.8m),
                    GdpNow = new GdpNowModel(1.9m, new DateOnly(2026, 10, 1), new DateTimeOffset(2027, 1, 8, 15, 0, 0, TimeSpan.Zero)),
                    Coming =
                    [
                        new EconomyReportModel(EconomyReports.Pce, "Spending and PCE inflation", wednesday),
                        new EconomyReportModel(EconomyReports.Gdp, "GDP", wednesday),
                    ],
                },
            };

            var lines = Find(facts, rules: Rules(BriefingSections.Economy));

            var pce = Assert.Single(lines, l => l.Line.Key.StartsWith("pce-soon:", StringComparison.Ordinal)).Line;
            Assert.True(pce.Reminder);
            Assert.Equal("PCE inflation comes out tomorrow, Wed Jan 13, at 8:30 AM ET (December's figures). Last time, prices were 2.6% higher than a year before; 2.8% higher leaving out food and energy.",
                pce.Text);
            var gdp = Assert.Single(lines, l => l.Line.Key.StartsWith("gdp-soon:", StringComparison.Ordinal)).Line;
            Assert.True(gdp.Reminder);
            Assert.Equal("GDP comes out tomorrow, Wed Jan 13, at 8:30 AM ET (the fourth quarter of 2026). The Atlanta Fed's running model (GDPNow) estimated growth at a 1.9% annual rate, as of Jan 8.",
                gdp.Text);
            Assert.Equal("Date: FRED. GDPNow: Federal Reserve Bank of Atlanta, via FRED.", gdp.Source);

            // GDPNow for another quarter isn't this report's
            var other = facts with { Economy = facts.Economy! with { GdpNow = new GdpNowModel(-1.2m, new DateOnly(2027, 1, 1), new DateTimeOffset(2027, 1, 8, 15, 0, 0, TimeSpan.Zero)) } };
            Assert.Equal("GDP comes out tomorrow, Wed Jan 13, at 8:30 AM ET (the fourth quarter of 2026).",
                Assert.Single(Find(other, rules: Rules(BriefingSections.Economy)), l => l.Line.Key.StartsWith("gdp-soon:", StringComparison.Ordinal)).Line.Text);
            var decline = facts with { Economy = facts.Economy! with { GdpNow = facts.Economy.GdpNow! with { Rate = -1.2m } } };
            Assert.Contains("estimated a decline at a 1.2% annual rate",
                Assert.Single(Find(decline, rules: Rules(BriefingSections.Economy)), l => l.Line.Key.StartsWith("gdp-soon:", StringComparison.Ordinal)).Line.Text);
        }

        // ---- Revenue

        [Fact]
        public void Revenue_joins_the_earnings_line_when_Finnhub_has_it_without_changing_one_told_before()
        {
            AlertModel Reported(decimal? revenue, decimal? expected) =>
                new("ACMT", AlertKinds.Reported, true, 50m, null, 1.12m, 1.05m, Monday) { RevenueActual = revenue, RevenueExpected = expected };
            BriefingLineModel Line(AlertModel alert) =>
                Assert.Single(Find(Facts(Portfolio(alerts: [alert])), rules: Rules(BriefingSections.Earnings))).Line;

            var plain = Line(Reported(null, null));
            var with = Line(Reported(5_210_000_000m, 5_100_000_000m));

            Assert.Equal("Reported quarterly earnings on Mon Jan 11: $1.12 a share, above the $1.05 a share analysts estimated. Revenue was $5.21 billion, above the $5.10 billion analysts estimated.",
                with.Text);
            Assert.Equal("Earnings, revenue and estimates: Finnhub.", with.Source);
            Assert.Equal("Earnings and estimate: Finnhub.", plain.Source);
            Assert.NotEqual(plain.Hash, with.Hash);
            // Close figures get the places that tell them apart; one without an estimate is said alone
            Assert.EndsWith("Revenue was $812.36 million, below the $812.41 million analysts estimated.", Line(Reported(812_360_000m, 812_410_000m)).Text);
            Assert.EndsWith("Revenue was $812.4 million.", Line(Reported(812_360_000m, null)).Text);
        }

        // ---- Splits announced

        [Fact]
        public void A_split_to_come_is_told_once_and_again_on_its_day()
        {
            var facts = Facts() with
            {
                AnnouncedSplits = new()
                {
                    ["ACMT"] = [new CorporateSplit("ACMT", new DateOnly(2027, 1, 25), 4m, 1m, 4m)],
                    ["BRCH"] = [new CorporateSplit("BRCH", Tuesday, 0.1m, 10m, 1m)],
                },
            };

            var lines = Find(facts, rules: Rules(BriefingSections.Dividends));

            var soon = Assert.Single(lines, l => l.Symbol == "ACMT").Line;
            Assert.Equal(BriefingEventKinds.SplitSoon, soon.Kind);
            Assert.Equal("It has a 4-for-1 split taking effect Mon Jan 25: each share becomes 4.", soon.Text);
            Assert.Equal("split-soon:ACMT:2027-01-25", soon.Key);
            var day = Assert.Single(lines, l => l.Symbol == "BRCH").Line;
            Assert.Equal(BriefingEventKinds.SplitDay, day.Kind);
            Assert.Equal("Its 1-for-10 reverse split takes effect today: every 10 shares become 1, and the price of each is adjusted to match, so what the shares are worth doesn't change.",
                day.Text);
            Assert.Equal(BriefingSections.Dividends, BriefingSections.Of(day.Kind));

            Assert.Empty(Find(facts, Told((soon.Key, soon.Hash, Monday), (day.Key, day.Hash, Monday)), rules: Rules(BriefingSections.Dividends)));
            Assert.Empty(Find(facts, rules: Rules(BriefingSections.Filings)));
        }

        // ---- Sector funds

        [Fact]
        public void A_big_move_is_told_beside_its_sector_funds_same_session_never_as_a_reason()
        {
            var alerts = new List<AlertModel> { new("ACMT", AlertKinds.BigMove, true, 50m, -4.2m, null, null, null) };
            var investments = Portfolio(alerts: alerts) with { Totals = new InvestmentTotalsModel { SpyChangePercent = 0.3m } };
            var plain = Assert.Single(Find(Facts(investments), rules: Rules(BriefingSections.Moves))).Line;
            var facts = Facts(investments) with { SectorMoves = new() { ["ACMT"] = new SectorMove("XLK", -1.1m) } };

            var line = Assert.Single(Find(facts, rules: Rules(BriefingSections.Moves))).Line;

            Assert.Equal("Closed down 4.2% on Mon Jan 11, while SPY rose 0.3% and the technology fund (XLK) fell 1.1%.", line.Text);
            Assert.Equal(plain.Hash, line.Hash);
            var noSpy = Facts(Portfolio(alerts: alerts)) with { SectorMoves = new() { ["ACMT"] = new SectorMove("XLK", -1.1m) } };
            Assert.Equal("Closed down 4.2% on Mon Jan 11, while the technology fund (XLK) fell 1.1%.",
                Assert.Single(Find(noSpy, rules: Rules(BriefingSections.Moves))).Line.Text);
        }

        [Fact]
        public void Only_industries_with_a_plain_sector_have_a_fund()
        {
            Assert.Equal("XLK", SectorFunds.For("Semiconductors", "ACMT"));
            Assert.Equal("XLF", SectorFunds.For(" Banking ", "ACMT"));
            Assert.Null(SectorFunds.For("Retail", "ACMT"));
            Assert.Null(SectorFunds.For(null, "ACMT"));
            Assert.Null(SectorFunds.For("Technology", "XLK"));
            Assert.Equal(11, SectorFunds.Names.Count);
            Assert.All(SectorFunds.ByIndustry.Values, fund => Assert.True(SectorFunds.Names.ContainsKey(fund)));
            Assert.Equal("the health care fund (XLV)", SectorFunds.Label("XLV"));
        }

        // ---- Insider sales and roles, from the SEC's Form 4s

        /// <summary>A made-up Form 4: two sales the same day, tax withheld after them, and an option exercise with its price in a footnote</summary>
        public const string SaleXml = """
            <?xml version="1.0"?>
            <ownershipDocument>
              <schemaVersion>X0508</schemaVersion>
              <documentType>4</documentType>
              <periodOfReport>2027-01-08</periodOfReport>
              <aff10b5One>0</aff10b5One>
              <issuer><issuerCik>0001000001</issuerCik><issuerName>Acme Tools Inc.</issuerName><issuerTradingSymbol>ACMT</issuerTradingSymbol></issuer>
              <reportingOwner>
                <reportingOwnerId><rptOwnerCik>0002000002</rptOwnerCik><rptOwnerName>Example   Jordan</rptOwnerName></reportingOwnerId>
                <reportingOwnerRelationship>
                  <isDirector>1</isDirector><isOfficer>true</isOfficer><officerTitle>Chief Financial Officer</officerTitle>
                  <isTenPercentOwner>0</isTenPercentOwner><isOther>0</isOther>
                </reportingOwnerRelationship>
              </reportingOwner>
              <nonDerivativeTable>
                <nonDerivativeTransaction>
                  <securityTitle><value>Common Stock</value></securityTitle>
                  <transactionDate><value>2027-01-08</value></transactionDate>
                  <transactionCoding><transactionFormType>4</transactionFormType><transactionCode>S</transactionCode><equitySwapInvolved>0</equitySwapInvolved></transactionCoding>
                  <transactionAmounts>
                    <transactionShares><value>15000</value></transactionShares>
                    <transactionPricePerShare><value>50.10</value></transactionPricePerShare>
                    <transactionAcquiredDisposedCode><value>D</value></transactionAcquiredDisposedCode>
                  </transactionAmounts>
                  <postTransactionAmounts><sharesOwnedFollowingTransaction><value>35000</value></sharesOwnedFollowingTransaction></postTransactionAmounts>
                  <ownershipNature><directOrIndirectOwnership><value>D</value></directOrIndirectOwnership></ownershipNature>
                </nonDerivativeTransaction>
                <nonDerivativeTransaction>
                  <securityTitle><value>Common Stock</value></securityTitle>
                  <transactionDate><value>2027-01-08-05:00</value></transactionDate>
                  <transactionCoding><transactionFormType>4</transactionFormType><transactionCode>S</transactionCode><equitySwapInvolved>0</equitySwapInvolved></transactionCoding>
                  <transactionAmounts>
                    <transactionShares><value>10000</value></transactionShares>
                    <transactionPricePerShare><value>49.90</value></transactionPricePerShare>
                    <transactionAcquiredDisposedCode><value>D</value></transactionAcquiredDisposedCode>
                  </transactionAmounts>
                  <postTransactionAmounts><sharesOwnedFollowingTransaction><value>25000</value></sharesOwnedFollowingTransaction></postTransactionAmounts>
                  <ownershipNature><directOrIndirectOwnership><value>D</value></directOrIndirectOwnership></ownershipNature>
                </nonDerivativeTransaction>
                <nonDerivativeTransaction>
                  <securityTitle><value>Common Stock</value></securityTitle>
                  <transactionDate><value>2027-01-08</value></transactionDate>
                  <transactionCoding><transactionFormType>4</transactionFormType><transactionCode>F</transactionCode><equitySwapInvolved>0</equitySwapInvolved></transactionCoding>
                  <transactionAmounts>
                    <transactionShares><value>500</value></transactionShares>
                    <transactionPricePerShare><value>50.00</value></transactionPricePerShare>
                    <transactionAcquiredDisposedCode><value>D</value></transactionAcquiredDisposedCode>
                  </transactionAmounts>
                  <postTransactionAmounts><sharesOwnedFollowingTransaction><value>24500</value></sharesOwnedFollowingTransaction></postTransactionAmounts>
                  <ownershipNature><directOrIndirectOwnership><value>D</value></directOrIndirectOwnership></ownershipNature>
                </nonDerivativeTransaction>
              </nonDerivativeTable>
              <derivativeTable>
                <derivativeTransaction>
                  <securityTitle><value>Stock Option (right to buy)</value></securityTitle>
                  <transactionDate><value>2027-01-07</value></transactionDate>
                  <transactionCoding><transactionFormType>4</transactionFormType><transactionCode>M</transactionCode><equitySwapInvolved>0</equitySwapInvolved></transactionCoding>
                  <transactionAmounts>
                    <transactionShares><value>2000</value></transactionShares>
                    <transactionPricePerShare><footnoteId id="F1"/></transactionPricePerShare>
                    <transactionAcquiredDisposedCode><value>D</value></transactionAcquiredDisposedCode>
                  </transactionAmounts>
                  <postTransactionAmounts><sharesOwnedFollowingTransaction><value>0</value></sharesOwnedFollowingTransaction></postTransactionAmounts>
                  <ownershipNature><directOrIndirectOwnership><value>D</value></directOrIndirectOwnership></ownershipNature>
                </derivativeTransaction>
              </derivativeTable>
              <footnotes><footnote id="F1">The option's price is in the plan.</footnote></footnotes>
            </ownershipDocument>
            """;

        private static readonly InsiderRoles Officer = new(true, true, "Chief Financial Officer", false, null);

        private static InsiderForm Form(string accession, string form, DateOnly filed, bool prePlanned, params InsiderFormTrade[] trades) =>
            new(accession, form, filed, [new InsiderOwner("Example Jordan", Officer)], prePlanned, trades,
                $"https://www.sec.gov/Archives/edgar/data/1000001/{accession.Replace("-", "")}/form4.xml");

        private static InsiderFormTrade Sold(DateOnly on, decimal shares, decimal price, decimal after) => new(on, "S", shares, price, true, after, true, false);

        [Fact]
        public void A_Form_4_is_read_for_its_people_roles_pre_planned_box_and_rows()
        {
            var form = Form4Xml.Parse(SaleXml);

            Assert.NotNull(form);
            Assert.Equal("4", form.Form);
            var owner = Assert.Single(form.Owners);
            Assert.Equal("Example Jordan", owner.Name);
            Assert.Equal("Director, Chief Financial Officer", owner.Roles.Words());
            Assert.False(form.PrePlanned);
            Assert.Equal(4, form.Trades.Count);
            Assert.Equal(new InsiderFormTrade(Friday, "S", 10000m, 49.90m, true, 25000m, true, false), form.Trades[1]);
            var option = Assert.Single(form.Trades, t => t.Derivative);
            Assert.Null(option.Price);

            Assert.True(Form4Xml.Parse(SaleXml.Replace("<aff10b5One>0</aff10b5One>", "<aff10b5One>1</aff10b5One>"))!.PrePlanned);
            Assert.Equal("4/A", Form4Xml.Parse(SaleXml.Replace("<documentType>4</documentType>", "<documentType>4/A</documentType>"))!.Form);
            // Another form, a document that isn't a form, and one with a DTD are never read
            Assert.Null(Form4Xml.Parse(SaleXml.Replace("<documentType>4</documentType>", "<documentType>3</documentType>")));
            Assert.Null(Form4Xml.Parse("<html><body>Not a form</body></html>"));
            Assert.Null(Form4Xml.Parse("""
                <?xml version="1.0"?>
                <!DOCTYPE ownershipDocument [<!ENTITY outside SYSTEM "file:///c:/windows/win.ini">]>
                <ownershipDocument><documentType>4</documentType><reportingOwner><reportingOwnerId><rptOwnerName>&outside;</rptOwnerName></reportingOwnerId></reportingOwner></ownershipDocument>
                """));
            Assert.Equal("form4.xml", Form4Xml.XmlName("xslF345X05/form4.xml"));
            Assert.Null(Form4Xml.XmlName("xslF345X05/form4.htm"));
        }

        [Fact]
        public void A_large_sale_not_marked_pre_planned_is_told_with_the_role_as_filed()
        {
            var forms = new Dictionary<string, IReadOnlyList<InsiderForm>>
            {
                ["ACMT"] = [Form("0001000001-27-000001", "4", Monday, false, Sold(Friday, 15000m, 50.10m, 35000m), Sold(Friday, 10000m, 49.90m, 25000m))],
            };
            var facts = Facts() with { InsiderForms = forms };

            var line = Assert.Single(Find(facts, rules: Rules(BriefingSections.InsiderSales))).Line;

            Assert.Equal(BriefingEventKinds.InsiderSale, line.Kind);
            Assert.Equal("An insider sold shares on the open market. Example Jordan (Director, Chief Financial Officer) sold 25,000 shares at an average of $50.02 on Fri Jan 8, about $1,250,000. That's 50.0% of what they held directly. The filing doesn't mark it as made under a pre-planned trading plan (Rule 10b5-1).",
                line.Text);
            Assert.Equal("Form 4, filed Jan 11. SEC EDGAR.", line.Source);
            Assert.Equal("insider-sale:ACMT:EXAMPLE JORDAN:2027-01-08", line.Key);
            Assert.Equal("https://www.sec.gov/Archives/edgar/data/1000001/000100000127000001/form4.xml", BriefingEvents.SaleUrl(facts, "ACMT", line.Key));
            // Insider purchases alone don't turn sales on
            Assert.Empty(Find(facts, rules: Rules(BriefingSections.Insiders)));
            Assert.DoesNotContain(BriefingSections.InsiderSales, BriefingSections.Default);
        }

        [Fact]
        public void Pre_planned_small_and_watched_stock_sales_are_left_out()
        {
            List<EventLine> Told(string symbol, InsiderForm form) =>
                Find(Facts() with { InsiderForms = new() { [symbol] = [form] } }, rules: Rules(BriefingSections.InsiderSales));

            // Pre-planned, however large
            Assert.Empty(Told("ACMT", Form("0001000001-27-000002", "4", Monday, true, Sold(Friday, 40000m, 50m, 0m))));
            // Under $1,000,000 and under 25% of what they held
            Assert.Empty(Told("ACMT", Form("0001000001-27-000003", "4", Monday, false, Sold(Friday, 1000m, 50m, 99000m))));
            // 25% or more of what they held is enough, whatever it's worth
            Assert.Single(Told("ACMT", Form("0001000001-27-000004", "4", Monday, false, Sold(Friday, 1000m, 50m, 3000m))));
            // A stock that's only watched
            Assert.Empty(Told("CDRW", Form("0001000001-27-000005", "4", Monday, false, Sold(Friday, 40000m, 50m, 0m))));
            // Filed before the briefing's days
            Assert.Empty(Told("ACMT", Form("0001000001-27-000006", "4", Friday, false, Sold(Friday, 40000m, 50m, 0m))));
        }

        [Fact]
        public void A_correction_to_a_sale_already_told_comes_marked_corrected()
        {
            var original = Form("0001000001-27-000001", "4", Monday, false, Sold(Friday, 25000m, 50m, 25000m));
            var facts = Facts() with { InsiderForms = new() { ["ACMT"] = [original] } };
            var told = Assert.Single(Find(facts, rules: Rules(BriefingSections.InsiderSales))).Line;
            var ledger = Told((told.Key, told.Hash, Monday));

            // The same form again: nothing new
            Assert.Empty(Find(facts, ledger, since: Tuesday, rules: Rules(BriefingSections.InsiderSales)));

            // A 4/A with other figures replaces them
            var amended = Form("0001000001-27-000007", "4/A", Tuesday, false, Sold(Friday, 20000m, 50m, 30000m));
            var corrected = Assert.Single(Find(facts with { InsiderForms = new() { ["ACMT"] = [amended, original] } }, ledger, since: Tuesday,
                rules: Rules(BriefingSections.InsiderSales))).Line;
            Assert.Equal(BriefingMarks.Corrected, corrected.Mark);
            Assert.Contains("sold 20,000 shares at $50.00", corrected.Text);
            Assert.Equal("Form 4/A, filed Jan 12. SEC EDGAR.", corrected.Source);

            // A 4/A that only checks the pre-planned box still corrects what was told
            var planned = Form("0001000001-27-000008", "4/A", Tuesday, true, Sold(Friday, 25000m, 50m, 25000m));
            var nowPlanned = Assert.Single(Find(facts with { InsiderForms = new() { ["ACMT"] = [planned, original] } }, ledger, since: Tuesday,
                rules: Rules(BriefingSections.InsiderSales))).Line;
            Assert.Equal(BriefingMarks.Corrected, nowPlanned.Mark);
            Assert.EndsWith("The filing marks it as made under a pre-planned trading plan (Rule 10b5-1).", nowPlanned.Text);
        }

        [Fact]
        public void A_purchase_gets_the_buyers_role_from_their_Form_4_without_changing_what_was_told()
        {
            var facts = Facts() with { Insiders = new() { ["ACMT"] = [Purchase("Jordan Example", Friday, 3000m, 40m, 13000m, Monday)] } };
            var plain = Assert.Single(Find(facts, rules: Rules(BriefingSections.Insiders))).Line;
            var bought = new InsiderFormTrade(Friday, "P", 3000m, 40m, false, 13000m, true, false);
            var withForm = facts with { InsiderForms = new() { ["ACMT"] = [Form("0001000001-27-000009", "4", Monday, false, bought)] } };

            var line = Assert.Single(Find(withForm, rules: Rules(BriefingSections.Insiders))).Line;

            Assert.Contains("Jordan Example (Director, Chief Financial Officer) bought 3,000 shares at $40.00 on Fri Jan 8", line.Text);
            Assert.Equal(plain.Hash, line.Hash);
            // A form for another day isn't this purchase's
            var otherDay = facts with { InsiderForms = new() { ["ACMT"] = [Form("0001000001-27-000010", "4", Monday, false, bought with { Date = Monday })] } };
            Assert.Equal(plain.Text, Assert.Single(Find(otherDay, rules: Rules(BriefingSections.Insiders))).Line.Text);
        }

        // ---- Lobbying votes

        [Fact]
        public void A_vote_on_a_bill_a_held_companys_lobbying_report_names_is_told_as_facts()
        {
            LobbyingVoteModel Vote(string symbol, string? result, int yes, int no, string chamber = "house") =>
                new(symbol, "ACME TOOLS INC", "Q3 2026", "H.R. 1234", chamber, Friday, "On Passage", result, yes, no,
                    "https://clerk.house.gov/Votes/2027001", "https://lda.gov/filings/public/filing/f-9/print/", 7);
            List<EventLine> Lines(LobbyingVoteModel vote) =>
                Find(Facts() with { LobbyingVotes = [vote] }, rules: Rules(BriefingSections.Lobbying));

            var passed = Assert.Single(Lines(Vote("ACMT", "Passed", 220, 210))).Line;
            Assert.Equal("ACME TOOLS INC's lobbying report for Q3 2026 names H.R. 1234. The House passed it 220–210 on Fri Jan 8.", passed.Text);
            Assert.Equal("Lobbying report: LDA.gov. Vote: the Clerk of the House.", passed.Source);
            Assert.Equal("lobbying-vote:ACMT:7", passed.Key);
            Assert.EndsWith("names H.R. 1234. The Senate voted it down 45–52 on Fri Jan 8.",
                Assert.Single(Lines(Vote("ACMT", "Bill Defeated", 45, 52, "senate"))).Line.Text);
            // Only for stocks held, and only when turned on
            Assert.Empty(Lines(Vote("CDRW", "Passed", 220, 210)));
            Assert.Empty(Find(Facts() with { LobbyingVotes = [Vote("ACMT", "Passed", 220, 210)] }, rules: Rules(BriefingSections.Congress)));
            Assert.DoesNotContain(BriefingSections.Lobbying, BriefingSections.Default);
        }

        [Theory]
        [InlineData("On Passage", true)]
        [InlineData("On Passage of the Bill", true)]
        [InlineData("On Motion to Suspend the Rules and Pass, as Amended", true)]
        [InlineData("On the Joint Resolution", true)]
        [InlineData("On the Cloture Motion", false)]
        [InlineData("On Motion to Recommit", false)]
        [InlineData("On the Amendment", false)]
        public void Only_votes_on_passage_count(string question, bool passage) =>
            Assert.Equal(passage, GetLobbyingVotesQueryHandler.IsPassage(question));
    }

    /// <summary>The lobbying votes' join, on made-up reports, bills and votes</summary>
    public sealed class LobbyingVotesQueryTests : IDisposable
    {
        private readonly TestHost host = new();

        public void Dispose() => host.Dispose();

        private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

        private void Seed()
        {
            var context = host.Context;
            context.LobbyingClientMatches.AddRange(
                new LobbyingClientMatch { Ticker = "ACMT", Company = "Acme Tools Inc.", ClientKey = "ACMETOOLS", ClientName = "ACME TOOLS INC", Records = 1,
                    Status = LobbyingClientMatch.Approved, UpdatedAt = Now },
                // Only suggested: never used
                new LobbyingClientMatch { Ticker = "BRCH", Company = "Birch Foods Co.", ClientKey = "BIRCHFOODS", ClientName = "BIRCH FOODS CO", Records = 1,
                    Status = LobbyingClientMatch.Suggested, UpdatedAt = Now });
            context.LobbyingReports.AddRange(
                new LobbyingReport
                {
                    FilingUuid = "f-9", ClientId = 1, ClientName = "ACME TOOLS INC", ClientKey = "ACMETOOLS", Year = 2026, Period = "third_quarter", FilingType = "Q3",
                    DocumentUrl = "https://lda.gov/filings/public/filing/f-9/print/", BillsNamed = 2, FetchedAt = Now,
                    Bills =
                    [
                        new LobbyingReportBill { FilingUuid = "f-9", Written = "H.R. 1234", Congress = 119, Type = "hr", Number = 1234, Check = LobbyingReportBill.Matches },
                        new LobbyingReportBill { FilingUuid = "f-9", Written = "S. 77", Congress = 119, Type = "s", Number = 77, Check = LobbyingReportBill.TitleDisagrees },
                    ],
                },
                new LobbyingReport
                {
                    FilingUuid = "f-10", ClientId = 2, ClientName = "BIRCH FOODS CO", ClientKey = "BIRCHFOODS", Year = 2026, Period = "third_quarter", FilingType = "Q3",
                    BillsNamed = 1, FetchedAt = Now,
                    Bills = [new LobbyingReportBill { FilingUuid = "f-10", Written = "H.R. 1234", Congress = 119, Type = "hr", Number = 1234, Check = LobbyingReportBill.Matches }],
                });
            context.CongressVotes.AddRange(
                Vote(1, "house", new DateOnly(2026, 12, 10), "On Passage", "hr", 1234, "Passed"),
                Vote(2, "senate", new DateOnly(2026, 12, 9), "On the Cloture Motion", "hr", 1234, "Agreed to"),
                Vote(3, "house", new DateOnly(2026, 11, 20), "On Passage", "hr", 1234, "Passed"),
                Vote(4, "senate", new DateOnly(2026, 12, 11), "On Passage of the Bill", "s", 77, "Bill Passed"));
            context.SaveChanges();
        }

        private static CongressVote Vote(int id, string chamber, DateOnly date, string question, string type, int number, string result) => new()
        {
            CongressVoteId = id, Chamber = chamber, Congress = 119, Session = 2, Number = id, Date = date, Question = question, Result = result,
            BillType = type, BillNumber = number, Yes = 220, No = 210, Url = $"https://clerk.house.gov/Votes/2026{id:D3}",
        };

        [Fact]
        public async Task Only_passage_votes_in_the_days_asked_on_bills_an_approved_clients_report_names()
        {
            Seed();

            var votes = await new GetLobbyingVotesQueryHandler(host.Context)
                .Handle(new GetLobbyingVotesQuery(["ACMT", "BRCH"], new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 15)), default);

            var vote = Assert.Single(votes);
            Assert.Equal(("ACMT", "ACME TOOLS INC", "Q3 2026", "H.R. 1234", 1), (vote.Symbol, vote.Client, vote.Quarter, vote.Bill, vote.VoteId));
            Assert.Equal("https://lda.gov/filings/public/filing/f-9/print/", vote.ReportUrl);
        }
    }

    /// <summary>The market-watch job's Form 4s: listed and read once from a scripted SEC, then read back from what's saved</summary>
    public sealed class InsiderFormsServiceTests : IDisposable
    {
        private const long Cik = 1000001;
        private readonly PlatformContext platform = MarketTestKit.Platform();
        private readonly Financial.PlaidTestKit.FakeClock clock = new(new DateTimeOffset(2027, 1, 12, 1, 45, 0, TimeSpan.Zero));
        private readonly FakeEdgar edgar = new();

        public InsiderFormsServiceTests()
        {
            edgar.Companies.Add(new EdgarCompany(Cik, "ACMT"));
            edgar.Filings[Cik] =
            [
                new EdgarFiling("4", Monday, null, [], "0001000001-27-000001", "xslF345X05/form4.xml"),
                new EdgarFiling("4", Friday, null, [], "0001000001-27-000002", "xslF345X05/form4-b.xml"),
                // Listed, but older than the two weeks read
                new EdgarFiling("4", new DateOnly(2026, 12, 20), null, [], "0001000001-26-000009", "xslF345X05/form4.xml"),
                new EdgarFiling("8-K", Monday, null, ["5.02"], "0001000001-27-000003", "acme-8k.htm"),
            ];
            edgar.Documents["0001000001-27-000001/form4.xml"] = BriefingMoreDataTests.SaleXml;
            // A document that can't be read is saved as such and never asked for again
            edgar.Documents["0001000001-27-000002/form4-b.xml"] = "<html>Not a form</html>";
        }

        public void Dispose() => platform.Dispose();

        private InsiderFormsService Service()
        {
            var pacing = new NoWaitPacing(wait => clock.Now += wait);
            var filings = new EdgarFilingsService(platform, edgar, new MarketApiLimiter(platform, clock), pacing, clock);
            return new InsiderFormsService(platform, edgar, filings, new MarketApiLimiter(platform, clock), pacing, clock, NullLogger<InsiderFormsService>.Instance);
        }

        [Fact]
        public async Task Each_new_form_is_read_once_and_a_briefing_reads_what_was_saved()
        {
            var first = await Service().RefreshAsync(["ACMT"], default);

            Assert.Equal((1, 2, 0, false), (first.Listed, first.Read, first.Left, first.Failed));
            Assert.Equal(["tickers", $"filings:{Cik}", "document:form4.xml", "document:form4-b.xml"], edgar.Asked);

            var again = await Service().RefreshAsync(["ACMT"], default);
            Assert.Equal((0, 0), (again.Listed, again.Read));
            Assert.Equal(4, edgar.Asked.Count);

            var saved = await Service().GetAsync(["ACMT", "BRCH"], new DateOnly(2026, 12, 13), default);
            var form = Assert.Single(Assert.Single(saved).Value);
            Assert.Equal(("0001000001-27-000001", "4", Monday, false), (form.Accession, form.Form, form.FiledOn, form.PrePlanned));
            Assert.Equal("Example Jordan", form.Owners[0].Name);
            Assert.Equal(4, form.Trades.Count);
            Assert.Equal("https://www.sec.gov/Archives/edgar/data/1000001/000100000127000001/form4.xml", form.Url);
            // Reading never calls the SEC
            Assert.Equal(4, edgar.Asked.Count);
        }

        [Fact]
        public async Task A_refusal_holds_off_and_leaves_the_forms_for_the_next_run()
        {
            edgar.DocumentOutcome = EdgarOutcome.RateLimited;

            var result = await Service().RefreshAsync(["ACMT"], default);

            Assert.True(result.Failed);
            Assert.Equal(0, result.Read);
            Assert.True(result.Left >= 1);
            Assert.Single(edgar.Asked, a => a.StartsWith("document:", StringComparison.Ordinal));
            Assert.Empty(await Service().GetAsync(["ACMT"], new DateOnly(2026, 12, 13), default));
        }
    }
}
