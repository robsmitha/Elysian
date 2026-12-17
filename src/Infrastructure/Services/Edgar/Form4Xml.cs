using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Elysian.Application.Interfaces;

namespace Elysian.Infrastructure.Services.Edgar
{
    /// <summary>
    /// Reads a Form 4's XML, the SEC's ownershipDocument: who filed and what they are to the company, the Rule 10b5-1
    /// box, and each row of both tables. No DTD and no outside entity is ever loaded; a form that can't be read is null.
    /// Everything read is the filer's own text, shown as text and never followed.
    /// </summary>
    public static class Form4Xml
    {
        /// <summary>Larger than any Form 4: a long one with many rows is about 100 KB</summary>
        public const int MostCharacters = 2_000_000;

        public sealed record Parsed(string Form, IReadOnlyList<InsiderOwner> Owners, bool PrePlanned, IReadOnlyList<InsiderFormTrade> Trades);

        public static Parsed? Parse(string xml)
        {
            XDocument document;
            try
            {
                var settings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = MostCharacters,
                    IgnoreComments = true,
                    IgnoreProcessingInstructions = true,
                };
                using var reader = XmlReader.Create(new StringReader(xml), settings);
                document = XDocument.Load(reader);
            }
            catch (XmlException)
            {
                return null;
            }
            var root = document.Root;
            if (root == null || root.Name.LocalName != "ownershipDocument") return null;
            var form = Value(root, "documentType");
            if (form is not ("4" or "4/A")) return null;

            var owners = new List<InsiderOwner>();
            foreach (var owner in Children(root, "reportingOwner"))
            {
                var name = Clean(Value(Child(owner, "reportingOwnerId"), "rptOwnerName"), 150);
                if (name == null) continue;
                var relation = Child(owner, "reportingOwnerRelationship");
                owners.Add(new InsiderOwner(name, new InsiderRoles(Flag(Value(relation, "isDirector")), Flag(Value(relation, "isOfficer")),
                    Clean(Value(relation, "officerTitle"), 100), Flag(Value(relation, "isTenPercentOwner")),
                    Flag(Value(relation, "isOther")) ? Clean(Value(relation, "otherText"), 100) ?? "Other" : null)));
            }
            if (owners.Count == 0) return null;

            var trades = new List<InsiderFormTrade>();
            foreach (var (table, row, derivative) in new[] { ("nonDerivativeTable", "nonDerivativeTransaction", false), ("derivativeTable", "derivativeTransaction", true) })
            {
                foreach (var t in Children(Child(root, table), row))
                {
                    var amounts = Child(t, "transactionAmounts");
                    if (Date(Value(t, "transactionDate")) is not DateOnly date || Value(Child(t, "transactionCoding"), "transactionCode") is not { Length: 1 } code
                        || Number(Value(amounts, "transactionShares")) is not decimal shares || shares < 0) continue;
                    trades.Add(new InsiderFormTrade(date, code.ToUpperInvariant(), shares, Number(Value(amounts, "transactionPricePerShare")) is > 0 and var price ? price : null,
                        Value(amounts, "transactionAcquiredDisposedCode") == "D",
                        Number(Value(Child(t, "postTransactionAmounts"), "sharesOwnedFollowingTransaction")),
                        Value(Child(t, "ownershipNature"), "directOrIndirectOwnership") != "I", derivative));
                }
            }
            return new Parsed(form, owners, Flag(Value(root, "aff10b5One")), trades);
        }

        private static IEnumerable<XElement> Children(XElement? parent, string name) =>
            parent?.Elements().Where(e => e.Name.LocalName == name) ?? [];

        private static XElement? Child(XElement? parent, string name) => Children(parent, name).FirstOrDefault();

        /// <summary>An element's text, or its &lt;value&gt;'s when it has one, trimmed; null when empty or missing</summary>
        private static string? Value(XElement? parent, string name)
        {
            var element = Child(parent, name);
            if (element == null) return null;
            var text = (Child(element, "value") ?? element).Value.Trim();
            return text.Length == 0 ? null : text;
        }

        private static bool Flag(string? value) => value is "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

        private static decimal? Number(string? value) =>
            decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var number) ? number : null;

        /// <summary>"2026-01-08", or "2026-01-08-05:00" as some filers write a date</summary>
        private static DateOnly? Date(string? value) =>
            value is { Length: >= 10 } && DateOnly.TryParseExact(value[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

        /// <summary>One line of the filer's text: spaces squeezed, control characters dropped, cut to a length</summary>
        private static string? Clean(string? value, int most)
        {
            if (value == null) return null;
            var text = string.Join(' ', new string([.. value.Where(c => !char.IsControl(c) || char.IsWhiteSpace(c))])
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return text.Length == 0 ? null : text.Length > most ? text[..most] : text;
        }

        /// <summary>
        /// The form's XML file in its folder. EDGAR's list gives the rendered page ("xslF345X05/form4.xml"); the XML is the
        /// same name without the stylesheet folder.
        /// </summary>
        public static string? XmlName(string primaryDocument)
        {
            var name = primaryDocument[(primaryDocument.LastIndexOf('/') + 1)..];
            return name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) && EdgarClient.IsDocumentName(name) ? name : null;
        }
    }
}
