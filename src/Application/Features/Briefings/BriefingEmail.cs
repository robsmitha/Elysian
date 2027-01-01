using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Interfaces;
using static Elysian.Application.Features.Briefings.BriefingText;

namespace Elysian.Application.Features.Briefings
{
    /// <summary>A rendered briefing email, saved on its row before the first try so a retry sends the same bytes</summary>
    public record RenderedBriefing(string Subject, string Preview, string Html, string Text, IReadOnlyDictionary<string, string> Headers);

    /// <summary>
    /// The email, from the saved content: one column, system fonts, no images, no remote content, no tracking, and a
    /// plain-text part with the same words. Every value is HTML-encoded. Links are the site's own pages, sec.gov's and
    /// the data provider's credit, all put there by code; nothing in a headline becomes a link.
    /// </summary>
    public static partial class BriefingEmail
    {
        /// <summary>The address a mail app's one-click "unsubscribe" posts to: it stops on a POST only</summary>
        public const string OneClickPath = "/api/briefings/stop/";

        /// <summary>The settings page, and the page a stop link opens</summary>
        public const string SettingsPath = "/markets/briefings";
        public const string StopPath = "/briefings/stop";
        public const string ScannersPath = "/markets/scanners";
        public static string StockPath(string symbol) => $"/markets/stocks/{Uri.EscapeDataString(symbol)}";

        public const string FredNotice = "This product uses the FRED® API but is not endorsed or certified by the Federal Reserve Bank of St. Louis.";
        public const string BargoCredit = "Data via Bargo: https://www.bargo.ai";
        public const string BargoUrl = "https://www.bargo.ai";
        public const string NotAdvice = "Moves and news are matched by date only. Nothing here says why a price moved. Facts, not advice.";

        /// <summary>When the assistant wrote the short text: said in every such email</summary>
        public const string WrittenLine = "The assistant wrote the short text from the facts code found, and code checked every number and date in it against them.";

        public static string PagePath(string publicId) => $"{SettingsPath}/{publicId}";

        public static RenderedBriefing Render(BriefingContent content, string publicId, string site, string stopToken, bool showAmounts)
        {
            site = site.TrimEnd('/');
            var page = $"{site}{PagePath(publicId)}";
            var settings = $"{site}{SettingsPath}";
            var stop = $"{site}{StopPath}#t.{stopToken}";
            var host = Uri.TryCreate(site, UriKind.Absolute, out var uri) ? uri.Host : site;
            var headers = new Dictionary<string, string>
            {
                // What puts an "unsubscribe" button in a mail app: one press, no visit (RFC 8058)
                ["List-Unsubscribe"] = $"<{site}{OneClickPath}{stopToken}>",
                ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click",
            };
            return new RenderedBriefing(content.Subject, content.Preview,
                Html(content, page, settings, stop, host, showAmounts),
                Text(content, page, settings, stop, host, showAmounts),
                headers);
        }

        // ---- Plain text

