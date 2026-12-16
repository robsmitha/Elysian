using System.Globalization;
using System.Text;
using Elysian.Domain.Data;

namespace Elysian.Application.Features.CongressTrades
{
    /// <summary>
    /// Which member of Congress a name in the trade data is (robsmitha.com docs/congress-trades-plan.md, "Matching
    /// rules"). The trade data gives a name, a chamber and a seat ("ZZ07", or "ZZ" for a senator) but no id. A
    /// member fits when one of their terms covers the trade date in that chamber and seat, and their last name is in
    /// the name given. Exactly one fit is a match; none or several wait for the person. Nothing is ever guessed.
    /// </summary>
    public static class MemberMatching
    {
        /// <summary>One way a slug appears in the trades: the seat and chamber it traded from, and a date it traded</summary>
        public record Appearance(string Name, string Chamber, string State, int? District, DateOnly Traded);

        public record Candidate(string Bioguide, string Name);

        /// <summary>The bioguide when exactly one member fits every appearance, otherwise null and the members who could be meant</summary>
        public static (string? Bioguide, List<string> Candidates) Match(IReadOnlyCollection<Appearance> appearances,
            IReadOnlyCollection<CongressMember> members)
        {
            var fits = new HashSet<string>(StringComparer.Ordinal);
            var unsure = new HashSet<string>(StringComparer.Ordinal);
            var allFit = true;
            foreach (var appearance in appearances)
            {
                var seated = members.Where(m => m.Terms.Any(t => Covers(t, appearance))).ToList();
                var named = seated.Where(m => NameFits(appearance.Name, m)).ToList();
                if (named.Count == 1)
                {
                    fits.Add(named[0].Bioguide);
                }
                else
                {
                    allFit = false;
                    // For the review: whoever sat in that seat, or failing that anyone of that name from that state
                    var shortlist = named.Count > 1 ? named
                        : seated.Count > 0 ? seated
                        : members.Where(m => NameFits(appearance.Name, m) && m.Terms.Any(t => t.State == appearance.State)).ToList();
                    unsure.UnionWith(shortlist.Select(m => m.Bioguide));
                }
            }

            if (allFit && fits.Count == 1) return (fits.Single(), []);
            unsure.UnionWith(fits);
            return (null, unsure.Order(StringComparer.Ordinal).Take(10).ToList());
        }

        /// <summary>A term in the trade's chamber and seat that covers its date (a term's end day counts: chambers change hands that day)</summary>
        public static bool Covers(CongressMemberTerm term, Appearance appearance) =>
            term.Chamber == appearance.Chamber
            && term.State == appearance.State
            && (appearance.Chamber == "senate" || appearance.District == null || term.District == appearance.District)
            && term.Start <= appearance.Traded && appearance.Traded <= term.End;

        private static readonly HashSet<string> Honorifics = new(StringComparer.Ordinal)
        {
            "mr", "mrs", "ms", "miss", "dr", "hon", "honorable", "rep", "sen", "senator", "representative", "jr", "sr", "ii", "iii", "iv", "v",
        };

        /// <summary>Every word of the member's last name is among the words of the name given (accents, case and punctuation aside)</summary>
        public static bool NameFits(string given, CongressMember member)
        {
            var words = Words(given).ToHashSet(StringComparer.Ordinal);
            var last = Words(member.LastName).ToList();
            return last.Count > 0 && last.All(words.Contains);
        }

        /// <summary>Lower case words without accents, punctuation or honorifics: "John J. Mr McGuire III" → john, j, mcguire</summary>
        public static IEnumerable<string> Words(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) yield break;
            var plain = new StringBuilder();
            foreach (var c in name.Normalize(NormalizationForm.FormD))
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
                plain.Append(char.IsLetter(c) ? char.ToLowerInvariant(c) : c == '\'' || c == '’' ? '\0' : ' ');
            }
            foreach (var word in plain.ToString().Replace("\0", "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!Honorifics.Contains(word)) yield return word;
            }
        }
    }
}
