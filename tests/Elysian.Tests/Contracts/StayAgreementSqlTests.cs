using Elysian.Application.Features.Contracts;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Contracts
{
    /// <summary>
    /// What only a real SQL Server can show of agreements: two sweeps at the same moment send a guest one, a
    /// guest signing while the stay is cancelled has one outcome, and one site's are hidden from another by the
    /// database itself. Does nothing without ELYSIAN_TEST_SQL.
    /// </summary>
    public sealed class StayAgreementSqlTests : IDisposable
    {
        private static readonly ElysianTenantInfo Lake = new() { Id = "tenant-a", Identifier = "a", Name = "Lake", Platform = PlatformNames.Stays };
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-b", Identifier = "b", Name = "Other", Platform = PlatformNames.Stays };

        private readonly SqlTestDatabase sql = new("AgreementTest");
        private readonly List<OutgoingEmail> sent = [];

        public void Dispose() => sql.Dispose();

        [Fact]
        public async Task Two_sweeps_at_once_send_one_agreement_and_signing_and_cancelling_at_once_has_one_outcome()
        {
            if (!SqlTestDatabase.Available)
            {
                return;
            }
            foreach (var tenant in new[] { Lake, Other })
            {
                var start = sql.Context(tenant);
                start.TenantDomains.Add(new TenantDomain { Host = $"{tenant.Identifier}.example.com", Kind = TenantDomainKinds.Custom, Status = TenantDomainStatuses.Active, IsPrimary = true });
                start.ContractTemplates.Add(new ContractTemplate { TemplateId = Guid.NewGuid(), Name = "Terms", Body = "Hello {{guest_full_name}}", SendOnBooking = true, SignAs = "Sam", SendOnBookingSince = DateTimeOffset.UtcNow.AddHours(-1) });
                start.StayBookings.AddRange(Enumerable.Range(1, 5).Select(n => Stay($"{tenant.Identifier}{n}@example.com")));
                await start.SaveChangesAsync();
            }

            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Sweep(Lake))));

            Assert.Equal(5, sql.Scalar("SELECT COUNT(*) FROM [Contract] WHERE [Status] = 'sent'", Lake.Id));
            Assert.Equal(5, sent.Count);
            Assert.Equal(5, sent.Select(e => e.To).Distinct().Count());
            Assert.Equal(0, sql.Scalar("SELECT COUNT(*) FROM [Contract]", Other.Id));
            Assert.Equal(0, sql.Scalar("SELECT COUNT(*) FROM [Contract]", null));

            // Each guest signs in the moment their stay's agreement is withdrawn: one of the two stands, never both
            foreach (var email in sent.ToList())
            {
                var token = email.TextBody![(email.TextBody.IndexOf("/agreement#", StringComparison.Ordinal) + 11)..][..43];
                var context = sql.Context(Lake);
                var contract = await context.Contracts.AsNoTracking().SingleAsync(c => c.ClientEmail == email.To);
                var stay = await context.StayBookings.AsNoTracking().SingleAsync(b => b.StayBookingId == contract.StayBookingId);

                var sign = Task.Run(async () =>
                {
                    try
                    {
                        await new SignClientContractCommandHandler(sql.Context(Lake), Emails(), Resend(), SqlTestDatabase.Accessor(Lake), TimeProvider.System, NullLogger<SignClientContractCommandHandler>.Instance)
                            .Handle(new SignClientContractCommand(token, "Ana Reyes", true), default);
                        return true;
                    }
                    catch (Elysian.Application.Exceptions.NotFoundException)
                    {
                        return false;
                    }
                });
                var withdraw = Task.Run(() => sql.Context(Lake).WithdrawAgreementAsync(stay, DateTimeOffset.UtcNow, null, default));
                await Task.WhenAll(sign, withdraw);

                var signatures = sql.Scalar($"SELECT COUNT(*) FROM [ContractSignature] WHERE [ContractId] = '{contract.ContractId}'", Lake.Id);
                var status = await context.Contracts.AsNoTracking().Where(c => c.ContractId == contract.ContractId).Select(c => c.Status).SingleAsync();
                Assert.Equal(await sign ? (1, ContractStatuses.Signed) : (0, ContractStatuses.Void), (signatures, status));
            }
        }

        private Task<string> Sweep(ElysianTenantInfo tenant) =>
            new SendBookingContractsCommandHandler(sql.Context(tenant), Emails(), Resend(), SqlTestDatabase.Accessor(tenant), TimeProvider.System, NullLogger<SendBookingContractsCommandHandler>.Instance)
                .Handle(new SendBookingContractsCommand(), default);

        private IEmailService Emails()
        {
            var emails = new Mock<IEmailService>();
            emails.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>())).Returns((OutgoingEmail email, CancellationToken _) =>
            {
                lock (sent)
                {
                    sent.Add(email);
                }
                return Task.FromResult<string?>("email-1");
            });
            return emails.Object;
        }

        private static ITenantSettings<ResendSettings> Resend() => new FixedTenantSettings<ResendSettings>(new ResendSettings { ToEmailAddress = "owner@example.com" });

        private static StayBooking Stay(string email)
        {
            var checkIn = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(20);
            return new StayBooking
            {
                StayBookingId = Guid.NewGuid(), Reference = Guid.NewGuid().ToString("N")[..10], StayPropertyId = Guid.NewGuid(), PropertyName = "P", PropertySlug = "p", CheckIn = checkIn,
                CheckOut = checkIn.AddDays(3), Guests = 1, GuestName = "Ana Reyes", GuestEmail = email, Status = StayBookingStatuses.Confirmed, Source = StayBookingSources.Site, Currency = "usd",
            };
        }
    }
}