        private static string Text(BriefingContent content, string page, string settings, string stop, string host, bool showAmounts)
        {
            var today = content.Date;
            var text = new StringBuilder();
            text.AppendLine($"Market briefing, {Long(today)}");
            text.AppendLine(Covers(content));
            text.AppendLine();
            if (!string.IsNullOrWhiteSpace(content.Summary))
            {
                text.AppendLine(content.Summary);
                text.AppendLine();
            }
            text.AppendLine("Read the full briefing:");
            text.AppendLine(page);
            text.AppendLine();
            if (content.CongressCredit)
            {
                text.AppendLine($"This briefing includes Congress trade data. {BargoCredit}");
                text.AppendLine();
            }
            foreach (var note in content.Notes)
            {
                text.AppendLine(note);
            }
            if (content.Notes.Count > 0) text.AppendLine();

            if (content.NothingNewLine != null)
            {
                text.AppendLine(content.NothingNewLine);
                text.AppendLine();
            }

            foreach (var item in content.Items.Take(content.EmailCount))
            {
                text.AppendLine($"{item.Number}. {item.Heading}{(item.Relation == null ? "" : $" ({item.Relation})")}");
                foreach (var line in Told(item))
                {
                    text.AppendLine($"   {line}");
                }
                if (showAmounts && item.Then is { Shares: decimal shares, Worth: decimal worth })
                {
                    text.AppendLine($"   Your shares: {Count(shares)}, worth {Dollars(worth)}{PricesWhen(content)}.");
                }
                foreach (var headline in item.Headlines)
                {
                    text.AppendLine($"   Published the same day: \"{Unlinked(headline.Headline)}\" ({headline.Site}, {Time(TimeOnly.FromDateTime(MarketTime.ToNewYork(headline.At)))} ET)");
                }
                foreach (var source in Sources(item))
                {
                    text.AppendLine($"   {source}");
                }
                text.AppendLine($"   Open: {page}#item-{item.Number}");
                text.AppendLine();
            }
            var more = content.Items.Count - content.EmailCount;
            if (more > 0)
            {
                text.AppendLine($"{more} more on the page.");
                text.AppendLine();
            }
            if (content.Reasons is { } reasons)
            {
                text.AppendLine("Your reasons");
                foreach (var reason in reasons.Items)
                {
                    text.AppendLine($"  {reason.Text}");
                    text.AppendLine($"    What you wrote: {Site(page)}{StockPath(reason.Symbol)}");
                }
                text.AppendLine();
            }
            if (content.Signals is { } signals)
            {
                text.AppendLine("Scanner signals");
                foreach (var signal in signals.New) text.AppendLine($"  New: {signal.Text}");
                if (signals.MoreNew > 0) text.AppendLine($"  {signals.MoreNew} more new on the page.");
                foreach (var signal in signals.Closed) text.AppendLine($"  Closed: {signal.Text}");
                if (signals.MoreClosed > 0) text.AppendLine($"  {signals.MoreClosed} more closed on the page.");
                if (signals.Note != null) text.AppendLine($"  {signals.Note}");
                if (signals.Count > 0) text.AppendLine($"  {(signals.Count > 1 ? $"{BriefingSignals.Order} " : "")}{ScannerWords.Notice}");
                text.AppendLine($"  Open your scanners: {Site(page)}{ScannersPath}");
                text.AppendLine();
            }
            if (content.TopicUpdates.Count > 0)
            {
                text.AppendLine("Your topics");
                foreach (var topic in content.TopicUpdates)
                {
                    text.AppendLine($"  {topic.Title} · {TopicCount(topic.NewCount)}");
                    foreach (var line in topic.Lines) text.AppendLine($"    {line}");
                    if (topic.More > 0) text.AppendLine($"    {topic.More} more in the update.");
                    text.AppendLine($"    Read the update: {Site(page)}{PagePath(topic.Id)}");
                }
                if (content.TopicUpdates.Any(t => t.WebUsed)) text.AppendLine($"  {WebLine}");
                text.AppendLine();
            }
            if (content.LastWeek.Count > 0)
            {
                text.AppendLine("Last week");
                text.AppendLine($"  {content.LastWeek[0]}");
                foreach (var line in content.LastWeek.Skip(1)) text.AppendLine($"  {line}");
                text.AppendLine("  Closes: Massive.");
                text.AppendLine();
            }
            if (content.Coming.Count > 0)
            {
                text.AppendLine(content.ComingTitle);
                foreach (var c in content.Coming)
                {
                    text.AppendLine($"  {ComingDay(c.Date, today),-12}{c.Text}");
                }
                text.AppendLine();
            }
            if (content.NotChecked.Count > 0)
            {
                text.AppendLine($"Not checked: {And(content.NotChecked)}. Everything else is current.");
                text.AppendLine();
            }
            if (content.WrittenBy == BriefingWriters.Assistant) text.AppendLine(WrittenLine);
            text.AppendLine(NotAdvice);
            if (content.Sources.Count > 0) text.AppendLine($"Sources: {And(content.Sources)}.");
            if (content.FredNotice) text.AppendLine(FredNotice);
            text.AppendLine();
            text.AppendLine($"You get this weekday briefing from {host} at your sign-in address.");
            text.AppendLine($"Settings: {settings}");
            text.AppendLine($"Stop these emails: {stop}");
            return text.ToString();
        }

        // ---- HTML: the same words

        private const string Font = "font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, Helvetica, Arial, sans-serif;";
        private const string Body = Font + " font-size: 16px; line-height: 1.5; color: #1f1f1f;";
        private const string Small = Font + " font-size: 13px; line-height: 1.5; color: #555555;";
        private const string Link = "color: #1f1f1f; text-decoration: underline;";
        private const string TapLink = "display: inline-block; padding: 12px 0; color: #1f1f1f; text-decoration: underline;";

