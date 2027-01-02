using System.Text.Json.Serialization;
using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Viz;

internal static class Tracks
{
    private sealed record Point(string Id, string Ref, long At, string Text, string Note, string? Url,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Of = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? After = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Phone = null);

    // Order within each lane, including ties between two sites' likes and between two devices.
    private sealed class Lane(QueryRange range)
    {
        private readonly List<(string? Device, Point Point)> points = [];

        internal void Add(string? device, string kind, string? account, string? key, long at, FactStamp stamp, string? url, string text,
            string note, string? of = null, long? after = null, bool? phone = null)
        {
            var reference = stamp.Ref.ToString();
            // A single list page can establish multiple activities at the same instant.
            var id = $"{kind} {reference} {range.Format(at)}";
            if (account != null) id += $" {account}";
            if (key != null) id += $" {key}";
            points.Add((device, new(id, reference, at, text, note, url, of, after, phone)));
        }

        internal IEnumerable<Point> Points => points.OrderBy(p => p.Point.At).ThenBy(p => p.Device, StringComparer.Ordinal)
            .ThenBy(p => p.Point.Ref, StringComparer.Ordinal).Select(p => p.Point);
    }

    private static string Words(params string?[] parts) => string.Join("　", parts.Where(s => !string.IsNullOrEmpty(s)));
    private static string Name(XQuery.Person? p) => p?.Name ?? (p?.Handle is { Length: > 0 } handle ? $"@{handle}" : "");
    private static string Received(string? type, string? from) =>
        (type switch { "reply" => "收到回复", "quote" => "被引用", _ => "被提到" }) + " " + from;

    internal static object Read(Store store, ViewRange view, Places places)
    {
        // A match or room begun on the last day can still be in progress at six.
        var range = view.Range;
        var extended = view.Extend(0, 1);
        var x = new Lane(range);
        var bilibili = new Lane(range);
        var liked = new Lane(range);
        var browser = new Lane(range);
        foreach (var (at, a, stamp) in XQuery.Read(store, range))
        {
            var text = string.IsNullOrEmpty(a.Text) ? a.Summary : a.Text;
            void Add(Lane lane, string body, string note, string? of = null) =>
                lane.Add(a.Device, a.Kind, a.Account, a.Id, at, stamp!, a.Url, body, note, of, a.After);
            switch (a.Kind)
            {
                case "post":
                    var action = a.Type switch { "reply" => "回复", "quote" => "引用", "repost" => "转帖", _ => null };
                    string? Count(string field, string label) => a.Latest?.Count(field) is > 0 and var n ? $"{n} {label}" : null;
                    var counts = Words(Count("like_count", "赞"), Count("reply_count", "回复"), Count("repost_count", "转帖"),
                        Count("quote_count", "引用"), Count("bookmark_count", "收藏"));
                    Add(x, text,
                        Words(action == null ? null : $"{action} {Name(a.TargetAuthor)}", counts.Length == 0 ? null : "最近统计 " + counts),
                        a.Type == "repost" ? null : a.TargetText);
                    break;
                case "follow" or "unfollow":
                    Add(x, Words(Name(a.Author), a.Author.Handle == null ? a.Id : "@" + a.Author.Handle),
                        a.Kind == "follow" ? "关注" : "取消关注");
                    break;
                case "received":
                    Add(x, text, Received(a.Type, Name(a.Author)), a.TargetText);
                    break;
                case "like" or "bookmark":
                    Add(liked, text,
                        Words("X", a.Kind == "bookmark" ? "书签" : null, Name(a.Author)));
                    break;
            }
        }
        var activities = BilibiliQuery.Read(store, range).ToLookup(e => e.Value.Watch != null);
        var watches = activities[true].GroupBy(e => (e.Value.Watch!.Key, view.DayAt(e.At)))
            .Select(group => group.MaxBy(e => e.At)!);
        foreach (var (at, a, stamp) in watches.Concat(activities[false]))
        {
            var title = a.Title ?? a.Summary;
            string Body() => string.IsNullOrEmpty(a.Text) ? a.Summary : a.Text;
            void Add(Lane lane, string body, string note, string? of = null, bool? phone = null) =>
                lane.Add(a.Device, a.Kind, a.Account, a.Watch?.Key ?? a.Target ?? a.MediaKey, at, stamp!, a.Url,
                    body, note, of, a.After, phone);
            switch (a.Kind)
            {
                case "watch":
                    var w = a.Watch!;
                    var phone = w.Client == "phone";
                    var seen = w.Business == "article" ? "专栏" : w.Finished ? "看完" :
                        w.DurationMs is long length && length != 0 && w.ProgressMs is long progress && progress != 0
                            ? $"看到 {Math.Floor((double)progress / length * 100 + 0.5)}%" : null;
                    Add(bilibili, title, Words(a.Author, seen, phone ? "手机" : null), phone: phone);
                    break;
                case "follow" or "unfollow":
                    Add(bilibili, title, a.Kind == "follow" ? "关注" : "取消关注");
                    break;
                case "coin":
                    Add(bilibili, title, Words(a.Coins is null or 0 ? "投币" : $"投币 {a.Coins}", a.Author));
                    break;
                case "favorite":
                    Add(bilibili, title,
                        Words(string.IsNullOrEmpty(a.Folder) ? "收藏" : $"收藏到 {a.Folder}", a.Author));
                    break;
                case "comment":
                    Add(bilibili, Body(), Words(a.To?.Author is { Length: > 0 } name ? $"回复 {name}" : "评论", a.Title), a.To?.Text);
                    break;
                case "received":
                    Add(bilibili, Body(), Received(a.Type, a.From), a.Post);
                    break;
                case "like":
                    Add(liked, title, Words("B站", a.Author));
                    break;
            }
        }
        foreach (var (at, d, stamp) in BrowserQuery.Downloads(store, range))
            browser.Add(d.Device, "download", null, null, at, stamp!, d.Url, d.Summary, "下载");
        foreach (var (at, b, stamp) in BrowserQuery.Bookmarks(store, range))
            if (b.Kind == "bookmark_added") browser.Add(b.Device, b.Kind, null, b.Item, at, stamp!, b.Url, b.Summary, "书签");

