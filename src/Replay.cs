using System.Text;
using System.Text.Json;
namespace TwitchLite;

/// The chat of a past stream, shown in step with the video. Used from the window's own thread; only the requests run beside it.
/// Twitch hands out old chat in blocks of about 60 messages around a point in time. The user's login is not used or sent.
public class Replay : IDisposable
{
    public event Action<List<ChatMessage>, bool> Messages; // true: these replace what is shown, after a jump
    public event Action<string> Room;
    const int Ahead = 10, Leap = 15; // seconds: how far ahead to fetch, and what counts as a jump
    readonly string id; readonly List<(int At, ChatMessage M)> queue = new(); readonly HashSet<string> seen = new(); readonly Queue<string> order = new();
    CancellationTokenSource cts = new(); double pos = -1; int next, fails; bool hold, fresh, busy, worked, room, none, told; DateTime rest;
    internal int Requests;
    public Replay(string id) => this.id = id;

    /// Tells where the video is now. "Sure" is for a paused video, which gives no second report after a jump.
    public void At(double t, bool sure = false)
    {
        if (cts == null || none) return;
        // After a jump the player first reports where it was asked to go, then where it landed, up to 10 seconds earlier.
        if (hold && Math.Abs(t - pos) <= Leap) hold = false;
        else if (pos < 0 || t < pos - 1.5 || t > pos + Leap) Restart(t);
        pos = t; if (sure) hold = false; Release(); _ = Fetch();
    }
    void Restart(double t)
    {
        cts.Cancel(); cts = new(); queue.Clear(); seen.Clear(); order.Clear(); next = Math.Max(0, (int)t - Ahead); hold = fresh = true; busy = false; fails = 0; rest = default;
    }
    void Release()
    {
        if (hold || fresh && next <= pos && fails == 0 && rest == default) return; // after a jump, wait until everything up to here is in
        int n = queue.FindIndex(q => q.At > pos); if (n < 0) n = queue.Count; if (n == 0 && !fresh) return;
        var l = queue.GetRange(0, n).Select(q => q.M).ToList(); queue.RemoveRange(0, n); bool f = fresh; fresh = false; Messages?.Invoke(l, f);
    }
    async Task Fetch()
    {
        if (busy) return; busy = true; var ct = cts.Token;
        try
        {
            if (fresh) await Task.Delay(200, ct); // several quick jumps: only the last one counts
            while (next < pos + Ahead && DateTime.UtcNow >= rest)
            {
                int t = next; Page p = null; Requests++;
                try { p = await Task.Run(() => Get(id, t, ct), ct); } catch (Exception) when (!ct.IsCancellationRequested) { }
                if (ct.IsCancellationRequested) return;
                if (p == null)
                {
                    rest = DateTime.UtcNow.AddSeconds(Math.Min(60, 3 << Math.Min(fails, 5))); if (++fails == 3 && !told) { told = true; Say("Can't get the chat for this video right now. Trying again now and then."); } break;
                }
                fails = 0; rest = default; if (!room && p.Room != "") { room = true; Room?.Invoke(p.Room); }
                if (p.List == null) { if (!worked) { none = true; Say("This video has no saved chat."); return; } rest = DateTime.UtcNow.AddMinutes(1); break; }
                worked = true; bool added = false; int last = t;
                foreach (var (at, m) in p.List)
                {
                    last = Math.Max(last, at); if (!seen.Add(m.Id)) continue; order.Enqueue(m.Id); if (order.Count > 1000) seen.Remove(order.Dequeue()); queue.Add((at, m)); added = true;
                }
                if (added) { var s = queue.OrderBy(q => q.At).ToList(); queue.Clear(); queue.AddRange(s); }
                // More than a block in one second can't be reached by time, so step over it.
                next = last > t ? last : t + 1; if (!p.More) { next = Math.Max(next, t + 1); rest = DateTime.UtcNow.AddMinutes(1); } // the end, or a stream that is still going
                Release();
            }
            Release();
        }
        catch (OperationCanceledException) { }
        finally { if (!ct.IsCancellationRequested) busy = false; }
    }
    void Say(string t) => Messages?.Invoke(new() { new ChatMessage { System = true, Text = t } }, fresh);

    internal record Page(string Room, List<(int At, ChatMessage M)> List, bool More);
    const string Query = "query($i:ID!,$t:Int){video(id:$i){owner{id} comments(contentOffsetSeconds:$t){edges{node{id contentOffsetSeconds commenter{login displayName} message{userColor fragments{text emote{emoteID}}}}} pageInfo{hasNextPage}}}}";
    static async Task<Page> Get(string id, int t, CancellationToken ct)
    {
        var q = new HttpRequestMessage(HttpMethod.Post, "https://gql.twitch.tv/gql") { Content = new StringContent(JsonSerializer.Serialize(new { query = Query, variables = new { i = id, t } }), Encoding.UTF8, "application/json") }; q.Headers.Add("Client-ID", Vod.Public);
        var (code, text) = await Vod.Ask(q, ct); return (int)code == 200 ? Read(text) : null;
    }
    /// Null if Twitch reported an error. A page without a list means that there is no chat.
    internal static Page Read(string text)
    {
        using var d = JsonDocument.Parse(text); var r = d.RootElement; if (r.TryGetProperty("errors", out _) || !r.TryGetProperty("data", out var v)) return null;
        static JsonElement? Sub(JsonElement? e, string n) => e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(n, out var x) && x.ValueKind != JsonValueKind.Null ? x : null;
        var video = Sub(v, "video"); var room = Sub(video, "owner") is { } w ? Auth.Text(w, "id") : ""; if (Sub(video, "comments") is not { } c) return new(room, null, false);
        var list = new List<(int, ChatMessage)>();
        foreach (var e in c.GetProperty("edges").EnumerateArray())
        {
            if (Sub(e, "node") is not { } n || Sub(n, "message") is not { } b) continue; var who = Sub(n, "commenter");
            var m = new ChatMessage { Id = Auth.Text(n, "id"), Login = who is { } u ? Auth.Text(u, "login") : "", Name = who is { } u2 ? Auth.Text(u2, "displayName") : "deleted user" }; if (m.Name == "") m.Name = m.Login;
            m.Color = Irc.NameColor(Sub(b, "userColor")?.GetString() ?? "", m.Login); var sb = new StringBuilder(); int at = 0;
            if (Sub(b, "fragments") is { } parts) foreach (var f in parts.EnumerateArray())
            {
                var s = Sub(f, "text")?.GetString() ?? ""; int len = s.EnumerateRunes().Count(); var em = Sub(Sub(f, "emote"), "emoteID")?.GetString() ?? "";
                if (len > 0 && em != "" && em.All(x => char.IsAsciiLetterOrDigit(x) || x == '_')) m.Emotes.Add(new(em, at, at + len - 1)); sb.Append(s); at += len;
            }
            m.Text = sb.ToString(); list.Add((n.GetProperty("contentOffsetSeconds").GetInt32(), m));
        }
        return new(room, list, Sub(c, "pageInfo") is { } g && g.TryGetProperty("hasNextPage", out var more) && more.ValueKind == JsonValueKind.True);
    }
    public void Dispose() { cts?.Cancel(); cts = null; }
}