        private static string Html(BriefingContent content, string page, string settings, string stop, string host, bool showAmounts)
        {
            static string E(string value) => WebUtility.HtmlEncode(value);
            var today = content.Date;
            var html = new StringBuilder();
            // The preview a mail app shows beside the subject, kept out of sight in the email itself
            html.Append($"""<div style="display: none; max-height: 0; overflow: hidden; opacity: 0;">{E(content.Preview)}</div>""");
            html.Append($"""<div style="{Body} max-width: 600px; margin: 0 auto; padding: 8px 4px;">""");
            html.Append($"""<h1 style="{Font} font-size: 22px; line-height: 1.3; margin: 0 0 4px;">Market briefing</h1>""");
            html.Append($"""<p style="{Small} margin: 0 0 12px;">{E(Long(today))}. {E(Covers(content))}</p>""");
            if (!string.IsNullOrWhiteSpace(content.Summary))
            {
                html.Append($"""<p style="margin: 0 0 16px;">{E(content.Summary)}</p>""");
            }
            html.Append($"""<p style="margin: 0 0 16px;"><a href="{E(page)}" style="display: inline-block; padding: 12px 20px; border: 1px solid #1f1f1f; border-radius: 6px; color: #1f1f1f; text-decoration: none; font-weight: 600;">Read the full briefing</a></p>""");
            if (content.CongressCredit)
            {
                html.Append($"""<p style="{Small} margin: 0 0 12px;">This briefing includes Congress trade data. <a href="{BargoUrl}" style="{Link}">Data via Bargo</a></p>""");
            }
            foreach (var note in content.Notes)
            {
                html.Append($"""<p style="margin: 0 0 12px;">{E(note)}</p>""");
            }
            if (content.NothingNewLine != null)
            {
                html.Append($"""<p style="margin: 0 0 16px;">{E(content.NothingNewLine)}</p>""");
            }
            foreach (var item in content.Items.Take(content.EmailCount))
            {
                html.Append("""<div style="margin: 0 0 20px;">""");
                html.Append($"""<p style="margin: 0 0 4px;"><strong>{item.Number}. {E(item.Heading)}</strong>{(item.Relation == null ? "" : $" <span style=\"color: #555555;\">({E(item.Relation)})</span>")}</p>""");
                foreach (var line in Told(item))
                {
                    html.Append($"""<p style="margin: 0 0 4px;">{E(line)}</p>""");
                }
                if (showAmounts && item.Then is { Shares: decimal shares, Worth: decimal worth })
                {
                    html.Append($"""<p style="margin: 0 0 4px;">Your shares: {E(Count(shares))}, worth {E(Dollars(worth))}{E(PricesWhen(content))}.</p>""");
                }
                foreach (var headline in item.Headlines)
                {
                    html.Append($"""<p style="{Small} margin: 0 0 4px;">Published the same day: “{E(Unlinked(headline.Headline))}” ({E(headline.Site)}, {E(Time(TimeOnly.FromDateTime(MarketTime.ToNewYork(headline.At))))} ET)</p>""");
                }
                foreach (var source in Sources(item))
                {
                    html.Append($"""<p style="{Small} margin: 0;">{E(source)}</p>""");
                }
                html.Append($"""<a href="{E($"{page}#item-{item.Number}")}" style="{TapLink}">Open</a>""");
                html.Append("</div>");
            }
            var more = content.Items.Count - content.EmailCount;
            if (more > 0)
            {
                html.Append($"""<p style="margin: 0 0 20px;"><a href="{E(page)}" style="{Link}">{more} more on the page</a></p>""");
            }
            if (content.Reasons is { } reasons)
            {
                html.Append($"""<h2 style="{Font} font-size: 17px; margin: 0 0 6px;">Your reasons</h2>""");
                foreach (var reason in reasons.Items)
                {
                    html.Append($"""<p style="margin: 0 0 4px;">{E(reason.Text)} <a href="{E($"{Site(page)}{StockPath(reason.Symbol)}")}" style="{TapLink}">See what you wrote</a></p>""");
                }
                html.Append("""<div style="height: 12px;"></div>""");
            }
            if (content.Signals is { } signals)
            {
                html.Append($"""<h2 style="{Font} font-size: 17px; margin: 0 0 6px;">Scanner signals</h2>""");
                foreach (var signal in signals.New) html.Append($"""<p style="margin: 0 0 4px;"><strong>New:</strong> {E(signal.Text)}</p>""");
                if (signals.MoreNew > 0) html.Append($"""<p style="{Small} margin: 0 0 4px;">{signals.MoreNew} more new on the page.</p>""");
                foreach (var signal in signals.Closed) html.Append($"""<p style="margin: 0 0 4px;"><strong>Closed:</strong> {E(signal.Text)}</p>""");
                if (signals.MoreClosed > 0) html.Append($"""<p style="{Small} margin: 0 0 4px;">{signals.MoreClosed} more closed on the page.</p>""");
                if (signals.Note != null) html.Append($"""<p style="margin: 0 0 4px;">{E(signals.Note)}</p>""");
                if (signals.Count > 0) html.Append($"""<p style="{Small} margin: 0;">{(signals.Count > 1 ? $"{E(BriefingSignals.Order)} " : "")}{E(ScannerWords.Notice)}</p>""");
                html.Append($"""<p style="margin: 0 0 16px;"><a href="{E($"{Site(page)}{ScannersPath}")}" style="{TapLink}">Open your scanners</a></p>""");
            }
            if (content.TopicUpdates.Count > 0)
            {
                html.Append($"""<h2 style="{Font} font-size: 17px; margin: 0 0 6px;">Your topics</h2>""");
                foreach (var topic in content.TopicUpdates)
                {
                    html.Append("""<div style="margin: 0 0 16px;">""");
                    html.Append($"""<p style="margin: 0 0 4px;"><strong>{E(topic.Title)}</strong> <span style="color: #555555;">· {E(TopicCount(topic.NewCount))}</span></p>""");
                    foreach (var line in topic.Lines) html.Append($"""<p style="margin: 0 0 4px;">{E(line)}</p>""");
                    if (topic.More > 0) html.Append($"""<p style="{Small} margin: 0;">{topic.More} more in the update.</p>""");
                    html.Append($"""<a href="{E($"{Site(page)}{PagePath(topic.Id)}")}" style="{TapLink}">Read the update</a>""");
                    html.Append("</div>");
                }
                if (content.TopicUpdates.Any(t => t.WebUsed)) html.Append($"""<p style="{Small} margin: 0 0 20px;">{E(WebLine)}</p>""");
            }
            if (content.LastWeek.Count > 0)
            {
                html.Append($"""<h2 style="{Font} font-size: 17px; margin: 0 0 6px;">Last week</h2><p style="margin: 0 0 4px;">{E(content.LastWeek[0])}</p>""");
                html.Append("""<ul style="margin: 0 0 4px; padding-left: 20px;">""");
                foreach (var line in content.LastWeek.Skip(1)) html.Append($"<li>{E(line)}</li>");
                html.Append($"""</ul><p style="{Small} margin: 0 0 20px;">Closes: Massive.</p>""");
            }
            if (content.Coming.Count > 0)
            {
                html.Append($"""<h2 style="{Font} font-size: 17px; margin: 0 0 6px;">{E(content.ComingTitle)}</h2><table role="presentation" style="border-collapse: collapse; margin: 0 0 20px;">""");
                foreach (var c in content.Coming)
                {
                    html.Append($"""<tr><td style="padding: 2px 16px 2px 0; white-space: nowrap; vertical-align: top;">{E(ComingDay(c.Date, today))}</td><td style="padding: 2px 0;">{E(c.Text)}</td></tr>""");
                }
                html.Append("</table>");
            }
            if (content.NotChecked.Count > 0)
            {
                html.Append($"""<p style="margin: 0 0 20px;">Not checked: {E(And(content.NotChecked))}. Everything else is current.</p>""");
            }
            html.Append($"""<hr style="border: 0; border-top: 1px solid #cccccc; margin: 24px 0 12px;">""");
            html.Append($"""<p style="{Small} margin: 0 0 8px;">{(content.WrittenBy == BriefingWriters.Assistant ? $"{E(WrittenLine)} " : "")}{E(NotAdvice)}{(content.Sources.Count > 0 ? $" Sources: {E(And(content.Sources))}." : "")}{(content.FredNotice ? $" {E(FredNotice)}" : "")}</p>""");
            html.Append($"""<p style="{Small} margin: 0;">You get this weekday briefing from {E(host)} at your sign-in address.<br><a href="{E(settings)}" style="{TapLink} color: #555555;">Settings</a> &nbsp;·&nbsp; <a href="{E(stop)}" style="{TapLink} color: #555555;">Stop these emails</a></p>""");
            html.Append("</div>");
            return html.ToString();
        }

