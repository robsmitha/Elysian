using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Elysian.Tests.Studio
{
    /// <summary>
    /// The migration that puts past guests and customers in the people list, run on a real SQL Server with rows
    /// already in it, and the notes' table behind the database's own policy. Does nothing without ELYSIAN_TEST_SQL.
    /// </summary>
    public sealed class GuestsAndCustomersSqlTests : IDisposable
    {
        private static readonly ElysianTenantInfo A = new() { Id = "tenant-a", Identifier = "a", Name = "Lake", Platform = PlatformNames.Stays };
        private static readonly ElysianTenantInfo B = new() { Id = "tenant-b", Identifier = "b", Name = "Crumb", Platform = PlatformNames.Shop };

        private readonly SqlTestDatabase sql = new("GuestsTest");

        public void Dispose() => sql.Dispose();

        [Fact]
        public async Task Past_guests_and_customers_are_added_once_each_to_their_own_site()
        {
            if (!SqlTestDatabase.Available)
            {
                return;
            }

            var a = sql.Context(A);
            a.StayBookings.AddRange(
                Stay("Old Name", " ANA@example.com ", StayBookingStatuses.Confirmed, new string('5', 40)),
                Stay("Test", "test@example.com", StayBookingStatuses.Confirmed, test: true),
                Stay("Held", "held@example.com", StayBookingStatuses.Held),
                Stay("Lead", "lead@example.com", StayBookingStatuses.Confirmed),
                Stay("None", null, StayBookingStatuses.Confirmed));
            await a.SaveChangesAsync();
            a.StayBookings.Add(Stay("Ana Reyes", "ana@example.com", StayBookingStatuses.Confirmed));
            a.StudioContacts.AddRange(Contact("My own name for them", "lead@example.com"));
            await a.SaveChangesAsync();

            var b = sql.Context(B);
            b.ShopOrders.AddRange(Order(1, "Ana R", "ana@example.com", ShopOrderStatuses.Completed, ShopMethods.Pickup), Order(2, "Ben", "ben@example.com", ShopOrderStatuses.New, ShopMethods.Service),
                Order(3, "Unpaid", "unpaid@example.com", ShopOrderStatuses.Pending, ShopMethods.Pickup));
            await b.SaveChangesAsync();

            // Back to before it and forward again, as the live database will meet it; twice, to show it adds nothing more
            for (var run = 0; run < 2; run++)
            {
                using var migrator = sql.Context(new ElysianTenantInfo(), bypass: true);
                var migrations = migrator.Database.GetMigrations().ToList();
                var at = migrations.FindIndex(m => m.EndsWith("_AddGuestsAndCustomers", StringComparison.Ordinal));
                await migrator.GetService<IMigrator>().MigrateAsync(migrations[at - 1]);
                await migrator.Database.MigrateAsync();
            }

            var guests = await sql.Context(A).StudioContacts.OrderBy(c => c.Email).ToListAsync();
            Assert.Equal(["ana@example.com Ana Reyes stay client", "lead@example.com My own name for them manual client"], guests.Select(c => $"{c.Email} {c.Name} {c.Source} {c.Status}"));
            var customers = await sql.Context(B).StudioContacts.OrderBy(c => c.Email).ToListAsync();
            Assert.Equal(["ana@example.com order", "ben@example.com appointment"], customers.Select(c => $"{c.Email} {c.Source}"));
        }

        [Fact]
        public async Task One_sites_notes_are_hidden_from_another_by_the_database_itself()
        {
            if (!SqlTestDatabase.Available)
            {
                return;
            }

            foreach (var tenant in new[] { A, B })
            {
                var context = sql.Context(tenant);
                context.EmailNotes.Add(new EmailNote { EmailNoteId = Guid.NewGuid(), Email = NotedEmails.StayConfirmed, Text = "Hello" });
                await context.SaveChangesAsync();
            }

            Assert.Equal(1, sql.Scalar("SELECT COUNT(*) FROM [EmailNote]", "tenant-a"));
            Assert.Equal(0, sql.Scalar("SELECT COUNT(*) FROM [EmailNote]", null));

            // One general note for each email
            var second = sql.Context(A);
            second.EmailNotes.Add(new EmailNote { EmailNoteId = Guid.NewGuid(), Email = NotedEmails.StayConfirmed, Text = "Again" });
            await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync());
        }

        private static StudioContact Contact(string name, string email) => new()
        {
            ContactId = Guid.NewGuid(), Name = name, Email = email, Status = StudioContactStatuses.Lead, Source = "manual",
        };

        private static StayBooking Stay(string name, string? email, string status, string? phone = null, bool test = false) => new()
        {
            StayBookingId = Guid.NewGuid(), Reference = Guid.NewGuid().ToString("N")[..10], StayPropertyId = Guid.NewGuid(), PropertyName = "P", PropertySlug = "p", CheckIn = new(2026, 1, 1),
            CheckOut = new(2026, 1, 3), Guests = 1, GuestName = name, GuestEmail = email, GuestPhone = phone, Status = status, Source = StayBookingSources.Site, Currency = "usd", IsTest = test,
        };

        private static ShopOrder Order(int number, string name, string email, string status, string method) => new()
        {
            ShopOrderId = Guid.NewGuid(), Number = number, BusinessLocationId = Guid.NewGuid(), LocationName = "L", TimeZone = "UTC", Status = status, Method = method, CustomerName = name,
            CustomerEmail = email, Currency = "usd",
        };
    }
}