        return new
        {
            places = places.Lane(view), x = x.Points, bilibili = bilibili.Points, rooms = Rooms(store, extended), matches = Matches(store, extended),
            browser = browser.Points, liked = liked.Points
        };
    }

    private static IEnumerable<object> Rooms(Store store, QueryRange range)
    {
        var rooms = VRChatQuery.Rooms(store, range).OrderBy(r => r.Start).ThenBy(r => r.Value.Device, StringComparer.Ordinal)
            .ThenBy(r => r.Stamp!.Ref.ToString(), StringComparer.Ordinal);
        foreach (var (at, end, room, stamp) in rooms)
            yield return new
            {
                id = $"room {stamp!.Ref} {range.Format(at)}", at, end, text = room.WorldName ?? room.WorldId ?? "",
                players = room.Players.DistinctBy(p => p.Value.Id ?? p.Value.Name).Count(),
                guests = room.Players.Where(p => !string.IsNullOrEmpty(p.Value.Name))
                    .OrderBy(p => p.Start).ThenBy(p => p.Stamp!.Ref.ToString(), StringComparer.Ordinal)
                    .Select(p => new { p.Value.Name, a = p.Start, b = p.End })
            };
    }

    private sealed record Round(int N, long End);

    private static IEnumerable<object> Matches(Store store, QueryRange range)
    {
        var games = ValorantQuery.Read(store, range, "game_entered", "map_loaded", "agent", "round_ended", "match_ended", "game_left")
            .Where(e => !string.IsNullOrEmpty(e.Value.Match)).OrderBy(e => e.At)
            .ThenBy(e => e.Value.Device, StringComparer.Ordinal).ThenBy(e => e.Stamp!.Ref.ToString(), StringComparer.Ordinal)
            .GroupBy(e => e.Value.Match);
        foreach (var game in games)
        {
            // Rejoining a game keeps its first start. A cancelled agent selection has none.
            if (game.FirstOrDefault(e => e.Value.Kind == "game_entered") is not { } start) continue;
            var ended = game.FirstOrDefault(e => e.Value.Kind == "match_ended");
            var end = ended?.At ?? game.Last().At;
            var rounds = game.Where(e => e.Value.Kind == "round_ended" && e.Value.Round != null)
                .Select(e => new Round(e.Value.Round!.Value + 1, e.At)).ToList();
            // A surrender just after a round ends does not count as another round.
            if (rounds.Count > 0 && ended != null)
            {
                var last = rounds[^1];
                rounds.RemoveAll(r => r.End >= end - 30_000);
                rounds.Add(new(last.N + (last.End < end - 30_000 ? 1 : 0), end));
            }
            string? Last(Func<ValorantQuery.GameEvent, string?> field) =>
                game.Select(e => field(e.Value)).LastOrDefault(s => !string.IsNullOrEmpty(s));
            yield return new
            {
                id = $"match {game.Key}", at = start.At, end, map = Last(e => e.Map), mode = Last(e => e.Mode),
                agent = Last(e => e.Agent), result = ended?.Value.Result, rounds = rounds.Count > 1 ? rounds : []
            };
        }
    }

    private static string? Host(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.Scheme.StartsWith("http", StringComparison.Ordinal)) return null;
        // IDN conversion is deferred until IdnHost is read, even after TryCreate succeeds.
        try
        {
            var host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
            return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
        }
        catch (UriFormatException) { return null; }
    }

    internal static object Sites(Store store, ViewRange view)
    {
        var sites = new Dictionary<DateOnly, Dictionary<string, Dictionary<string, int>>>();
        foreach (var visit in OrderedVisits(BrowserQuery.Visits(store, view.Range, titles: false)))
        {
            var v = visit.Value;
            if (v.Browser.Length == 0 || Host(v.Url) is not { Length: > 0 } host) continue;
            var date = view.DayAt(visit.At);
            if (!sites.TryGetValue(date, out var day)) sites[date] = day = [];
            var browser = v.Browser.ToLowerInvariant();
            if (!day.TryGetValue(browser, out var counts)) day[browser] = counts = [];
            counts[host] = counts.GetValueOrDefault(host) + 1;
        }
        return sites;
    }

    private static IEnumerable<Event<BrowserQuery.Visit>> OrderedVisits(IEnumerable<Event<BrowserQuery.Visit>> visits) =>
        visits.OrderBy(e => e.At).ThenBy(e => e.Value.Device, StringComparer.Ordinal)
            .ThenBy(e => e.Stamp!.Ref.ToString(), StringComparer.Ordinal);

    internal static object Visits(Store store, ViewRange view, string browser, string host)
    {
        var range = view.Range;
        var visits = BrowserQuery.Visits(store, range)
            .Where(e => e.Value.Browser.Length > 0 && browser.Contains(e.Value.Browser, StringComparison.OrdinalIgnoreCase) && Host(e.Value.Url) == host);
        return OrderedVisits(visits).Select(e => new
        {
            id = $"visit {e.Stamp!.Ref} {range.Format(e.At)}", e.At, key = "visit", label = host,
            text = string.IsNullOrEmpty(e.Value.Title) ? e.Value.Url : e.Value.Title, note = "", e.Value.Url
        });
    }
}