        // ---- An alert (Phase 4): written by code only, about stocks the person holds

        /// <summary>Where an alert's settings are on the settings page</summary>
        public const string AlertsAnchor = "#alerts";

        public const string AlertNotAdvice = "Facts, not advice.";

        /// <summary>"2 things in Northwind Bank, NWBK" or "3 things in 2 stocks you hold"</summary>
        public static string AlertTitle(BriefingContent content)
        {
            var lines = content.Items.Sum(i => i.Lines.Count);
            if (content.Items.Count != 1) return $"{lines} things in {content.Items.Count} stocks you hold";
            var item = content.Items[0];
            var what = lines == 1 ? item.Lines[0].Kind switch
            {
                BriefingEventKinds.Filing => "a serious filing",
                BriefingEventKinds.IntradayMove => "a move of 8% or more",
                BriefingEventKinds.InsidersSeveral => "several insiders buying",
                _ => "news",
            } : $"{lines} things";
            return $"{what} in {item.Heading}";
        }

        public static RenderedBriefing RenderAlert(BriefingContent content, string publicId, string site, string stopToken, bool showAmounts)
        {
            site = site.TrimEnd('/');
            var page = $"{site}{PagePath(publicId)}";
            var settings = $"{site}{SettingsPath}{AlertsAnchor}";
            var stop = $"{site}{StopPath}#t.{stopToken}";
            var host = Uri.TryCreate(site, UriKind.Absolute, out var uri) ? uri.Host : site;
            var headers = new Dictionary<string, string>
            {
                ["List-Unsubscribe"] = $"<{site}{OneClickPath}{stopToken}>",
                ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click",
            };
            var when = $"{Long(content.Date)}, {Time(TimeOnly.FromDateTime(MarketTime.ToNewYork(content.BuiltAt)))} ET";
            var title = $"Alert: {AlertTitle(content)}";

            var text = new StringBuilder();
            text.AppendLine(title);
            text.AppendLine(when);
            text.AppendLine();
            text.AppendLine("Read the full alert:");
            text.AppendLine(page);
            text.AppendLine();
            foreach (var item in content.Items)
            {
                text.AppendLine($"{item.Number}. {item.Heading}{(item.Relation == null ? "" : $" ({item.Relation})")}");
                foreach (var line in Sentences(item)) text.AppendLine($"   {line}");
                if (showAmounts && item.Then is { Shares: decimal shares, Worth: decimal worth })
                {
                    text.AppendLine($"   Your shares: {Count(shares)}, worth {Dollars(worth)} at the last price.");
                }
                foreach (var source in Sources(item)) text.AppendLine($"   {source}");
                text.AppendLine($"   Open: {page}#item-{item.Number}");
                text.AppendLine();
            }
            foreach (var note in content.Notes) text.AppendLine(note);
            if (content.PricesLine != null) text.AppendLine(content.PricesLine);
            if (content.Notes.Count > 0 || content.PricesLine != null) text.AppendLine();
            if (content.Why != null)
            {
                text.AppendLine(content.Why);
                text.AppendLine();
            }
            text.AppendLine($"{AlertNotAdvice} Sources: {And(content.Sources)}.");
            text.AppendLine();
            text.AppendLine($"You get these alerts from {host} at your sign-in address.");
            text.AppendLine($"Alert settings: {settings}");
            text.AppendLine($"Stop alerts: {stop}");

            static string E(string value) => WebUtility.HtmlEncode(value);
            var html = new StringBuilder();
            html.Append($"""<div style="display: none; max-height: 0; overflow: hidden; opacity: 0;">{E(content.Preview)}</div>""");
            html.Append($"""<div style="{Body} max-width: 600px; margin: 0 auto; padding: 8px 4px;">""");
            html.Append($"""<h1 style="{Font} font-size: 22px; line-height: 1.3; margin: 0 0 4px;">{E(title)}</h1>""");
            html.Append($"""<p style="{Small} margin: 0 0 12px;">{E(when)}</p>""");
            html.Append($"""<p style="margin: 0 0 16px;"><a href="{E(page)}" style="display: inline-block; padding: 12px 20px; border: 1px solid #1f1f1f; border-radius: 6px; color: #1f1f1f; text-decoration: none; font-weight: 600;">Read the full alert</a></p>""");
            foreach (var item in content.Items)
            {
                html.Append("""<div style="margin: 0 0 20px;">""");
                html.Append($"""<p style="margin: 0 0 4px;"><strong>{item.Number}. {E(item.Heading)}</strong>{(item.Relation == null ? "" : $" <span style=\"color: #555555;\">({E(item.Relation)})</span>")}</p>""");
                foreach (var line in Sentences(item)) html.Append($"""<p style="margin: 0 0 4px;">{E(line)}</p>""");
                if (showAmounts && item.Then is { Shares: decimal shares, Worth: decimal worth })
                {
                    html.Append($"""<p style="margin: 0 0 4px;">Your shares: {E(Count(shares))}, worth {E(Dollars(worth))} at the last price.</p>""");
                }
                foreach (var source in Sources(item)) html.Append($"""<p style="{Small} margin: 0;">{E(source)}</p>""");
                html.Append($"""<a href="{E($"{page}#item-{item.Number}")}" style="{TapLink}">Open</a>""");
                html.Append("</div>");
            }
            foreach (var note in content.Notes) html.Append($"""<p style="margin: 0 0 12px;">{E(note)}</p>""");
            if (content.PricesLine != null) html.Append($"""<p style="{Small} margin: 0 0 12px;">{E(content.PricesLine)}</p>""");
            if (content.Why != null) html.Append($"""<p style="margin: 0 0 16px;">{E(content.Why)}</p>""");
            html.Append($"""<hr style="border: 0; border-top: 1px solid #cccccc; margin: 24px 0 12px;">""");
            html.Append($"""<p style="{Small} margin: 0 0 8px;">{E(AlertNotAdvice)} Sources: {E(And(content.Sources))}.</p>""");
            html.Append($"""<p style="{Small} margin: 0;">You get these alerts from {E(host)} at your sign-in address.<br><a href="{E(settings)}" style="{TapLink} color: #555555;">Alert settings</a> &nbsp;·&nbsp; <a href="{E(stop)}" style="{TapLink} color: #555555;">Stop alerts</a></p>""");
            html.Append("</div>");
            return new RenderedBriefing(content.Subject, content.Preview, html.ToString(), text.ToString(), headers);
        }

