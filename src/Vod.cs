using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace TwitchLite;

/// A past broadcast, highlight or upload: finding it, and splitting very long ones into parts that can be jumped around in.
public class Vod
{
    public record Part(double From, double To, string Url);
    public string Id, Author = "", Title = ""; public List<Part> Parts = new(); public double Length; public bool Recording;
    // Older-style video files count time in a number that starts over after 26.5 hours. Jumping past that point hangs, so the video is cut there.
    const double Wrap = 8589934592 / 90000.0;

    /// Video number and start time from a link or "videos/123". Null if it is not a video.
    public static (string Id, double? At)? Parse(string t)
    {
        var m = Regex.Match((t ?? "").Trim(), @"^(?:(?:https?://)?(?:www\.|m\.)?twitch\.tv/)?(?:videos|[A-Za-z0-9_]+/v(?:ideo)?)/(\d{1,15})(?:\?(\S*))?$", RegexOptions.IgnoreCase); if (!m.Success) return null;
        var a = Regex.Match(m.Groups[2].Value, @"(?:^|&)t=(?:(\d{1,3})h)?(?:(\d{1,4})m)?(?:(\d{1,6})s?)?(?:&|$)"); double N(int i) => a.Groups[i].Success ? double.Parse(a.Groups[i].Value, CultureInfo.InvariantCulture) : 0;
        double at = N(1) * 3600 + N(2) * 60 + N(3); return (m.Groups[1].Value, at > 0 ? at : null);
    }
    /// Seconds in a length as Twitch writes it, like 6h40m12s.
    public static double Seconds(string t) { var m = Regex.Match(t ?? "", @"^(?:(\d{1,4})h)?(?:(\d{1,4})m)?(?:(\d{1,6})s)?$"); double N(int i) => m.Groups[i].Success ? double.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture) : 0; return N(1) * 3600 + N(2) * 60 + N(3); }
    public static string Clock(double s) { var t = TimeSpan.FromSeconds(Math.Max(0, s)); return $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"; }

    /// Asks Twitch directly, which takes about half a second. If Twitch changes something and that fails, the slower helper program is used.
    public static async Task<(Vod V, string Error)> Find(string id, Job group, CancellationToken ct)
    {
        try { return await Direct(id, ct); } catch (Exception) when (!ct.IsCancellationRequested) { }
        return await Helper(id, group, ct);
    }
    const string Gone = "No playable streams";
    internal const string Public = "kimne78kx3ncx6brgo4mv6wki5h1ko"; // the id Twitch's own site uses
    internal static async Task<(System.Net.HttpStatusCode Code, string Text)> Ask(HttpRequestMessage q, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct); stop.CancelAfter(6000); using (q) { q.Version = System.Net.HttpVersion.Version20; /* with 1.1 the first answer takes 5 seconds */ using var r = await Auth.http.SendAsync(q, stop.Token); return (r.StatusCode, await r.Content.ReadAsStringAsync(stop.Token)); }
    }
    // The same anonymous requests as Twitch's own player and the helper make. The user's login is not used or sent.
    internal static async Task<(Vod V, string Error)> Direct(string id, CancellationToken ct)
    {
        var body = "[{\"operationName\":\"PlaybackAccessToken\",\"extensions\":{\"persistedQuery\":{\"version\":1,\"sha256Hash\":\"ed230aa1e33e07eebb8928504583da78a5173989fadfb1ac94be06a04f3cdbe9\"}},\"variables\":{\"isLive\":false,\"login\":\"\",\"isVod\":true,\"vodID\":\"" + id + "\",\"playerType\":\"embed\",\"platform\":\"site\"}},{\"query\":\"query($i:ID!){video(id:$i){title owner{displayName}}}\",\"variables\":{\"i\":\"" + id + "\"}}]";
        var q = new HttpRequestMessage(HttpMethod.Post, "https://gql.twitch.tv/gql") { Content = new StringContent(body, Encoding.UTF8, "application/json") }; q.Headers.Add("Client-ID", Public);
        var (code, text) = await Ask(q, ct); if ((int)code != 200) throw new HttpRequestException("token"); using var d = JsonDocument.Parse(text); var r = d.RootElement;
        var token = r[0].GetProperty("data").GetProperty("videoPlaybackAccessToken"); if (token.ValueKind == JsonValueKind.Null) return (null, Gone);
        var v = new Vod { Id = id }; if (r[1].TryGetProperty("data", out var m) && m.ValueKind == JsonValueKind.Object && m.TryGetProperty("video", out m) && m.ValueKind == JsonValueKind.Object) { v.Title = Auth.Text(m, "title"); if (m.TryGetProperty("owner", out var o) && o.ValueKind == JsonValueKind.Object) v.Author = Auth.Text(o, "displayName"); }
        var (c2, master) = await Ask(new(HttpMethod.Get, $"https://usher.ttvnw.net/vod/v2/{id}.m3u8?platform=web&p={Random.Shared.Next(999999)}&allow_source=true&allow_audio_only=true&playlist_include_framerate=true&multigroup_video=true&supported_codecs=av1,h265,h264&nauthsig={Uri.EscapeDataString(Auth.Text(token, "signature"))}&nauth={Uri.EscapeDataString(Auth.Text(token, "value"))}"), ct);
        if ((int)c2 is 403 or 404) return (null, Gone); var url = (int)c2 == 200 ? Sharpest(master) : null; if (url == null) throw new HttpRequestException("list");
        var (c3, list) = await Ask(new(HttpMethod.Get, url), ct); if ((int)c3 is 403 or 404) return (null, Gone); if ((int)c3 != 200 || !list.Contains("#EXTINF")) throw new HttpRequestException("parts");
        v.Read(list, url); return (v, "");
    }
    /// The recording Twitch is making of a live stream right now, and when it began. Null if the streamer has none or it can't be played, for example because it is only for subscribers.
    internal static async Task<(string Id, DateTime Start)?> OfLive(string channel, CancellationToken ct)
    {
        var q = new HttpRequestMessage(HttpMethod.Post, "https://gql.twitch.tv/gql") { Content = new StringContent(JsonSerializer.Serialize(new { query = "query($c:String!){user(login:$c){stream{archiveVideo{id createdAt}}}}", variables = new { c = channel } }), Encoding.UTF8, "application/json") }; q.Headers.Add("Client-ID", Public);
        var (code, text) = await Ask(q, ct); if ((int)code != 200) throw new HttpRequestException("recording"); using var d = JsonDocument.Parse(text); var r = d.RootElement;
        foreach (var n in new[] { "data", "user", "stream", "archiveVideo" }) { if (!r.TryGetProperty(n, out r)) throw new HttpRequestException("recording"); /* Twitch sometimes answers with nothing at all, which is not a no */ if (r.ValueKind != JsonValueKind.Object) return null; }
        if (!r.TryGetProperty("createdAt", out var t) || !t.TryGetDateTime(out var at)) return null; var id = Auth.Text(r, "id"); var (v, _) = await Direct(id, ct); v?.Clean(); /* only asked whether it plays */ return v?.Recording == true ? (id, at.ToUniversalTime()) : null;
    }
    /// The version with the most lines, then the most frames, then the most data. Some streamers also send an upright version for phones, with more lines: used only if there is no other.
    internal static string Sharpest(string master)
    {
        string best = null; (bool, int, double, double) top = default; (bool, int, double, double)? now = null;
        foreach (var raw in master.Split('\n'))
        {
            var l = raw.Trim(); if (l.StartsWith("#EXT-X-STREAM-INF:")) { var m = Regex.Match(l, @"[:,]RESOLUTION=(\d+)x(\d+)"); now = m.Success ? (int.Parse(m.Groups[1].Value) >= int.Parse(m.Groups[2].Value), int.Parse(m.Groups[2].Value), Num(l, "FRAME-RATE"), Num(l, "BANDWIDTH")) : null; }
            else if (l.StartsWith("https://") && now is { } n) { if (best == null || n.CompareTo(top) > 0) { best = l; top = n; } now = null; }
        }
        return best;
    }
    static double Num(string l, string name) => double.TryParse(Regex.Match(l, "[:,]" + name + @"=([\d.]+)").Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
    static async Task<(Vod V, string Error)> Helper(string id, Job group, CancellationToken ct)
    {
        var i = new ProcessStartInfo(Path.Combine(Files.Engine, "sl", "bin", "streamlink.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
        i.Environment["PYTHONIOENCODING"] = "utf-8"; foreach (var a in new[] { "--no-config", "--twitch-supported-codecs", "av1,h265,h264", "--json", "twitch.tv/videos/" + id, "best" }) i.ArgumentList.Add(a);
        using var p = Process.Start(i); group.Add(p); var text = await p.StandardOutput.ReadToEndAsync(ct); if (text.Trim() == "") return (null, "No answer from Twitch.");
        using var d = JsonDocument.Parse(text); var r = d.RootElement; if (r.TryGetProperty("error", out var e)) return (null, e.ToString());
        var url = Auth.Text(r, "url"); if (!url.StartsWith("https://")) return (null, "No playable streams"); var v = new Vod { Id = id };
        if (r.TryGetProperty("metadata", out var m) && m.ValueKind == JsonValueKind.Object) { v.Author = Auth.Text(m, "author"); v.Title = Auth.Text(m, "title"); }
        v.Read(await Auth.http.GetStringAsync(url, ct), url); return (v, "");
    }
    internal void Read(string list, string url)
    {
        var segs = new List<(double At, double Len, string Url)>(); double at = 0, len = 0; var root = new Uri(url);
        foreach (var raw in list.Split('\n'))
        {
            var l = raw.Trim(); if (l.StartsWith("#EXTINF:")) double.TryParse(l[8..].Split(',')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out len);
            else if (l != "" && l[0] != '#') { segs.Add((at, len, new Uri(root, l).AbsoluteUri)); at += len; }
        }
        Length = at; Recording = !list.Contains("#EXT-X-ENDLIST"); Parts.Clear(); if (Length < Wrap - 60 || list.Contains("#EXT-X-MAP")) { Parts.Add(new(0, Length, url)); return; }
        var dir = Path.Combine(Files.Home, "vod"); Directory.CreateDirectory(dir);
        foreach (var g in segs.GroupBy(s => (int)((s.At + .001) / Wrap)))
        {
            var sb = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:" + (int)Math.Ceiling(g.Max(s => s.Len)) + "\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-MEDIA-SEQUENCE:0\n");
            foreach (var s in g) sb.Append(CultureInfo.InvariantCulture, $"#EXTINF:{s.Len:0.000},\n{s.Url}\n"); var f = Path.Combine(dir, $"{Environment.ProcessId}-{Guid.NewGuid():N}.m3u8");
            File.WriteAllText(f, sb.Append("#EXT-X-ENDLIST\n").ToString()); Parts.Add(new(g.First().At, g.Last().At + g.Last().Len, f));
        }
    }
    public int PartAt(double t) { for (int i = Parts.Count - 1; i > 0; i--) if (t >= Parts[i].From) return i; return 0; }
    public void Clean() { foreach (var p in Parts) if (!p.Url.StartsWith("https://")) try { File.Delete(p.Url); } catch { } }
}

/// Play/pause, time and a bar to jump in a video, or in the last minutes of a live stream. Updated once a second, and only while in use.
public class SeekBar : Panel
{
    readonly Btn play; readonly Label now = new() { ForeColor = Look.Ink, TextAlign = ContentAlignment.MiddleCenter }; readonly Track track = new();
    readonly Btn toLive; bool live; double length;
    public event Action PlayPause; public event Action<double> Jump, Back; int S(int v) => v * DeviceDpi / 96;
    public SeekBar()
    {
        BackColor = Look.Bar; play = new Btn("\uE769", "", "Pause or play (Space)", () => PlayPause?.Invoke()); toLive = new Btn("", "Go live", "Back to live (End)", () => Back?.Invoke(0)) { Visible = false }; Controls.AddRange(new Control[] { play, now, track, toLive }); track.Jump += t => { if (live) Back?.Invoke(length - t); else Jump?.Invoke(t); };
    }
    public Action Moved { set { foreach (Control c in Controls) c.MouseMove += (_, _) => value(); MouseMove += (_, _) => value(); } }
    /// How far behind live, how much is in memory, and how much is recorded: the whole stream, 0 for nothing, or null while that is not known.
    public void SetLive(double behind, double back, bool paused, bool isBehind, double? recorded = null)
    {
        // Always at least 10 minutes wide. A bar as wide as what is in memory keeps changing scale, and right after opening a channel every click was only a few seconds.
        Mode(true); bool all = recorded > 0; length = all ? Math.Max(recorded.Value, back) : Math.Max(600, back); track.From = all ? 0 : length - back; track.Note = recorded == 0 ? "No recording of this stream, so nothing from before you opened it" : ""; track.Set(length - behind, length); var t = isBehind ? Short(behind) + " behind" : "Live"; if (now.Text != t) now.Text = t; play.Glyph = paused ? "\uE768" : "\uE769"; if (toLive.Visible != isBehind) { toLive.Visible = isBehind; PerformLayout(); }
    }
    void Mode(bool on) { if (live == on) return; live = track.Live = on; if (!on) toLive.Visible = false; PerformLayout(); }
    static string Short(double s) { var t = TimeSpan.FromSeconds(Math.Max(0, s)); return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{(int)t.TotalMinutes}:{t.Seconds:00}"; }
    public void Set(double pos, double len, bool paused) { Mode(false); track.Set(pos, len); var t = Vod.Clock(pos) + " / " + Vod.Clock(len); if (now.Text != t) now.Text = t; play.Glyph = paused ? "\uE768" : "\uE769"; }
    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e); if (track == null) return; int w = TextRenderer.MeasureText(live ? "00:00:00 behind" : "000:00:00 / 000:00:00", now.Font).Width; play.Location = new(S(8), (Height - play.Height) / 2);
        now.SetBounds(play.Right + S(4), 0, w, Height); track.SetBounds(now.Right + S(4), 0, Math.Max(S(40), Width - now.Right - S(16) - (live ? toLive.Width + S(8) : 0)), Height); toLive.Location = new(Width - toLive.Width - S(8), (Height - toLive.Height) / 2);
    }
    class Track : Control
    {
        public bool Live; string note = ""; public string Note { set { if (note == value) return; note = value; Invalidate(); } } double from; public double From { set { int a = X(from); from = value; if (X(from) != a) Invalidate(); } } double pos, len; int mouse = -1; bool drag; public event Action<double> Jump; int S(int v) => v * DeviceDpi / 96;
        public Track() { SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true); SetStyle(ControlStyles.Selectable, false); Cursor = Cursors.Hand; AccessibleName = "Position in video"; AccessibleRole = AccessibleRole.Slider; }
        int X(double t) => len <= 0 ? 0 : (int)((Width - 1) * Math.Clamp(t / len, 0, 1)); double T(int x) => Math.Max(Live ? from : 0, len * Math.Clamp((double)x / Math.Max(1, Width - 1), 0, 1));
        public void Set(double p, double l) { int a = X(pos); bool same = l == len; pos = p; len = l; if (!same || X(pos) != a) Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left && len > 0) { drag = true; mouse = e.X; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseMove(MouseEventArgs e) { if (mouse != e.X) { mouse = e.X; Invalidate(); } base.OnMouseMove(e); }
        protected override void OnMouseUp(MouseEventArgs e) { if (drag && e.Button == MouseButtons.Left) { drag = false; pos = T(e.X); Invalidate(); Jump?.Invoke(pos); } base.OnMouseUp(e); }
        protected override void OnMouseLeave(EventArgs e) { mouse = -1; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics; g.Clear(Parent?.BackColor ?? Look.Bar); int h = S(5), y = mouse >= 0 ? Height - S(14) : (Height - h) / 2, x = drag ? Math.Clamp(mouse, 0, Width - 1) : X(pos), a = Live ? X(from) : 0; x = Math.Max(a, x);
            using (var b = new SolidBrush(Look.Hover)) g.FillRectangle(b, a, y, Width - a, h); using (var b = new SolidBrush(Look.Accent)) g.FillRectangle(b, a, y, x - a, h);
            // Nothing to go back to there, so it must not look like a bar.
            if (a > 0 && note != "" && mouse < 0) TextRenderer.DrawText(g, note, Font, new Rectangle(0, 0, a - S(8), Height), Color.Gray, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            if (mouse < 0 || len <= 0) return; g.FillRectangle(Brushes.White, Math.Clamp(mouse, a, Width - 1), y - S(2), Math.Max(1, S(2)), h + S(4));
            var t = Live ? "-" + Short(len - T(mouse)) + (mouse < X(from) ? "  (the earliest there is)" : "") : Vod.Clock(T(mouse)); int w = TextRenderer.MeasureText(g, t, Font).Width; TextRenderer.DrawText(g, t, Font, new Point(Math.Clamp(mouse - w / 2, 0, Math.Max(0, Width - w)), S(2)), Look.Ink);
        }
    }
}
