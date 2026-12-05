using System.Globalization;
using System.Text.Json;
using Elysian.Domain.Constants;

namespace Elysian.Application.Features.ClientGalleries
{
    /// <summary>One line of the photographer's feed, as the day's summary reads it</summary>
    /// <param name="Detail">The row's small JSON object, as it was written</param>
    public sealed record ClientGalleryDigestEvent(long ActivityId, Guid GalleryId, string Kind, Guid? VisitorId, string? Email, string? Detail);

    /// <param name="Text">The body as plain text: a paragraph per gallery, blank lines between</param>
    /// <param name="Lists">Lists that were sent</param>
    /// <param name="Comments">Comments that were written</param>
    /// <param name="Downloads">Whole galleries, sets and lists that were downloaded</param>
    public sealed record ClientGalleryDigestContent(string Subject, string Text, int Lists, int Comments, int Downloads);

    /// <summary>
    /// The day's summary to the photographer, in fixed words: what it is made from and how it reads. No I/O.
    ///
    /// It is built from the activity feed alone, so everything in it is also in each gallery's Activity tab.
    /// Three things are worth an email: a list was sent, a comment was written, a whole gallery, a set or a
    /// list was downloaded. Two more are counted when one is sent and never cause one: people who gave their
    /// email address, and people who downloaded single photos.
    ///
    /// Everything here is plain text. A visitor's name, a list's name, a message, a gallery's title and a
    /// set's name are put in as typed, each on one line; the layout HTML-encodes the whole body, so none of
    /// them can add a tag. No comment's words are in it: the count is enough, and it keeps a stranger's words
    /// out of the photographer's inbox preview.
    /// </summary>
    public static class ClientGalleryDigest
    {
        public const string Heading = "Your client galleries";
        public const string ButtonLabel = "Open client galleries";
        public const string Note = "You get this once a day when there is something new. You can switch it off under Client galleries, Email wording.";

        /// <summary>The most of a visitor's message that is shown</summary>
        public const int MaxMessageShown = 300;

        /// <summary>The kinds of activity a summary reads; every other kind is noise to it</summary>
        public static readonly IReadOnlyList<string> Kinds =
        [
            ClientGalleryActivityKinds.Submitted, ClientGalleryActivityKinds.Commented, ClientGalleryActivityKinds.Downloaded, ClientGalleryActivityKinds.Registered,
        ];

        /// <summary>Whether this alone is worth an email: a list sent, a comment, or a ZIP downloaded</summary>
        public static bool IsNews(ClientGalleryDigestEvent row) =>
            row.Kind is ClientGalleryActivityKinds.Submitted or ClientGalleryActivityKinds.Commented || IsZipDownload(row);

        private static bool IsZipDownload(ClientGalleryDigestEvent row) =>
            row.Kind == ClientGalleryActivityKinds.Downloaded && Text(row.Detail, "kind") is { } kind && kind != ClientGalleryDownloadKinds.Photo
            && ClientGalleryDownloadKinds.IsZip(kind);