        // ---- A topic's own email (Phase 5): its update, the story so far and what to watch for

        /// <summary>Where topics are on the settings page</summary>
        public const string TopicsAnchor = "#topics";

        /// <summary>Said whenever an update used the web</summary>
        public const string WebLine = "Web pages say what they said when the search found them. They aren't checked the way filings are.";

        public static string TopicCount(int newCount) => newCount == 0 ? "nothing new" : $"{newCount} new";

        /// <summary>The site's address from a page's: everything before "/markets/briefings/…"</summary>
        private static string Site(string page) => page[..page.IndexOf(SettingsPath, StringComparison.Ordinal)];

        public static RenderedBriefing RenderTopic(BriefingContent content, string publicId, string site, string stopToken)
        {
            var run = content.Topic ?? throw new InvalidOperationException("Not a topic's run.");
            site = site.TrimEnd('/');
            var page = $"{site}{PagePath(publicId)}";
            var settings = $"{site}{SettingsPath}{TopicsAnchor}";
            var stop = $"{site}{StopPath}#t.{stopToken}";
            var host = Uri.TryCreate(site, UriKind.Absolute, out var uri) ? uri.Host : site;
            var headers = new Dictionary<string, string>
            {
                ["List-Unsubscribe"] = $"<{site}{OneClickPath}{stopToken}>",
                ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click",
            };
            var title = $"Topic update: {run.Title}";
            var when = $"{Long(content.Date)}. {run.Covers}";
            var written = content.WrittenBy == BriefingWriters.Assistant
                ? "The assistant wrote this update from what code found, and code checked every number, date and quote in it against the sources."
                : "Code wrote this update from what it found.";

            var text = new StringBuilder();
            text.AppendLine(title);
            text.AppendLine(when);
            text.AppendLine();
            text.AppendLine("Read the full update:");
            text.AppendLine(page);
            text.AppendLine();
            text.AppendLine(run.Why);
            text.AppendLine(run.LookedAt);
            text.AppendLine();
            foreach (var item in run.Items)
            {
                text.AppendLine($"{item.Number}. {TopicMarks.Word(item.Mark)}: {item.Text}");
                if (item.Quote != null) text.AppendLine($"   “{item.Quote}”");
                text.AppendLine($"   {item.Source}");
                text.AppendLine($"   Open: {page}#item-{item.Number}");
                text.AppendLine();
            }
            if (run.Story != null)
            {
                text.AppendLine(run.StorySince is DateOnly since ? $"The story so far (since {Short(since, content.Date)})" : "The story so far");
                text.AppendLine(run.Story);
                text.AppendLine();
            }
            if (run.Threads.Count > 0)
            {
                text.AppendLine("Open threads");
                foreach (var thread in run.Threads) text.AppendLine($"  {Short(thread.Date, content.Date),-8}{thread.Text}");
                text.AppendLine();
            }
            if (content.NotChecked.Count > 0)
            {
                foreach (var line in content.NotChecked) text.AppendLine(line);
                text.AppendLine();
            }
            if (run.PauseLine != null)
            {
                text.AppendLine(run.PauseLine);
                text.AppendLine();
            }
            if (run.WebUsed) text.AppendLine(WebLine);
            text.AppendLine($"{written} {AlertNotAdvice}{(content.Sources.Count > 0 ? $" Sources: {And(content.Sources)}." : "")}");
            if (content.FredNotice) text.AppendLine(FredNotice);
            text.AppendLine();
            text.AppendLine($"You get this topic's updates from {host} at your sign-in address, because you asked for them in their own email.");
            text.AppendLine($"Topic settings: {settings}");
            text.AppendLine($"Stop topic emails (updates come in your digest instead): {stop}");

            static string E(string value) => WebUtility.HtmlEncode(value);
            var html = new StringBuilder();
            html.Append($"""<div style="display: none; max-height: 0; overflow: hidden; opacity: 0;">{E(content.Preview)}</div>""");
            html.Append($"""<div style="{Body} max-width: 600px; margin: 0 auto; padding: 8px 4px;">""");
            html.Append($"""<h1 style="{Font} font-size: 22px; line-height: 1.3; margin: 0 0 4px;">{E(title)}</h1>""");
            html.Append($"""<p style="{Small} margin: 0 0 12px;">{E(when)}</p>""");
            html.Append($"""<p style="margin: 0 0 16px;"><a href="{E(page)}" style="display: inline-block; padding: 12px 20px; border: 1px solid #1f1f1f; border-radius: 6px; color: #1f1f1f; text-decoration: none; font-weight: 600;">Read the full update</a></p>""");
            html.Append($"""<p style="{Small} margin: 0 0 4px;">{E(run.Why)}</p>""");
            html.Append($"""<p style="{Small} margin: 0 0 16px;">{E(run.LookedAt)}</p>""");
            foreach (var item in run.Items)
            {
                html.Append("""<div style="margin: 0 0 20px;">""");
                html.Append($"""<p style="margin: 0 0 4px;"><strong>{item.Number}. {E(TopicMarks.Word(item.Mark))}:</strong> {E(item.Text)}</p>""");
                if (item.Quote != null) html.Append($"""<p style="margin: 0 0 4px; padding-left: 12px; border-left: 3px solid #cccccc;">{E(item.Quote)}</p>""");
                html.Append($"""<p style="{Small} margin: 0;">{E(item.Source)}</p>""");
                html.Append($"""<a href="{E($"{page}#item-{item.Number}")}" style="{TapLink}">Open</a>""");
                html.Append("</div>");
            }
            if (run.Story != null)
            {
                html.Append($"""<h2 style="{Font} font-size: 17px; margin: 0 0 6px;">The story so far</h2>""");
                if (run.StorySince is DateOnly since) html.Append($"""<p style="{Small} margin: 0 0 4px;">Since {E(Short(since, content.Date))}</p>""");
                html.Append($"""<p style="margin: 0 0 20px;">{E(run.Story)}</p>""");
            }
            if (run.Threads.Count > 0)
            {
                html.Append($"""<h2 style="{Font} font-size: 17px; margin: 0 0 6px;">Open threads</h2><table role="presentation" style="border-collapse: collapse; margin: 0 0 20px;">""");
                foreach (var thread in run.Threads)
                {
                    html.Append($"""<tr><td style="padding: 2px 16px 2px 0; white-space: nowrap; vertical-align: top;">{E(Short(thread.Date, content.Date))}</td><td style="padding: 2px 0;">{E(thread.Text)}</td></tr>""");
                }
                html.Append("</table>");
            }
            foreach (var line in content.NotChecked) html.Append($"""<p style="margin: 0 0 12px;">{E(line)}</p>""");
            if (run.PauseLine != null) html.Append($"""<p style="margin: 0 0 16px;">{E(run.PauseLine)}</p>""");
            html.Append($"""<hr style="border: 0; border-top: 1px solid #cccccc; margin: 24px 0 12px;">""");
            html.Append($"""<p style="{Small} margin: 0 0 8px;">{(run.WebUsed ? $"{E(WebLine)} " : "")}{E(written)} {E(AlertNotAdvice)}{(content.Sources.Count > 0 ? $" Sources: {E(And(content.Sources))}." : "")}{(content.FredNotice ? $" {E(FredNotice)}" : "")}</p>""");
            html.Append($"""<p style="{Small} margin: 0;">You get this topic's updates from {E(host)} at your sign-in address, because you asked for them in their own email.<br><a href="{E(settings)}" style="{TapLink} color: #555555;">Topic settings</a> &nbsp;·&nbsp; <a href="{E(stop)}" style="{TapLink} color: #555555;">Stop topic emails</a></p>""");
            html.Append("</div>");
            return new RenderedBriefing(content.Subject, content.Preview, html.ToString(), text.ToString(), headers);
        }

