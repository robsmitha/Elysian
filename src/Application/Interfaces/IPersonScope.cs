using MediatR;

namespace Elysian.Application.Interfaces
{
    /// <summary>
    /// Runs work as one person, for a job that has nobody signed in: a market briefing reads a person's investments
    /// through the pages' own queries, so every check they make (membership, policy, module, licence) runs for that
    /// person every time (robsmitha.com docs/market-briefings-review.md, Part 6 §3). The briefing runner uses it, and the
    /// nightly market scan, which reads each person's holdings and watch list the same way.
    /// </summary>
    public interface IPersonScope
    {
        /// <param name="subject">The person's sign-in subject, read from their record: never from a message or a request</param>
        /// <param name="work">Sends the person's requests through the sender it is given, in a scope of its own</param>
        Task<T> RunAsync<T>(string subject, Func<ISender, CancellationToken, Task<T>> work, CancellationToken cancellationToken);
    }

    public static class PersonScopeClaims
    {
        /// <summary>Says a principal is a briefing run, for logs and tests</summary>
        public const string BriefingRun = "elysian:briefing-run";

        /// <summary>The principal's authentication type</summary>
        public const string AuthenticationType = "briefing-run";
    }
}
