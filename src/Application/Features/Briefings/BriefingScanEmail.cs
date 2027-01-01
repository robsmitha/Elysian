using System.Net;
using System.Text;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Scanners;

namespace Elysian.Application.Features.Briefings
{
    public static partial class BriefingEmail
    {
        /// <summary>Where the scanner email's switch is on the settings page</summary>
        public const string ScansAnchor = "#scanner-email";

        public static string SignalPath(int signalId) => $"{ScannersPath}/signals/{signalId}";

        private const string Blue = "#0b5cad";
        private const string Orange = "#a84a06";
        private const string Muted = "#555555";

        private static string Color(string tone) => tone switch { ScanTones.Wrong => Orange, ScanTones.Target => Blue, _ => "#1f1f1f" };

        /// <summary>
        /// The scanner briefing's email, as the approved example: tables rather than flexbox, which some mail apps drop,
        /// and each colour beside the word that says the same.
        /// </summary>
        public static RenderedBriefing RenderScan(BriefingContent content, string site, string stopToken)
        {
            var scan = content.Scan ?? throw new InvalidOperationException("Not a scanner briefing.");
            site = site.TrimEnd('/');
            var open = $"{site}{ScannersPath}";
            var settings = $"{site}{SettingsPath}{ScansAnchor}";
            var stop = $"{site}{StopPath}#t.{stopToken}";
            var host = Uri.TryCreate(site, UriKind.Absolute, out var uri) ? uri.Host : site;
            var headers = new Dictionary<string, string>
            {
                ["List-Unsubscribe"] = $"<{site}{OneClickPath}{stopToken}>",
                ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click",
            };
            return new RenderedBriefing(content.Subject, content.Preview, ScanHtml(content, scan, site, open, settings, stop, host),
                ScanText(scan, site, open, settings, stop, host), headers);
        }

        private static string ScanText(ScanBriefingModel scan, string site, string open, string settings, string stop, string host)
        {
            var text = new StringBuilder();
            text.AppendLine("Scanner briefing");
            text.AppendLine(scan.When);
            text.AppendLine();
            if (scan.Quiet != null)
            {
                text.AppendLine(scan.Quiet);
                text.AppendLine();
            }
            if (scan.Look.Count > 0)
            {
                text.AppendLine(scan.LookTitle);
                foreach (var (look, i) in scan.Look.Select((l, i) => (l, i + 1)))
                {
                    text.AppendLine($"  {i}. {look.Lead} {look.Detail}");
                    if (look.NoteSymbol != null) text.AppendLine($"     Why you own it: {site}{StockPath(look.NoteSymbol)}");
                }
                text.AppendLine();
            }
            text.AppendLine($"{scan.OpenLabel}: {open}");
            text.AppendLine();
            if (scan.New.Count > 0)
            {
                text.AppendLine(scan.NewTitle);
                if (scan.New.Count > 1) text.AppendLine(BriefingScans.Order);
                text.AppendLine();
                foreach (var s in scan.New)
                {
                    text.AppendLine($"{Heading(s)}{(s.Held ? " - you hold it" : "")}");
                    text.AppendLine($"  {s.About}");
                    text.AppendLine($"  {s.Found}");
                    foreach (var level in s.Levels) text.AppendLine($"  {level.Label}: {level.Price}, {level.Note}");
                    foreach (var row in s.Rows) text.AppendLine($"  {row.Label}: {row.Text}");
                    text.AppendLine($"  Chart and details: {site}{SignalPath(s.SignalId)}");
                    text.AppendLine();
                }
                if (scan.MoreNew > 0) text.AppendLine($"{scan.MoreNew} more new on the scanners page.").AppendLine();
            }
            if (scan.Open.Count > 0)
            {
                text.AppendLine($"{scan.OpenTitle}{(scan.Open.Count > 1 ? $" ({BriefingText.Lower(BriefingScans.OpenOrder)})" : "")}");
                foreach (var s in scan.Open) text.AppendLine($"  {s.Symbol}, {s.Scanner.TrimEnd('.')}: {s.Change}{(s.Prices == null ? "" : $" ({s.Prices})")}. {s.Stand}. {s.Detail}");
                if (scan.MoreOpen > 0) text.AppendLine($"  {scan.MoreOpen} more on the scanners page.");
                text.AppendLine();
            }
            if (scan.Closed.Count > 0)
            {
                text.AppendLine(scan.ClosedTitle);
                foreach (var s in scan.Closed) text.AppendLine($"  {s.Symbol}, {s.Scanner.TrimEnd('.')}: {s.Result}{(s.Market == null ? "" : $" ({s.Market})")}. {s.What}.");
                if (scan.MoreClosed > 0) text.AppendLine($"  {scan.MoreClosed} more on the scanners page.");
                text.AppendLine();
            }
            if (scan.Market != null) text.AppendLine($"The market: {scan.Market}").AppendLine();
            text.AppendLine(scan.Checked);
            text.AppendLine(BriefingScans.Notice);
            text.AppendLine();
            text.AppendLine($"You get this from {host} on market days, at your sign-in address.");
            text.AppendLine($"Settings: {settings}");
            text.AppendLine($"Stop these emails: {stop}");
            return text.ToString();
        }