        /// <summary>The lists these rows say were sent, for reading the message sent with each</summary>
        public static IReadOnlyList<Guid> ListsSent(IEnumerable<ClientGalleryDigestEvent> rows) =>
            [.. rows.Where(r => r.Kind == ClientGalleryActivityKinds.Submitted)
                .Select(r => Guid.TryParse(Text(r.Detail, "listId"), out var id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty)
                .Distinct()];

        /// <summary>
        /// The summary of these rows, or null when none of them is worth an email
        /// </summary>
        /// <param name="rows">Activity since the last summary that was sent</param>
        /// <param name="titles">The title of each gallery that still exists; a row of any other gallery is left out</param>
        /// <param name="names">The name each visitor gave, by visitor</param>
        /// <param name="messages">The message sent with each list, by list</param>
        /// <param name="maxLines">The most lines of detail; the rest become "And {n} more"</param>
        public static ClientGalleryDigestContent? Build(IReadOnlyList<ClientGalleryDigestEvent> rows, IReadOnlyDictionary<Guid, string> titles,
            IReadOnlyDictionary<Guid, string?> names, IReadOnlyDictionary<Guid, string?> messages, int maxLines)
        {
            var known = rows.Where(r => titles.ContainsKey(r.GalleryId)).OrderBy(r => r.ActivityId).ToList();
            if (!known.Any(IsNews))
            {
                return null;
            }

            var (lists, comments, downloads) = (0, 0, 0);
            var galleries = new List<(string Title, List<string> Lines)>();

            // The gallery something happened in last comes first
            foreach (var gallery in known.GroupBy(r => r.GalleryId).OrderByDescending(g => g.Max(r => r.ActivityId)))
            {
                var lines = new List<string>();

                // A list sent twice is said once, as it was sent last
                var sent = gallery.Where(r => r.Kind == ClientGalleryActivityKinds.Submitted)
                    .GroupBy(r => Text(r.Detail, "listId") ?? r.ActivityId.ToString(CultureInfo.InvariantCulture))
                    .Select(g => g.Last())
                    .OrderBy(r => r.ActivityId)
                    .ToList();
                foreach (var row in sent)
                {
                    var photos = Number(row.Detail, "photos");
                    var line = $"{Who(row, names)} sent the list \"{Line(Text(row.Detail, "list"))}\"{(photos > 0 ? $" ({Count(photos, "photo", "photos")})" : string.Empty)}.";
                    var message = Guid.TryParse(Text(row.Detail, "listId"), out var listId) ? Line(messages.GetValueOrDefault(listId)) : string.Empty;
                    lines.Add(message.Length == 0 ? line : $"{line}\nTheir message: \"{Cut(message, MaxMessageShown)}\"");
                }
                lists += sent.Count;

                var written = gallery.Where(r => r.Kind == ClientGalleryActivityKinds.Commented).ToList();
                if (written.Count > 0)
                {
                    var on = written.Select(r => Text(r.Detail, "mediaId") ?? r.ActivityId.ToString(CultureInfo.InvariantCulture)).Distinct().Count();
                    lines.Add($"{Count(written.Count, "new comment", "new comments")} on {Count(on, "photo", "photos")}.");
                    comments += written.Count;
                }

                foreach (var row in gallery.Where(IsZipDownload))
                {
                    var set = Line(Text(row.Detail, "set"));
                    lines.Add(Text(row.Detail, "kind") switch
                    {
                        ClientGalleryDownloadKinds.Gallery => $"{Who(row, names)} downloaded the whole gallery.",
                        ClientGalleryDownloadKinds.List => $"{Who(row, names)} downloaded their list.",
                        _ => set.Length == 0 ? $"{Who(row, names)} downloaded a set." : $"{Who(row, names)} downloaded the set \"{set}\".",
                    });
                    downloads++;
                }

                var registered = People(gallery.Where(r => r.Kind == ClientGalleryActivityKinds.Registered));
                if (registered > 0)
                {
                    lines.Add($"{Count(registered, "person", "people")} gave their email address.");
                }

                var singles = People(gallery.Where(r => r.Kind == ClientGalleryActivityKinds.Downloaded && Text(r.Detail, "kind") == ClientGalleryDownloadKinds.Photo));
                if (singles > 0)
                {
                    lines.Add($"{Count(singles, "person", "people")} downloaded single photos.");
                }

                if (lines.Count > 0)
                {
                    galleries.Add((Line(titles[gallery.Key]), lines));
                }
            }

            // At most so many lines of detail; the feed has the rest
            var room = Math.Max(1, maxLines);
            var more = 0;
            var paragraphs = new List<string>();
            foreach (var (title, lines) in galleries)
            {
                var shown = lines.Take(room).ToList();
                room -= shown.Count;
                more += lines.Count - shown.Count;
                if (shown.Count > 0)
                {
                    paragraphs.Add($"{title}\n{string.Join("\n", shown)}");
                }
            }
            if (more > 0)
            {
                paragraphs.Add($"And {more.ToString(CultureInfo.InvariantCulture)} more. See the Activity tab of each gallery.");
            }

            var subject = new List<string>();
            if (lists > 0)
            {
                subject.Add(Count(lists, "list sent", "lists sent"));
            }
            if (comments > 0)
            {
                subject.Add(Count(comments, "new comment", "new comments"));
            }
            if (downloads > 0)
            {
                subject.Add(Count(downloads, "download", "downloads"));
            }
            return new ClientGalleryDigestContent($"Client galleries: {string.Join(", ", subject)}", string.Join("\n\n", paragraphs), lists, comments, downloads);
        }

        /// <summary>The name a visitor gave, else their address, else "Someone"</summary>
        private static string Who(ClientGalleryDigestEvent row, IReadOnlyDictionary<Guid, string?> names)
        {
            var name = row.VisitorId is Guid id ? Line(names.GetValueOrDefault(id)) : string.Empty;
            if (name.Length > 0)
            {
                return name;
            }
            var email = Line(row.Email);
            return email.Length > 0 ? email : "Someone";
        }

        /// <summary>How many different people these rows are about: by address, else by visitor</summary>
        private static int People(IEnumerable<ClientGalleryDigestEvent> rows) =>
            rows.Select(r => !string.IsNullOrWhiteSpace(r.Email) ? r.Email.Trim().ToLowerInvariant()
                    : r.VisitorId?.ToString() ?? r.ActivityId.ToString(CultureInfo.InvariantCulture))
                .Distinct().Count();

        private static string Count(int n, string one, string many) => $"{n.ToString(CultureInfo.InvariantCulture)} {(n == 1 ? one : many)}";

        /// <summary>Something typed, on one line: it can't start a paragraph of its own</summary>
        public static string Line(string? typed) =>
            string.IsNullOrWhiteSpace(typed) ? string.Empty : new string(typed.ReplaceLineEndings(" ").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();

        private static string Cut(string text, int max) =>
            text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)].TrimEnd() + "...";

        private static string? Text(string? detail, string name) =>
            Read(detail, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

        private static int Number(string? detail, string name) =>
            Read(detail, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : 0;

        /// <summary>One value of a row's detail; nothing in it is trusted to be well formed</summary>
        private static JsonElement? Read(string? detail, string name)
        {
            if (string.IsNullOrWhiteSpace(detail))
            {
                return null;
            }
            try
            {
                using var document = JsonDocument.Parse(detail);
                return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty(name, out var value) ? value.Clone() : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
