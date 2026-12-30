using System.Net;
using Elysian.Application.Interfaces;

namespace Elysian.Application.Features.Payments
{
    /// <summary>
    /// How anything made through a site's test link says so, wherever it is read: an email's subject and its
    /// first line. One place, so no test email goes out looking real.
    /// </summary>
    public static class TestMarks
    {
        /// <summary>Starts the subject of every email about a test booking, stay or invoice</summary>
        public const string SubjectPrefix = "[Test] ";

        public const string BookingLine = "This is a test booking. No money was taken and nothing is booked.";
        public const string StayLine = "This is a test booking. No money was taken and no stay is booked.";
        public const string InvoiceLine = "This is a test invoice. Nothing is owed, and no money is taken.";
        public const string AgreementLine = "Test. This isn't an agreement.";
        public const string OrderLine = "This is a test order. No money was taken and nothing will be made or sent.";

        /// <summary>The email as it goes out for a test: marked in its subject, and saying so before anything else</summary>
        public static OutgoingEmail Mark(OutgoingEmail email, string line) => email with
        {
            Subject = email.Subject.StartsWith(SubjectPrefix, StringComparison.Ordinal) ? email.Subject : SubjectPrefix + email.Subject,
            HtmlBody = $"""<p style="font-family: Arial, sans-serif; font-size: 15px; line-height: 1.5; color: #222222; padding: 10px 14px; background: #fff4d6; border-radius: 4px;"><strong>{WebUtility.HtmlEncode(line)}</strong></p>"""
                + email.HtmlBody,
            TextBody = $"{line}\n\n{email.TextBody}",
        };
    }
}