        private static string Heading(ScanNewModel s) => string.IsNullOrWhiteSpace(s.Name) ? s.Symbol : $"{s.Name} ({s.Symbol})";

        private static string ScanHtml(BriefingContent content, ScanBriefingModel scan, string site, string open, string settings, string stop, string host)
        {
            static string E(string value) => WebUtility.HtmlEncode(value);
            const string note = Font + " font-size: 14px; line-height: 1.45; color: " + Muted + ";";
            const string foot = Font + " font-size: 14px; line-height: 1.45; color: " + Muted + "; margin: 0 0 8px;";
            const string table = """role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" """;
            var html = new StringBuilder();
            var button = $"""<p style="margin: 0 0 24px;"><a href="{E(open)}" style="display: inline-block; padding: 12px 20px; border-radius: 6px; background-color: {Blue}; color: #ffffff; text-decoration: none; font-weight: 600;">{E(scan.OpenLabel)}</a></p>""";
            string Title(string title, string? under) => $"""<div style="border-top: 2px solid #1f1f1f; padding-top: 12px; margin: 0 0 16px;"><h2 style="{Font} font-size: 20px; line-height: 1.3; margin: 0;">{E(title)}</h2>{(under == null ? "" : $"""<p style="{note} margin: 2px 0 0;">{E(under)}</p>""")}</div>""";
            string Head(string title, int width) => $"""<th scope="col" align="left" width="{width}%" style="{Font} font-size: 13px; color: {Muted}; font-weight: 600; padding: 6px 6px 6px 0; border-bottom: 1px solid #d4d7db;">{E(title)}</th>""";
            string Cell(string strong, string? under, string color = "#1f1f1f", bool bold = false, string? href = null)
            {
                var first = href == null ? E(strong) : $"""<a href="{E(href)}" style="color: {Blue};">{E(strong)}</a>""";
                return $"""<td valign="top" style="{Font} font-size: 15px; line-height: 1.4; color: {color}; padding: 10px 6px 10px 0; border-bottom: 1px solid #d4d7db;">{(bold ? $"<strong>{first}</strong>" : first)}{(under == null ? "" : $"""<div style="font-size: 13px; color: {Muted};">{E(under)}</div>""")}</td>""";
            }
            string Table(string heads, IEnumerable<string> rows, int more) =>
                $"""<table width="100%" cellpadding="0" cellspacing="0" border="0" style="table-layout: fixed; margin: 0 0 {(more > 0 ? 8 : 24)}px;"><thead><tr>{heads}</tr></thead><tbody>{string.Concat(rows.Select(r => $"<tr>{r}</tr>"))}</tbody></table>"""
                + (more > 0 ? $"""<p style="{note} margin: 0 0 24px;">{more} more on the <a href="{E(open)}" style="color: {Blue};">scanners page</a>.</p>""" : "");

            html.Append($"""<div style="display: none; max-height: 0; overflow: hidden; opacity: 0;">{E(content.Preview)}</div>""");
            html.Append($"""<div style="{Body} max-width: 600px; margin: 0 auto; padding: 8px 4px;">""");
            html.Append($"""<h1 style="{Font} font-size: 26px; line-height: 1.2; margin: 0;">Scanner briefing</h1><p style="{note} margin: 0 0 20px;">{E(scan.When)}</p>""");
            if (scan.Quiet != null) html.Append($"""<p style="margin: 0 0 20px;">{E(scan.Quiet)}</p>""");
            if (scan.Look.Count > 0)
            {
                html.Append($"""<h2 style="{Font} font-size: 18px; line-height: 1.3; margin: 0 0 10px;">{E(scan.LookTitle)}</h2><ol style="margin: 0 0 18px; padding-left: 22px;">""");
                foreach (var look in scan.Look)
                {
                    html.Append($"""<li style="margin: 0 0 8px;"><strong>{E(look.Lead)}</strong> {E(look.Detail)}{(look.NoteSymbol == null ? "" : $""" Compare it with <a href="{E($"{site}{StockPath(look.NoteSymbol)}")}" style="color: {Blue};">why you own it</a>.""")}</li>""");
                }
                html.Append("</ol>");
            }
            // On a quiet night what's open comes first; the button follows it
            if (scan.Quiet == null || scan.Look.Count > 0) html.Append(button);

            if (scan.New.Count > 0)
            {
                html.Append(Title(scan.NewTitle, scan.New.Count > 1 ? BriefingScans.Order : null));
                foreach (var s in scan.New)
                {
                    html.Append("""<div style="margin: 0 0 24px;">""");
                    html.Append($"""<h3 style="{Font} font-size: 18px; line-height: 1.3; margin: 0;">{E(Heading(s))}{(s.Held ? """ <span style="font-size: 13px; font-weight: 600; color: #ffffff; background-color: #1f1f1f; border-radius: 4px; padding: 2px 7px; white-space: nowrap;">You hold it</span>""" : "")}</h3>""");
                    html.Append($"""<p style="{note} margin: 0 0 10px;">{E(s.About)}</p><p style="margin: 0 0 10px;">{E(s.Found)}</p>""");

                    html.Append($"""<table {table} style="background-color: #f4f6f8; border-radius: 6px; margin: 0 0 10px;"><tr><td style="padding: 14px;"><table {table} style="table-layout: fixed;"><tr>""");
                    foreach (var (level, i) in s.Levels.Select((l, i) => (l, i)))
                    {
                        html.Append($"""<td valign="top" align="{(i == 0 ? "left" : i == 1 ? "center" : "right")}" style="{Font} font-size: 13px; line-height: 1.5; color: {Muted};"><span style="font-weight: 600; color: {Color(level.Tone)};">{E(level.Label)}</span><br><span style="font-size: 19px; font-weight: 700; color: #1f1f1f;">{E(level.Price)}</span><br>{E(level.Note)}</td>""");
                    }
                    var (left, right) = (Color(s.Levels[0].Tone), Color(s.Levels[^1].Tone));
                    html.Append($"""</tr></table><table {table} aria-hidden="true" style="margin-top: 8px;"><tr><td width="{s.At}%" height="8" style="height: 8px; font-size: 1px; line-height: 8px; background-color: {left}; border-right: 3px solid #f4f6f8;">&nbsp;</td><td width="{100 - s.At}%" height="8" style="height: 8px; font-size: 1px; line-height: 8px; background-color: {right};">&nbsp;</td></tr></table></td></tr></table>""");

                    html.Append($"""<table {table}>""");
                    foreach (var row in s.Rows)
                    {
                        html.Append($"""<tr><td valign="top" width="100" style="{note} padding: 2px 12px 4px 0;">{E(row.Label)}</td><td valign="top" style="{Body} padding: 0 0 4px;">{E(row.Text)}</td></tr>""");
                    }
                    html.Append($"""</table><a href="{E($"{site}{SignalPath(s.SignalId)}")}" style="display: inline-block; padding: 11px 0; color: {Blue}; font-weight: 600;">See the chart and details</a></div>""");
                }
                if (scan.MoreNew > 0) html.Append($"""<p style="margin: 0 0 24px;"><a href="{E(open)}" style="color: {Blue};">{scan.MoreNew} more new on the scanners page</a></p>""");
            }
            if (scan.Open.Count > 0)
            {
                html.Append(Title(scan.OpenTitle, scan.Open.Count > 1 ? BriefingScans.OpenOrder : null));
                html.Append(Table(Head("Stock", 36) + Head("Since it started", 26) + Head("Where it stands", 38), scan.Open.Select(s =>
                    Cell(s.Symbol, s.Scanner, bold: true, href: $"{site}{SignalPath(s.SignalId)}") + Cell(s.Change, s.Prices) + Cell(s.Stand, s.Detail, Color(s.Tone), bold: true)), scan.MoreOpen));
            }
            if (scan.Quiet != null && scan.Look.Count == 0) html.Append(button);
            if (scan.Closed.Count > 0)
            {
                html.Append(Title(scan.ClosedTitle, null));
                html.Append(Table(Head("Stock", 36) + Head("Result", 26) + Head("What happened", 38), scan.Closed.Select(s =>
                    Cell(s.Symbol, s.Scanner, bold: true, href: $"{site}{SignalPath(s.SignalId)}") + Cell(s.Result, s.Market) + Cell(s.What, null)), scan.MoreClosed));
            }
            if (scan.Market != null) html.Append($"""<p style="margin: 0 0 20px;"><strong>The market:</strong> {E(scan.Market)}</p>""");
            html.Append($"""<div style="border-top: 1px solid #d4d7db; padding-top: 14px;"><p style="{foot}">{E(scan.Checked)}</p><p style="{foot}">{E(BriefingScans.Notice)}</p>""");
            html.Append($"""<p style="{foot}">You get this from {E(host)} on market days, at your sign-in address.<br><a href="{E(settings)}" style="display: inline-block; padding: 10px 16px 10px 0; color: {Muted};">Settings</a><a href="{E(stop)}" style="display: inline-block; padding: 10px 0; color: {Muted};">Stop these emails</a></p></div></div>""");
            return html.ToString();
        }
    }
}