        // ---- Shared

        /// <summary>An item's sentences: a second line of the same day reads "Also Monday: …", never "after" or "because"</summary>
        public static List<string> Sentences(BriefingItemModel item)
        {
            var sentences = new List<string>();
            BriefingLineModel? previous = null;
            foreach (var line in item.Lines)
            {
                var mark = line.Mark == null ? "" : $"{line.Mark}: ";
                var joined = previous != null && line.Mark == null && line.Also != null && !line.Reminder && !previous.Reminder && previous.Date == line.Date;
                sentences.Add(joined ? $"Also {Weekday(line.Date)}: {line.Also}." : mark + (line.Mark == null ? line.Text : Lower(line.Text)));
                previous = line;
            }
            return sentences;
        }

        /// <summary>The item as the email tells it: the assistant's checked text when it wrote one, else code's sentences</summary>
        public static List<string> Told(BriefingItemModel item) => string.IsNullOrWhiteSpace(item.Written) ? Sentences(item) : [item.Written];

        /// <summary>Each source once, in the lines' order</summary>
        public static List<string> Sources(BriefingItemModel item) => [.. item.Lines.Select(l => l.Source).Distinct()];

        public static string Covers(BriefingContent content)
        {
            var from = MarketTime.ToNewYork(content.CoversFrom);
            var to = MarketTime.ToNewYork(content.CoversTo);
            static string At(DateTime t) => t.ToString("ddd h:mm tt", System.Globalization.CultureInfo.GetCultureInfo("en-US"));
            return $"Covers {At(from)} to {At(to)} ET.{(content.PricesLine == null ? "" : $" {content.PricesLine}")}";
        }

        private static string PricesWhen(BriefingContent content) =>
            content.PricesFrom is DateOnly day ? $" at {(day == content.Date ? "today" : Weekday(day))}'s close" : "";

        private static string ComingDay(DateOnly date, DateOnly today) => date == today ? "Today" : date.ToString("ddd MMM d", System.Globalization.CultureInfo.GetCultureInfo("en-US"));

        /// <summary>A headline is someone else's words: nothing in it becomes a link</summary>
        public static string Unlinked(string headline) => LinkLike().Replace(headline, "[link]");

        [GeneratedRegex(@"(?i)\b(?:https?://|www\.)\S+")]
        private static partial Regex LinkLike();

        /// <summary>The email for a person, ready to send: to their confirmed sign-in address, from the site's sender, with the briefing's id as its key</summary>
        public static OutgoingEmail Outgoing(string to, string from, string idempotencyKey, string subject, string html, string text,
            IReadOnlyDictionary<string, string> headers) =>
            new(to, subject, html, text, From: from) { Headers = headers, IdempotencyKey = idempotencyKey };
    }
}
