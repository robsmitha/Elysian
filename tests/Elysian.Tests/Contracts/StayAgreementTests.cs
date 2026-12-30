using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Stays;
using Elysian.Application.Features.Studio;
using Elysian.Application.Features.Studio.Commands;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.RichText;
using Elysian.Infrastructure.Services;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Contracts
{
    /// <summary>
    /// Rental agreements: what fills one in, which wording a stay gets, that a stay is sent one and only one,
    /// what a cancelled or a test stay does to it, and that nobody on a stays site ever reads "contract".
    /// </summary>
    public class StayAgreementTests : IDisposable
    {
        private static readonly ElysianTenantInfo Lake = new() { Id = "tenant-1", Identifier = "lake", Name = "Lake Cabins", Platform = PlatformNames.Stays };
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other Cabins", Platform = PlatformNames.Stays };

        private readonly TestHost host;
        private readonly ElysianContext site;
        private readonly IMultiTenantContextAccessor<ElysianTenantInfo> accessor;
        private readonly List<OutgoingEmail> sent = [];
        private readonly StaySettings settings = new();
        private readonly Guid cabin = Guid.NewGuid();
        private readonly Guid loft = Guid.NewGuid();
        private DateTimeOffset now = new(2026, 12, 14, 15, 0, 0, TimeSpan.Zero);
        private Exception? emailFails;

        public StayAgreementTests()
        {
            host = new TestHost(clock: Clock());
            (site, accessor) = host.AsTenant(Lake);
            site.StayProperties.AddRange(Property(cabin, "The Lake Cabin", "lake-cabin", 0), Property(loft, "The Loft", "loft", 1));
            site.TenantDomains.Add(new TenantDomain { Host = "lake.example.com", Kind = TenantDomainKinds.Custom, Status = TenantDomainStatuses.Active, IsPrimary = true });
            site.TenantModules.Add(new TenantModule { TenantId = Lake.Id!, ModuleKey = ModuleNames.Studio, Status = TenantModuleStatus.Active });
            site.SaveChanges();
        }

        public void Dispose() => host.Dispose();

        // ---- The wording

        [Fact]
        public async Task A_site_starts_with_headings_and_details_and_cant_send_them_until_its_owner_writes_the_rest()
        {
            var model = await List();

            var sample = Assert.Single(model.Templates);
            Assert.Equal("Rental agreement (sample)", sample.Name);
            Assert.False(sample.SendOnBooking);
            Assert.Equal(StayAgreements.Tags, model.Tags);
            Assert.Equal(["The Lake Cabin", "The Loft"], model.Properties!.Select(p => p.Name));
            Assert.False(model.HoldArrival);
            Assert.Equal(3, Docs.Text(sample.Body).Split(StayAgreements.Prompt).Length - 1);
            Assert.True(new SaveContractTemplateCommandValidator(accessor).Validate(new SaveContractTemplateCommand(sample.TemplateId, "Mine", sample.Body)).IsValid);

            Assert.Equal(StayAgreements.StillToWrite, (await Assert.ThrowsAsync<ConflictException>(() => SwitchOn(sample.TemplateId))).Message);
            var draft = await Create(Stay().StayBookingId, sample.TemplateId);
            Assert.Equal(StayAgreements.StillToWrite, (await Assert.ThrowsAsync<ConflictException>(() => Send(draft.ContractId))).Message);
            Assert.Empty(sent);
        }

        [Fact]
        public void Each_kind_of_site_may_use_its_own_details_and_no_others()
        {
            var stays = new SaveContractTemplateCommandValidator(accessor);
            var photographer = new SaveContractTemplateCommandValidator();
            var forGuest = new SaveContractTemplateCommand(null, "A", Docs.Of(Docs.P(Docs.Tag("house_rules"))));
            var forClient = new SaveContractTemplateCommand(null, "A", Docs.Of(Docs.P(Docs.Tag("session_name"))));

            Assert.True(stays.Validate(forGuest).IsValid);
            Assert.False(stays.Validate(forClient).IsValid);
            Assert.True(photographer.Validate(forClient).IsValid);
            Assert.False(photographer.Validate(forGuest).IsValid);
            Assert.Equal("Write the agreement's words.", stays.Validate(new SaveContractTemplateCommand(null, "A", null)).Errors[0].ErrorMessage);
            Assert.Contains("Give the agreement a title", new UpdateContractCommandValidator(accessor).Validate(new UpdateContractCommand(Guid.NewGuid(), "", null)).Errors[0].ErrorMessage);
        }

        [Fact]
        public async Task A_stays_details_fill_it_in_and_what_the_property_becomes_later_changes_nothing()
        {
            var words = string.Join("\n", StayAgreements.Tags.Select(t => $"{t}={{{{{t}}}}}"));
            var stay = Stay(b =>
            {
                b.TotalCents = 123456; b.SecurityDepositCents = 20000; b.Guests = 4; b.PropertyName = "The Cabin, as it was booked";
                b.CancelTermsJson = StayCancelTerms.ToJson(StayCancelTerms.For(StayCancelPolicies.Moderate));
            });
            var draft = await Create(stay.StayBookingId, await Template("Agreement", words));

            Assert.Equal("""
                guest_full_name=Ana Reyes
                site_name=Lake Cabins
                property_name=The Cabin, as it was booked
                property_address=12 Shore Road, Lakeside, NY 12345, United States
                check_in=Friday, January 8, 2027 from 3:00 PM
                check_out=Monday, January 11, 2027 by 11:00 AM
                nights=3 nights
                guests=4 guests
                total=$1,234.56
                security_deposit=$200.00
                cancellation_terms=Cancel at least 5 days before check-in for a full refund. Cancel any time before check-in for 50% back.
                house_rules=No smoking. No parties after 10!
                today=December 14, 2026
                """.ReplaceLineEndings("\n"), Docs.Text(draft.Body));
            Assert.Equal("The Cabin, as it was booked", draft.Stay!.PropertyName);

            var out_ = await Send(draft.ContractId);
            var property = await site.StayProperties.SingleAsync(p => p.StayPropertyId == cabin);
            (property.Name, property.HouseRules, property.AddressLine1) = ("Renamed", "Anything goes", "1 Elsewhere");
            await site.SaveChangesAsync();
            await new SaveContractTemplateCommandHandler(site).Handle(new SaveContractTemplateCommand((await List()).Templates.Single(t => t.Name == "Agreement").TemplateId, "Agreement", Docs.Words("New words")), default);

            var kept = await site.Contracts.AsNoTracking().SingleAsync();
            Assert.Equal(out_.BodyHash, Application.Features.Contracts.Contracts.Hash(kept.Body));
            Assert.Contains("12 Shore Road", kept.Body);
        }

        [Fact]
        public async Task A_detail_nobody_has_is_left_to_see_and_stops_it_going_out()
        {
            // Entered by the owner with no price and no terms, at a place with no street address
            var property = await site.StayProperties.SingleAsync(p => p.StayPropertyId == loft);
            (property.AddressLine1, property.HouseRules) = (null, null);
            await site.SaveChangesAsync();
            var template = await Template("A", "{{property_address}} {{total}} {{cancellation_terms}} {{security_deposit}} {{house_rules}}");

            var draft = await Create(Stay(b => { b.StayPropertyId = loft; b.TotalCents = 0; }).StayBookingId, template);
            Assert.Equal("{{property_address}} {{total}} {{cancellation_terms}} None None.", Docs.Text(draft.Body));
            Assert.Contains("still in the words", (await Assert.ThrowsAsync<ConflictException>(() => Send(draft.ContractId))).Message);

            // A deposit the owner took themselves: only they can say what it was
            property.SecurityDepositCents = 30000;
            await site.SaveChangesAsync();
            var other = await Create(Stay(b => { b.StayPropertyId = loft; b.OtherPaidCents = 5000; b.PaidCents = 5000; }).StayBookingId, template);
            Assert.Contains("{{security_deposit}}", Docs.Text(other.Body));
        }

        // ---- By hand

        [Fact]
        public async Task An_owner_sends_one_a_guest_signs_it_and_nobody_reads_the_word_contract()
        {
            var stay = Stay();
            var draft = await Create(stay.StayBookingId, await Template("Cabin terms", "Hello {{guest_full_name}}."));
            Assert.Equal((ContractStatuses.Draft, "Ana Reyes", "ana@example.com"), (draft.Status, draft.ClientName, draft.ClientEmail));

            var out_ = await Send(draft.ContractId);
            Assert.Equal((ContractStatuses.Sent, "Sam Owner"), (out_.Status, out_.OwnerName));
            var invite = Assert.Single(sent);
            Assert.Equal(("ana@example.com", "Lake Cabins sent you an agreement to sign"), (invite.To, invite.Subject));
            Assert.Contains("The Lake Cabin, January 8, 2027 to January 11, 2027", invite.TextBody);
            Assert.Contains("https://lake.example.com/agreement#", invite.TextBody);

            var seen = await Open(TokenIn(invite));
            Assert.Equal("I agree to sign this agreement electronically, and that my typed name is my signature.", seen.Consent);
            Assert.False(seen.IsTest);
            var signed = await Sign(TokenIn(invite));
            Assert.Equal((ContractStatuses.Signed, "Ana Reyes"), (signed.Status, signed.SignedName));
            Assert.Equal(seen.Consent, (await site.ContractSignatures.AsNoTracking().SingleAsync()).Consent);

            Assert.Equal(["ana@example.com", "owner@example.com"], sent.Skip(1).Select(e => e.To));
            Assert.All(sent, e => Assert.DoesNotContain("contract", (e.Subject + e.TextBody + e.HtmlBody).Replace("lake.example.com", ""), StringComparison.OrdinalIgnoreCase));

            // Everything the owner may be told about it, too
            var refused = new List<string>
            {
                (await Assert.ThrowsAsync<ConflictException>(() => Send(draft.ContractId))).Message,
                (await Assert.ThrowsAsync<ConflictException>(() => Withdraw(draft.ContractId))).Message,
                (await Assert.ThrowsAsync<ConflictException>(() => new DeleteContractCommandHandler(site).Handle(new DeleteContractCommand(draft.ContractId), default))).Message,
                (await Assert.ThrowsAsync<ConflictException>(() => new UpdateContractCommandHandler(site).Handle(new UpdateContractCommand(draft.ContractId, "T", Docs.Words("x")), default))).Message,
                (await Assert.ThrowsAsync<NotFoundException>(() => Open(BookingLinkTokens.New()))).Message,
                (await Assert.ThrowsAsync<NotFoundException>(() => Send(Guid.NewGuid()))).Message,
                (await Assert.ThrowsAsync<ConflictException>(() => Create(stay.StayBookingId))).Message,
            };
            Assert.All(refused, message => Assert.DoesNotContain("contract", message, StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task Only_a_confirmed_stay_with_someone_to_write_to_can_have_one_and_only_one_at_a_time()
        {
            var template = await Template("A", "Words");
            Assert.Equal(StayAgreements.NotConfirmed, (await Assert.ThrowsAsync<ConflictException>(() => Create(Stay(b => b.Status = StayBookingStatuses.Requested).StayBookingId, template))).Message);
            Assert.Equal(StayAgreements.NoEmail, (await Assert.ThrowsAsync<ConflictException>(() => Create(Stay(b => b.GuestEmail = null).StayBookingId, template))).Message);

            var stay = Stay();
            var first = await Create(stay.StayBookingId, template);
            Assert.Equal(StayAgreements.AlreadyHas, (await Assert.ThrowsAsync<ConflictException>(() => Create(stay.StayBookingId, template))).Message);
            await Send(first.ContractId);
            await Withdraw(first.ContractId);
            Assert.Equal(ContractStatuses.Draft, (await Create(stay.StayBookingId, template)).Status);

            // One is always about a stay
            Assert.Equal(StayAgreements.FromReservation, (await Assert.ThrowsAsync<ConflictException>(() =>
                new CreateContractCommandHandler(site, accessor, Clock()).Handle(new CreateContractCommand(Guid.NewGuid(), null, null, "T"), default))).Message);
        }

        [Fact]
        public async Task Another_sites_stay_property_and_wording_are_never_found()
        {
            var (theirs, theirAccessor) = host.AsTenant(Other);
            var theirProperty = Property(Guid.NewGuid(), "Theirs", "theirs", 0);
            theirs.StayProperties.Add(theirProperty);
            await theirs.SaveChangesAsync();
            var stay = Stay();
            var template = await Template("A", "Words");

            Assert.Equal(StayAgreements.NoProperty, (await Assert.ThrowsAsync<ConflictException>(() => Template("B", "Words", theirProperty.StayPropertyId))).Message);
            var create = new CreateStayAgreementCommandHandler(theirs, theirAccessor, Clock());
            await Assert.ThrowsAsync<NotFoundException>(() => create.Handle(new CreateStayAgreementCommand(stay.StayBookingId), default));

            await Send((await Create(stay.StayBookingId, template)).ContractId);
            await Assert.ThrowsAsync<NotFoundException>(() => new OpenClientContractCommandHandler(theirs, theirAccessor, Clock()).Handle(new OpenClientContractCommand(TokenIn(sent[0])), default));
        }

        // ---- By itself

        [Fact]
        public async Task A_stay_booked_after_it_was_switched_on_is_sent_one_once()
        {
            var before = Stay();
            now = now.AddHours(1);
            await SwitchOn(await Template("A", "Hello {{guest_full_name}}"));
            now = now.AddHours(1);
            var stay = Stay(b => b.GuestName = "Ben Ortiz");
            Stay(b => b.GuestEmail = null);
            Stay(b => b.Status = StayBookingStatuses.Requested);
            Stay(b => { b.PaidCents = 5000; b.RefundedCents = 5000; });

            Assert.Contains("1 agreement(s) sent, 0 left as drafts, 0 failed", await Sweep());
            Assert.Contains("no agreements to send", await Sweep());

            var contract = await site.Contracts.AsNoTracking().SingleAsync();
            Assert.Equal((stay.StayBookingId, ContractStatuses.Sent, "Sam Owner"), (contract.StayBookingId, contract.Status, contract.OwnerName));
            Assert.Equal("Hi Ben", sent.Single().TextBody![..6]);
            Assert.Equal(ContractStatuses.Viewed, (await Open(TokenIn(sent[0]))).Status);
            Assert.Null((await Reservation(before.StayBookingId)).Agreement!.ContractId);

            // Withdrawn by its owner: theirs to replace, not the sweep's
            await Withdraw(contract.ContractId);
            Assert.Contains("no agreements to send", await Sweep());
            Assert.Equal(StayAgreements.None, (await Reservation(stay.StayBookingId)).Agreement!.Status);
        }

        [Fact]
        public async Task A_propertys_own_wording_takes_the_place_of_the_general_one()
        {
            var general = await Template("General", "General words");
            var own = await Template("Loft", "Loft words", loft);
            await SwitchOn(general);
            var model = await SwitchOn(own);
            Assert.Equal(["General", "Loft"], model.Templates.Where(t => t.SendOnBooking).Select(t => t.Name));

            Stay(b => { b.StayPropertyId = loft; b.GuestEmail = "loft@example.com"; });
            Stay(b => b.GuestEmail = "cabin@example.com");
            await Sweep();
            var bodies = await site.Contracts.AsNoTracking().ToDictionaryAsync(c => c.ClientEmail!, c => Docs.TextOf(c.Body));
            Assert.Equal(("Loft words", "General words"), (bodies["loft@example.com"], bodies["cabin@example.com"]));

            // Another for the same place takes over; one turned off leaves the rest
            var second = await Template("Loft two", "More", loft);
            Assert.Equal(["General", "Loft two"], (await SwitchOn(second)).Templates.Where(t => t.SendOnBooking).Select(t => t.Name));
            Assert.Equal(StayAgreements.PropertyHasOne, (await Assert.ThrowsAsync<ConflictException>(() =>
                new SaveContractTemplateCommandHandler(site).Handle(new SaveContractTemplateCommand(second, "Loft two", Docs.Words("More")), default))).Message);
            var off = await new SetBookingContractCommandHandler(site, Clock()).Handle(new SetBookingContractCommand(second, null, On: false), default);
            Assert.Equal(["General"], off.Templates.Where(t => t.SendOnBooking).Select(t => t.Name));
        }

        [Fact]
        public async Task One_with_something_to_fill_in_waits_as_a_draft_and_its_owner_is_told_once()
        {
            await SwitchOn(await Template("A", "Total {{total}}"));
            Stay(b => b.TotalCents = 0);

            Assert.Contains("0 agreement(s) sent, 1 left as drafts", await Sweep());
            await Sweep();

            Assert.Equal(ContractStatuses.Draft, (await site.Contracts.AsNoTracking().SingleAsync()).Status);
            Assert.Equal(("owner@example.com", "An agreement needs finishing: Ana Reyes"), (sent.Single().To, sent.Single().Subject));
        }

        [Fact]
        public async Task One_whose_email_never_left_is_not_recorded_and_goes_at_the_next_sweep()
        {
            await SwitchOn(await Template("A", "Words"));
            Stay(b => b.GuestEmail = "one@example.com");
            Stay(b => b.GuestEmail = "two@example.com");
            emailFails = new InvalidOperationException("down");
            Assert.Contains("0 agreement(s) sent, 0 left as drafts, 2 failed", await Sweep());
            Assert.Empty(await site.Contracts.AsNoTracking().ToListAsync());
            Assert.Empty(await site.ClientLinks.AsNoTracking().ToListAsync());

            emailFails = null;
            Assert.Contains("2 agreement(s) sent", await Sweep());
        }

        // ---- A stay that ends, and a test

        [Fact]
        public async Task Cancelling_a_stay_withdraws_an_unsigned_agreement_and_keeps_a_signed_one()
        {
            var template = await Template("A", "Words");
            var (unsigned, signed) = (Stay(), Stay());
            await Send((await Create(unsigned.StayBookingId, template)).ContractId);
            await Send((await Create(signed.StayBookingId, template)).ContractId);
            await Sign(TokenIn(sent[1]));

            // Even before it is withdrawn, one to a stay that was called off doesn't open
            var row = await site.StayBookings.SingleAsync(b => b.StayBookingId == unsigned.StayBookingId);
            row.Status = StayBookingStatuses.Cancelled;
            await site.SaveChangesAsync();
            await Assert.ThrowsAsync<NotFoundException>(() => Open(TokenIn(sent[0])));
            row.Status = StayBookingStatuses.Confirmed;
            await site.SaveChangesAsync();
            Assert.Equal(ContractStatuses.Viewed, (await Open(TokenIn(sent[0]))).Status);

            foreach (var id in new[] { unsigned.StayBookingId, signed.StayBookingId })
            {
                await new CancelStayBookingCommandHandler(site, Clock()).Handle(new CancelStayBookingCommand(id), default);
            }
            Assert.Equal([ContractStatuses.Signed, ContractStatuses.Void], (await site.Contracts.AsNoTracking().ToListAsync()).Select(c => c.Status).Order());
            await Assert.ThrowsAsync<NotFoundException>(() => Sign(TokenIn(sent[0])));
            Assert.Equal(ContractStatuses.Signed, (await Open(TokenIn(sent[1]))).Status);
            Assert.Null(await GuestAgreement(unsigned));
            Assert.True((await GuestAgreement(signed))!.Signed);
        }

        [Fact]
        public async Task A_test_stays_agreement_says_so_everywhere_and_goes_with_the_test()
        {
            await SwitchOn(await Template("A", "Words"));
            var real = Stay();
            var test = Stay(b => { b.IsTest = true; b.GuestEmail = "test@example.com"; });
            await Sweep();

            var invite = sent.Single(e => e.To == "test@example.com");
            Assert.StartsWith("[Test] ", invite.Subject);
            Assert.StartsWith("Test. This isn't an agreement.", invite.TextBody);
            Assert.True((await Open(TokenIn(invite))).IsTest);
            await Sign(TokenIn(invite));
            Assert.Equal(2, sent.Count(e => e.Subject == "[Test] Signed: A"));
            Assert.True((await List()).Items.Single(c => c.Stay!.Id == test.StayBookingId).IsTest);
            Assert.DoesNotContain(await site.StudioContacts.Select(c => c.Email).ToListAsync(), email => email == "test@example.com");

            // Never reminded about
            site.EmailSteps.Add(new EmailStep { StepId = Guid.NewGuid(), Trigger = EmailTriggers.ContractUnsigned, Days = 0, Enabled = true, EnabledAt = now.AddDays(-1), Subject = "s", Message = "m" });
            await site.SaveChangesAsync();
            Assert.Equal(1, await EmailSweep().PlanAsync(default));

            var connections = new PaymentConnections(site, Mock.Of<IPaymentGateway>(), Microsoft.Extensions.Options.Options.Create(new StripeSettings()), accessor, Clock());
            Assert.Equal(1, await new TestCleanup(site, connections, NullLogger<TestCleanup>.Instance).RemoveStaysAsync(default));
            Assert.Equal(real.StayBookingId, (await site.Contracts.AsNoTracking().SingleAsync()).StayBookingId);
            Assert.Empty(await site.ContractSignatures.AsNoTracking().ToListAsync());
            Assert.Single(await site.ClientLinks.AsNoTracking().ToListAsync());
        }

        // ---- What each side sees

        [Fact]
        public async Task Reservations_and_the_guests_page_follow_it_from_sent_to_signed()
        {
            var stay = Stay();
            Assert.Equal(StayAgreements.None, (await Reservation(stay.StayBookingId)).Agreement!.Status);
            var draft = await Create(stay.StayBookingId, await Template("A", "Words"));
            Assert.Null(await GuestAgreement(stay));
            await Send(draft.ContractId);

            Assert.Equal(new StayAgreementState(draft.ContractId, ContractStatuses.Sent), (await Reservation(stay.StayBookingId)).Agreement);
            var button = (await GuestAgreement(stay))!;
            Assert.Equal((false, "/agreement"), (button.Signed, button.Path));
            Assert.DoesNotContain(button.Token, button.ToString());
            Assert.Equal(ContractStatuses.Viewed, (await Open(button.Token)).Status);
            await Sign(button.Token);

            Assert.Equal(ContractStatuses.Signed, (await Reservation(stay.StayBookingId)).Agreement!.Status);
            Assert.True((await GuestAgreement(stay))!.Signed);

            // A key from the booking page is a short one
            now = now.AddHours(3);
            var late = Stay();
            await Send((await Create(late.StayBookingId, (await List()).Templates.Single(t => t.Name == "A").TemplateId)).ContractId);
            var shortKey = (await GuestAgreement(late))!.Token;
            now = now.AddHours(3);
            await Assert.ThrowsAsync<NotFoundException>(() => Open(shortKey));

            // A site without the guests' part shows none of it
            site.TenantModules.Single().Status = TenantModuleStatus.Suspended;
            await site.SaveChangesAsync();
            Assert.Null((await Reservation(stay.StayBookingId)).Agreement);
            Assert.Null(await GuestAgreement(stay));
        }

        [Fact]
        public async Task Its_words_can_be_read_before_booking_with_what_isnt_known_said_plainly()
        {
            var untouched = (await site.PublishedStaysAsync(default)).ToJson();
            Assert.DoesNotContain("agreement", untouched);
            var general = await Template("Terms (sample)", string.Join(" ", StayAgreements.Tags.Select(t => $"{{{{{t}}}}}")));
            // Kept and not sent by itself: nobody is asked for it, so nobody is shown it
            Assert.Equal(untouched, (await site.PublishedStaysAsync(default)).ToJson());

            await SwitchOn(general);
            await SwitchOn(await Template("Loft terms", "For {{property_name}}", loft));
            var stays = await site.PublishedStaysAsync(default);

            Assert.Equal(["all", "loft"], stays.Properties.Select(p => p.Agreement));
            var words = stays.Agreements!.ToDictionary(a => a.Key);
            Assert.Equal(("Terms", "For The Loft"), (words["all"].Title, Docs.Text(words["loft"].Body)));
            var read = Docs.Text(words["all"].Body);
            Assert.StartsWith("your name Lake Cabins the place you book", read);
            Assert.DoesNotContain("{{", read);
            // The street address is a guest's to know once they have booked
            Assert.DoesNotContain("Shore Road", stays.ToJson());

            site.TenantModules.Single().Status = TenantModuleStatus.Suspended;
            await site.SaveChangesAsync();
            Assert.Equal(untouched, (await site.PublishedStaysAsync(default)).ToJson());
        }

        // ---- The emails around it

        [Fact]
        public async Task The_arrival_email_waits_for_the_signature_only_when_its_owner_asked_and_they_are_told_once()
        {
            site.EmailSteps.Add(new EmailStep { StepId = Guid.NewGuid(), Trigger = EmailTriggers.StayBefore, Days = 3, Enabled = true, EnabledAt = now, Subject = "Directions", Message = "Turn left" });
            await SwitchOn(await Template("A", "Words"));
            var held = Stay(b => b.GuestEmail = "held@example.com");
            await Sweep();
            sent.RemoveAll(e => e.Subject != "Directions" && !e.TextBody!.Contains("/agreement#"));
            var token = TokenIn(sent.Single());
            sent.Clear();
            settings.HoldArrivalUntilSigned = true;

            // Three days before, ten in the morning: due, and held
            now = At(1, 5, 10, 1);
            await Sweep();
            Assert.Empty(sent);
            Assert.Equal((StudioEmailStatuses.Pending, StudioEmailReasons.Held), await Waiting());

            // Two days before: the owner hears, once
            now = At(1, 6, 15, 1);
            await Sweep();
            now = now.AddMinutes(15);
            await Sweep();
            Assert.Equal(("owner@example.com", "Ana Reyes hasn't signed their agreement"), (sent.Single().To, sent.Single().Subject));
            Assert.Equal((StudioEmailStatuses.Pending, StudioEmailReasons.HeldAndTold), await Waiting());

            await Sign(token);
            sent.Clear();
            now = now.AddMinutes(15);
            await Sweep();
            Assert.Equal(("held@example.com", "Directions"), (sent.Single().To, sent.Single().Subject));
            Assert.Equal((StudioEmailStatuses.Sent, (string?)null), await Waiting());

            async Task<(string, string?)> Waiting() => await site.StudioEmails.AsNoTracking().Where(e => e.RefId == held.StayBookingId).Select(e => new ValueTuple<string, string?>(e.Status, e.Note)).SingleAsync();
        }

        [Fact]
        public async Task Nothing_is_held_when_the_switch_is_off_or_no_agreement_is_expected_or_it_was_withdrawn()
        {
            site.EmailSteps.Add(new EmailStep { StepId = Guid.NewGuid(), Trigger = EmailTriggers.StayBefore, Days = 3, Enabled = true, EnabledAt = now, Subject = "Directions", Message = "Turn left" });
            await site.SaveChangesAsync();
            settings.HoldArrivalUntilSigned = true;
            // Booked before agreements were switched on, so none is coming
            Stay(b => b.GuestEmail = "before@example.com");
            now = now.AddHours(1);
            await SwitchOn(await Template("A", "Words"));
            Stay(b => b.GuestEmail = "withdrawn@example.com");
            await Sweep();
            await Withdraw((await site.Contracts.AsNoTracking().SingleAsync()).ContractId);
            sent.Clear();

            now = At(1, 5, 10, 1);
            await Sweep();
            Assert.Equal(["before@example.com", "withdrawn@example.com"], sent.Where(e => e.Subject == "Directions").Select(e => e.To).Order());
        }

        [Fact]
        public async Task A_guest_who_hasnt_signed_is_reminded_with_a_link_that_works_and_one_who_has_isnt()
        {
            site.EmailSteps.Add(new EmailStep
            {
                StepId = Guid.NewGuid(), Trigger = EmailTriggers.ContractUnsigned, Days = 3, Enabled = true, EnabledAt = now, Subject = "Your agreement for {{property_name}}",
                Message = "Hi {{guest_name}}, {{document_name}} for {{check_in}}",
            });
            await SwitchOn(await Template("House terms", "Words"));
            Stay(b => b.GuestEmail = "waits@example.com");
            Stay(b => b.GuestEmail = "signed@example.com");
            await Sweep();
            await Sign(TokenIn(sent.Single(e => e.To == "signed@example.com")));
            sent.Clear();

            now = now.AddDays(3).AddMinutes(1);
            await Sweep();
            var reminder = Assert.Single(sent);
            Assert.Equal(("waits@example.com", "Your agreement for The Lake Cabin"), (reminder.To, reminder.Subject));
            Assert.Contains("Hi Ana, House terms for Friday, January 8, 2027 from 3:00 PM", reminder.TextBody);
            Assert.Equal(ContractStatuses.Viewed, (await Open(TokenIn(reminder))).Status);
        }

        [Fact]
        public async Task The_switch_for_the_arrival_email_is_kept_with_the_sites_stay_settings()
        {
            using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
            site.TenantSettings.Add(new TenantSetting { Section = StaySettings.SectionName, Json = """{"ConfirmMode":"request"}""" });
            await site.SaveChangesAsync();

            var model = await new SetArrivalHoldCommandHandler(site, cache, accessor).Handle(new SetArrivalHoldCommand(true), default);

            Assert.True(model.HoldArrival);
            Assert.Equal("""{"ConfirmMode":"request","HoldArrivalUntilSigned":true}""", (await site.TenantSettings.AsNoTracking().SingleAsync()).Json);
            await Assert.ThrowsAsync<ConflictException>(() => new SetArrivalHoldCommandHandler(host.Context, cache, host.TenantAccessor).Handle(new SetArrivalHoldCommand(true), default));
        }

        // ---- Helpers

        private static DateTimeOffset At(int month, int day, int hour, int minute) => new DateTimeOffset(2027, month, day, hour, minute, 0, TimeSpan.FromHours(-5)).ToUniversalTime();

        private static StayProperty Property(Guid id, string name, string slug, int order) => new()
        {
            StayPropertyId = id, Slug = slug, Name = name, TimeZone = "America/New_York", SortOrder = order, Status = StayPropertyStatuses.Listed, CheckInTime = new TimeOnly(15, 0),
            CheckOutTime = new TimeOnly(11, 0), AddressLine1 = "12 Shore Road", City = "Lakeside", Region = "NY", PostalCode = "12345", Country = "US", HouseRules = "- No smoking\n• No parties after 10!",
        };

        private StayBooking Stay(Action<StayBooking>? change = null)
        {
            var stay = new StayBooking
            {
                StayBookingId = Guid.NewGuid(), Reference = "S" + Guid.NewGuid().ToString("N")[..7], StayPropertyId = cabin, PropertyName = "The Lake Cabin", PropertySlug = "lake-cabin",
                CheckIn = new(2027, 1, 8), CheckOut = new(2027, 1, 11), Guests = 2, GuestName = "Ana Reyes", GuestEmail = "ana@example.com", Status = StayBookingStatuses.Confirmed,
                Source = StayBookingSources.Site, Currency = "usd", TotalCents = 50000, ConfirmedAt = now,
            };
            change?.Invoke(stay);
            site.StayBookings.Add(stay);
            site.SaveChanges();
            return stay;
        }

        private TimeProvider Clock()
        {
            var clock = new Mock<TimeProvider>();
            clock.Setup(c => c.GetUtcNow()).Returns(() => now);
            return clock.Object;
        }

        private IEmailService Emails()
        {
            var emails = new Mock<IEmailService>();
            emails.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>())).Returns((OutgoingEmail email, CancellationToken _) =>
            {
                if (emailFails != null)
                {
                    throw emailFails;
                }
                sent.Add(email);
                return Task.FromResult<string?>("email-1");
            });
            return emails.Object;
        }

        private static ITenantSettings<ResendSettings> Resend() => new FixedTenantSettings<ResendSettings>(new ResendSettings { ToEmailAddress = "owner@example.com" });

        private static string TokenIn(OutgoingEmail email) => email.TextBody![(email.TextBody.IndexOf("/agreement#", StringComparison.Ordinal) + 11)..][..43];

        private Task<ContractsModel> List() => new GetContractsQueryHandler(site, new FixedTenantSettings<StaySettings>(settings)).Handle(new GetContractsQuery(), default);

        private async Task<Guid> Template(string name, string words, Guid? property = null) =>
            (await new SaveContractTemplateCommandHandler(site).Handle(new SaveContractTemplateCommand(null, name, Docs.Str(words), property), default)).Templates.Single(t => t.Name == name).TemplateId;

        private Task<ContractsModel> SwitchOn(Guid template) => new SetBookingContractCommandHandler(site, Clock()).Handle(new SetBookingContractCommand(template, "Sam Owner"), default);

        private Task<ContractModel> Create(Guid stay, Guid? template = null) => new CreateStayAgreementCommandHandler(site, accessor, Clock()).Handle(new CreateStayAgreementCommand(stay, template), default);

        private Task<ContractModel> Send(Guid id) => new SendContractCommandHandler(site, Emails(), Resend(), accessor, Clock()).Handle(new SendContractCommand(id, "Sam Owner"), default);

        private Task<ContractModel> Withdraw(Guid id) => new VoidContractCommandHandler(site, Clock()).Handle(new VoidContractCommand(id), default);

        private Task<ClientContractModel> Open(string token) => new OpenClientContractCommandHandler(site, accessor, Clock()).Handle(new OpenClientContractCommand(token), default);

        private Task<ClientContractModel> Sign(string token) =>
            new SignClientContractCommandHandler(site, Emails(), Resend(), accessor, Clock(), NullLogger<SignClientContractCommandHandler>.Instance)
                .Handle(new SignClientContractCommand(token, "Ana Reyes", true), default);

        private Task<StayBookingModel> Reservation(Guid id) => new GetStayBookingQueryHandler(site, Clock()).Handle(new GetStayBookingQuery(id), default);

        private async Task<StayGuestAgreementModel?> GuestAgreement(StayBooking stay) =>
            await site.GuestAgreementAsync(await site.StayBookings.AsNoTracking().SingleAsync(b => b.StayBookingId == stay.StayBookingId), now, default);

        private StudioEmailSweep EmailSweep() => new(site, Emails(), Resend(), accessor, Clock(), NullLogger<StudioEmailSweep>.Instance, emailSite: new StudioEmailSite(site, accessor),
            staySettings: new FixedTenantSettings<StaySettings>(settings));

        /// <summary>The quarter-hourly job as it runs: agreements first, then the emails about them</summary>
        private async Task<string> Sweep()
        {
            var agreements = await new SendBookingContractsCommandHandler(site, Emails(), Resend(), accessor, Clock(), NullLogger<SendBookingContractsCommandHandler>.Instance)
                .Handle(new SendBookingContractsCommand(), default);
            return agreements + "; " + await new RunStudioSweepCommandHandler(EmailSweep(), site, Clock()).Handle(new RunStudioSweepCommand(), default);
        }
    }
}
