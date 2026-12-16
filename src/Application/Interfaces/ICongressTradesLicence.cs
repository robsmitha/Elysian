namespace Elysian.Application.Interfaces
{
    /// <summary>
    /// Whether this site may show members' trades: the trade data provider licenses its data to one person, so the
    /// investments module alone isn't enough (CongressTrades:Tenants). The assistant asks it before offering
    /// get_congress; the trade queries check the same thing themselves.
    /// </summary>
    public interface ICongressTradesLicence
    {
        bool IsLicensed { get; }
    }
}
