using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace TwitchLite;

public record Emote(string Id, int Start, int End);

public class ChatMessage
{
    public string Id = "", Login = "", Name = "", Text = "";
    public Color Color = Color.MediumPurple;
    public bool Action, System;
    public List<Emote> Emotes = new();
    // Layout is worked out once per width, not on every repaint.
    internal int LayoutWidth = -1, Height;
    internal List<(Rectangle R, string Text, Color Color, bool Bold, string EmoteId)> Runs;
}

public static class Irc
{
    static readonly Color[] Palette = { Color.Tomato, Color.CornflowerBlue, Color.MediumSeaGreen, Color.Orange,
        Color.Orchid, Color.Turquoise, Color.Gold, Color.HotPink };

    public static (Dictionary<string, string> Tags, string Prefix, string Cmd, string[] Args) Parse(string line)
    {
        var tags = new Dictionary<string, string>(); string prefix = "";
        if (line.StartsWith('@'))
        {
            int sp = line.IndexOf(' '); if (sp < 0) return (tags, "", "", Array.Empty<string>());
            foreach (var t in line[1..sp].Split(';')) { int e = t.IndexOf('='); if (e > 0) tags[t[..e]] = t[(e + 1)..]; }
            line = line[(sp + 1)..];
        }
        if (line.StartsWith(':'))
        {
            int sp = line.IndexOf(' '); if (sp < 0) return (tags, "", "", Array.Empty<string>());
            prefix = line[1..sp]; line = line[(sp + 1)..];
        }
        string trail = null; int c = line.IndexOf(" :");
        if (c >= 0) { trail = line[(c + 2)..]; line = line[..c]; }
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (trail != null) parts.Add(trail);
        return parts.Count == 0 ? (tags, prefix, "", Array.Empty<string>()) : (tags, prefix, parts[0], parts.Skip(1).ToArray());
    }

    public static ChatMessage ToMessage(Dictionary<string, string> tags, string prefix, string text)
    {
        var m = new ChatMessage { Login = prefix.Split('!')[0], Id = tags.GetValueOrDefault("id", "") };
        m.Name = tags.GetValueOrDefault("display-name", ""); if (m.Name == "") m.Name = m.Login;
        if (text.StartsWith("\u0001ACTION ")) { m.Action = true; text = text[8..].TrimEnd('\u0001'); }
        m.Text = text;
        m.Color = NameColor(tags.GetValueOrDefault("color", ""), m.Login);
        foreach (var part in tags.GetValueOrDefault("emotes", "").Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            int k = part.IndexOf(':'); if (k < 1) continue;
            string id = part[..k]; if (!Regex.IsMatch(id, "^[A-Za-z0-9_]+$")) continue;
            foreach (var r in part[(k + 1)..].Split(','))
            {
                var ab = r.Split('-');
                if (ab.Length == 2 && int.TryParse(ab[0], out int a) && int.TryParse(ab[1], out int b)) m.Emotes.Add(new(id, a, b));
            }
        }
        m.Emotes.Sort((x, y) => x.Start.CompareTo(y.Start));
        return m;
    }

    internal static Color NameColor(string hex, string login)
    {
        Color c;
        if (Regex.IsMatch(hex, "^#[0-9A-Fa-f]{6}$")) c = Color.FromArgb(255, Color.FromArgb(Convert.ToInt32(hex[1..], 16)));
        else { int h = 0; foreach (char ch in login) h = (h * 31 + ch) & 0x7fffffff; c = Palette[h % Palette.Length]; }
        // Dark names are unreadable on a dark background: lighten them.
        double lum = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
        if (lum < 110) { double t = (110 - lum) / 200; c = Color.FromArgb((int)(c.R + (255 - c.R) * t), (int)(c.G + (255 - c.G) * t), (int)(c.B + (255 - c.B) * t)); }
        return c;
    }
}

/// Reads chat over Twitch's plain chat connection. No login is needed to read.
public class ChatClient : IDisposable
{
    public event Action<ChatMessage> Message;
    public event Action<string> UserCleared, MessageDeleted, Room; public event Action AuthFailed;
    CancellationTokenSource cts = new(); StreamWriter writer; readonly SemaphoreSlim gate = new(1, 1);
    readonly string channel, login, token;
    public ChatClient(string channel, string login, string token) { this.channel = channel; this.login = login; this.token = token; _ = Task.Run(Run); }

    async Task Run()
    {
        var ct = cts.Token; int delay = 1; bool known = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var tcp = new TcpClient(); await tcp.ConnectAsync("irc.chat.twitch.tv", 6697, ct);
                using var ssl = new SslStream(tcp.GetStream()); await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "irc.chat.twitch.tv" }, ct);
                using var rd = new StreamReader(ssl, new UTF8Encoding(false));
                var wr = new StreamWriter(ssl, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\r\n" };
                bool auth = token != null;
                await wr.WriteLineAsync("CAP REQ :twitch.tv/tags twitch.tv/commands");
                if (auth) await wr.WriteLineAsync("PASS oauth:" + token);
                await wr.WriteLineAsync("NICK " + (auth ? login : "justinfan" + Random.Shared.Next(10000, 99999)));
                await wr.WriteLineAsync("JOIN #" + channel);
                writer = wr;
                while (true)
                {
                    // Twitch pings about every 5 minutes; silence for longer means the connection is dead.
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct); idle.CancelAfter(TimeSpan.FromMinutes(7));
                    var line = await rd.ReadLineAsync(idle.Token); if (line == null) break;
                    var (tags, prefix, cmd, args) = Irc.Parse(line);
                    if (cmd == "PING") await Send("PONG :" + (args.Length > 0 ? args[^1] : ""));
                    else if (cmd == "PRIVMSG" && args.Length > 1) Message?.Invoke(Irc.ToMessage(tags, prefix, args[^1]));
                    else if (cmd == "ROOMSTATE") { delay = 1; if (!known && tags.TryGetValue("room-id", out var room)) { known = true; Room?.Invoke(room); } }
                    else if (cmd == "CLEARCHAT") UserCleared?.Invoke(args.Length > 1 ? args[^1] : null);
                    else if (cmd == "CLEARMSG") MessageDeleted?.Invoke(tags.GetValueOrDefault("target-msg-id", ""));
                    else if (cmd == "NOTICE" && args.Length > 0) { Sys(args[^1]); if (auth && args[^1].StartsWith("Login authentication failed")) { AuthFailed?.Invoke(); return; } }
                    else if (cmd == "RECONNECT") break;
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            catch (OperationCanceledException) { return; }
            writer = null;
            try { await Task.Delay(TimeSpan.FromSeconds(delay), ct); } catch { return; }
            delay = Math.Min(delay * 2, 60);
        }
    }
    void Sys(string t) => Message?.Invoke(new ChatMessage { System = true, Text = t });
    async Task Send(string s) { await gate.WaitAsync(); try { if (writer != null) await writer.WriteLineAsync(s); } finally { gate.Release(); } }
    public async Task<bool> Say(string text)
    {
        if (writer == null || token == null) return false;
        try { await Send($"PRIVMSG #{channel} :" + text.Replace('\r', ' ').Replace('\n', ' ')); return true; } catch { return false; }
    }
    public void Dispose() => cts.Cancel();
}

/// Hand-drawn chat list. Repaints at most 4 times a second, and only when something changed.
public class ChatView : Control
{
    const int Max = 200;
    const TextFormatFlags F = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.PreserveGraphicsClipping;
    readonly List<ChatMessage> msgs = new(); readonly System.Windows.Forms.Timer tick = new() { Interval = 250 };
    readonly Dictionary<string, Image> emotes = new(); static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
    Font bold; int scroll, extraRun; Dictionary<string, string> extras = new();
    public ChatView()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Color.FromArgb(24, 24, 27); ForeColor = Color.FromArgb(230, 230, 235); Font = new Font(face, points);
        tick.Tick += (_, _) => { tick.Stop(); Invalidate(); };
    }
    // Right-click menu for the chat font. It stays open while trying fonts, and is only built when asked for.
    static readonly string[] Faces = { "Segoe UI", "Arial", "Bahnschrift", "Calibri", "Comic Sans MS", "Consolas", "Tahoma", "Trebuchet MS", "Verdana" };
    static readonly (string Name, float Points)[] Sizes = { ("Small", 8.5f), ("Normal", 9.5f), ("Large", 11f), ("Extra large", 13f) };
    string face = "Segoe UI"; float points = 9.5f; public string Face => face; public float Points => points; public event Action FontPicked;
    public void Use(string name, float size)
    {
        if (string.IsNullOrWhiteSpace(name)) name = "Segoe UI"; size = float.IsFinite(size) ? Math.Clamp(size, 7f, 24f) : 9.5f; if (name == face && size == points) return;
        // Windows may have rescaled the font for this screen, so change it in proportion.
        var f = new Font(name, Font.Size * size / points); face = name; points = size; scroll = 0; Font = f; Invalidate();
    }
    internal ContextMenuStrip FontMenu()
    {
        var m = new ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = true, BackColor = Look.Field, ForeColor = Look.Ink };
        var made = new List<Font>(); void Ticks() { foreach (var i in m.Items.OfType<ToolStripMenuItem>()) i.Checked = i.Tag is string n ? n == face : i.Tag is float p && p == points; }
        void Add(string text, object tag, Action go) { var i = new ToolStripMenuItem(text) { Tag = tag, ForeColor = Look.Ink }; if (tag is string n) { var f = new Font(n, 10f); made.Add(f); i.Font = f; } i.Click += (_, _) => { go(); Ticks(); FontPicked?.Invoke(); }; m.Items.Add(i); }
        foreach (var n in Faces) Add(n, n, () => Use(n, points)); m.Items.Add(new ToolStripSeparator());
        foreach (var (n, p) in Sizes) Add(n, p, () => Use(face, p)); m.Items.Add(new ToolStripSeparator());
        Add("Other font\u2026", null, () => { m.Close(); Other(); }); Ticks();
        m.Closing += (_, e) => e.Cancel = e.CloseReason == ToolStripDropDownCloseReason.ItemClicked;
        m.Closed += (_, _) => { if (IsHandleCreated) BeginInvoke(() => { m.Dispose(); foreach (var f in made) f.Dispose(); }); }; return m;
    }
    void Other()
    {
        using var now = new Font(face, points); using var d = new FontDialog { Font = now, ShowEffects = false, AllowVerticalFonts = false, FontMustExist = true, MinSize = 7, MaxSize = 24 };
        try { if (d.ShowDialog(FindForm()) == DialogResult.OK) Use(d.Font.Name, d.Font.SizeInPoints); } catch (ArgumentException) { } // a font type Windows can't draw here
    }
    protected override void OnMouseUp(MouseEventArgs e) { if (e.Button == MouseButtons.Right) FontMenu().Show(this, e.Location); base.OnMouseUp(e); }
    int S(int v) => v * DeviceDpi / 96;
    void Dirty() { if (Visible && !tick.Enabled) tick.Start(); }
    public int Count => msgs.Count;
    public void Add(ChatMessage m)
    {
        msgs.Add(m); if (scroll > 0) { using var g = CreateGraphics(); Layout(g, m); scroll += m.Height; }
        if (msgs.Count > Max) msgs.RemoveRange(0, msgs.Count - Max);
        Dirty();
    }
    public void Clear(string login) { if (login == null) { msgs.Clear(); scroll = 0; } else msgs.RemoveAll(m => m.Login == login); Dirty(); }
    public void Delete(string id) { if (id != "") msgs.RemoveAll(m => m.Id == id); Dirty(); }
    protected override void OnFontChanged(EventArgs e) { bold?.Dispose(); bold = new Font(Font, FontStyle.Bold); foreach (var m in msgs) m.LayoutWidth = -1; base.OnFontChanged(e); }
    protected override void OnMouseWheel(MouseEventArgs e) { scroll = Math.Clamp(scroll + e.Delta / 2, 0, Math.Max(0, msgs.Sum(m => m.Height) - Height / 2)); Invalidate(); }

    IEnumerable<(string Text, string Emote)> Words(ChatMessage m)
    {
        // Twitch counts emote positions in whole characters, so emoji count as one.
        var runes = m.Text.EnumerateRunes().ToArray(); int pos = 0;
        string Cut(int a, int b) { var sb = new StringBuilder(); for (int i = a; i < b; i++) sb.Append(runes[i].ToString()); return sb.ToString(); }
        foreach (var e in m.Emotes)
        {
            if (e.Start < pos || e.End >= runes.Length || e.End < e.Start) continue;
            foreach (var w in Cut(pos, e.Start).Split(' ', StringSplitOptions.RemoveEmptyEntries)) foreach (var x in Pieces(w)) yield return x;
            yield return (Cut(e.Start, e.End + 1), $"https://static-cdn.jtvnw.net/emoticons/v2/{e.Id}/static/dark/2.0"); pos = e.End + 1;
        }
        foreach (var w in Cut(pos, runes.Length).Split(' ', StringSplitOptions.RemoveEmptyEntries)) foreach (var x in Pieces(w)) yield return x;
    }
    // Turns a word into an extra emote, or splits emoji out of the text around them.
    IEnumerable<(string Text, string Emote)> Pieces(string w)
    {
        w = w.Replace("\U000E0000", ""); if (w == "") yield break; // invisible padding some chat tools add
        if (extras.TryGetValue(w, out var url)) { yield return (w, url); yield break; }
        if (w.All(c => c < 0x2000 && c != 0xA9 && c != 0xAE)) { yield return (w, null); yield break; }
        var text = new StringBuilder(); var it = StringInfo.GetTextElementEnumerator(w);
        while (it.MoveNext())
        {
            var c = it.GetTextElement(); var u = EmojiUrl(c);
            if (u == null) { text.Append(c); continue; }
            if (text.Length > 0) { yield return (text.ToString(), null); text.Clear(); }
            yield return (c, u);
        }
        if (text.Length > 0) yield return (text.ToString(), null);
    }
    public static string EmojiUrl(string c)
    {
        var r = c.EnumerateRunes().Select(x => x.Value).ToList();
        bool yes = r.Any(v => v is >= 0x1F000 and <= 0x1FAFF or 0xFE0F or 0x20E3) || "\u231A\u231B\u23E9\u23EA\u23EB\u23EC\u23F0\u23F3\u25FD\u25FE\u2614\u2615\u267F\u2693\u26A1\u26AA\u26AB\u26BD\u26BE\u26C4\u26C5\u26CE\u26D4\u26EA\u26F2\u26F3\u26F5\u26FA\u26FD\u2705\u270A\u270B\u2728\u274C\u274E\u2753\u2754\u2755\u2757\u2795\u2796\u2797\u27B0\u27BF\u2B1B\u2B1C\u2B50\u2B55".Contains(c[0]) || r[0] is >= 0x2648 and <= 0x2653;
        if (!yes) return null; if (!r.Contains(0x200D)) r.RemoveAll(v => v == 0xFE0F);
        return "https://cdn.jsdelivr.net/gh/jdecked/twemoji@15.1.0/assets/72x72/" + string.Join("-", r.Select(v => v.ToString("x"))) + ".png";
    }
    /// 7TV, BTTV and FFZ emotes for this channel: three small sites, asked once when a channel opens. Shown as still pictures.
    public async Task LoadExtras(string room)
    {
        if (!Regex.IsMatch(room, "^[0-9]+$")) return; int mine = ++extraRun;
        var found = await Task.Run(async () =>
        {
            async Task<Dictionary<string, string>> Site(params (string Url, Action<JsonElement, Dictionary<string, string>> Read)[] parts)
            {
                var d = new Dictionary<string, string>();
                foreach (var (url, read) in parts) try { using var s = await http.GetStreamAsync(url); using var j = await JsonDocument.ParseAsync(s); read(j.RootElement, d); } catch { }
                return d;
            }
            static void Ffz(JsonElement j, Dictionary<string, string> d) { foreach (var set in j.GetProperty("sets").EnumerateObject()) foreach (var e in set.Value.GetProperty("emoticons").EnumerateArray()) { var u = e.GetProperty("urls"); d[e.GetProperty("name").GetString()] = (u.TryGetProperty("2", out var two) ? two : u.GetProperty("1")).GetString(); } }
            static void Bttv(JsonElement a, Dictionary<string, string> d) { foreach (var e in a.EnumerateArray()) d[e.GetProperty("code").GetString()] = $"https://cdn.betterttv.net/emote/{e.GetProperty("id").GetString()}/2x.png"; }
            static void Seven(JsonElement a, Dictionary<string, string> d) { if (a.TryGetProperty("emotes", out var l) && l.ValueKind == JsonValueKind.Array) foreach (var e in l.EnumerateArray()) { var x = e.GetProperty("data"); d[e.GetProperty("name").GetString()] = $"https://cdn.7tv.app/emote/{e.GetProperty("id").GetString()}/{(x.GetProperty("animated").GetBoolean() ? "2x_static" : "2x")}.png"; } }
            var all = await Task.WhenAll(
                Site(("https://api.frankerfacez.com/v1/set/global", Ffz), ("https://api.frankerfacez.com/v1/room/id/" + room, Ffz)),
                Site(("https://api.betterttv.net/3/cached/emotes/global", Bttv), ("https://api.betterttv.net/3/cached/users/twitch/" + room, (j, d) => { Bttv(j.GetProperty("sharedEmotes"), d); Bttv(j.GetProperty("channelEmotes"), d); })),
                Site(("https://7tv.io/v3/emote-sets/global", Seven), ("https://7tv.io/v3/users/twitch/" + room, (j, d) => Seven(j.GetProperty("emote_set"), d))));
            var r = new Dictionary<string, string>(); foreach (var d in all) foreach (var (k, v) in d) if (v != null && v.StartsWith("https://")) r[k] = v; return r;
        });
        if (mine != extraRun || IsDisposed) return; extras = found; foreach (var m in msgs) m.LayoutWidth = -1; Dirty();
    }
    public void ForgetExtras() { extraRun++; extras = new(); }
    public int Extras => extras.Count;
    new void Layout(Graphics g, ChatMessage m)
    {
        if (m.LayoutWidth == Width) return;
        int pad = S(8), right = Width - pad, x = pad, line = Font.Height + S(3), y = S(2), em = S(22), space = S(4); int rowH = line;
        m.Runs = new();
        void Put(string t, Color c, bool b, string emote)
        {
            int w = emote != null && emotes.TryGetValue(emote, out var im) && im != null ? em * im.Width / Math.Max(1, im.Height)
                : TextRenderer.MeasureText(g, t, b ? bold : Font, new Size(int.MaxValue, line), F).Width;
            if (x + w > right && x > pad) { x = pad; y += rowH; rowH = line; }
            while (emote == null && w > right - pad && t.Length > 1)
            {
                int n = Math.Clamp(t.Length * (right - pad) / w, 1, t.Length - 1); if (char.IsHighSurrogate(t[n - 1]) && n < t.Length - 1) n++;
                m.Runs.Add((new Rectangle(x, y, right - pad, line), t[..n], c, b, null)); t = t[n..]; y += rowH;
                w = TextRenderer.MeasureText(g, t, b ? bold : Font, new Size(int.MaxValue, line), F).Width;
            }
            if (emote != null) rowH = Math.Max(rowH, em + S(2));
            m.Runs.Add((new Rectangle(x, emote != null ? y + Math.Max(0, (line - em) / 2) : y, w, emote != null ? em : line), t, c, b, emote)); x += w + space;
        }
        if (!m.System) Put(m.Name + (m.Action ? "" : ":"), m.Color, true, null);
        foreach (var (t, e) in Words(m)) { if (e != null) Load(e); Put(t, m.System ? Color.Gray : m.Action ? m.Color : ForeColor, false, e); }
        m.Height = y + rowH + S(2); m.LayoutWidth = Width;
    }
    async void Load(string id)
    {
        if (emotes.ContainsKey(id)) return;
        if (emotes.Count > 400) { foreach (var i in emotes.Values) i?.Dispose(); emotes.Clear(); foreach (var m in msgs) m.LayoutWidth = -1; }
        emotes[id] = null;
        try
        {
            var data = await http.GetByteArrayAsync(id);
            using var src = Image.FromStream(new MemoryStream(data)); int h = S(22);
            // Scale once here, so painting is a plain copy.
            var bmp = new Bitmap(Math.Max(1, h * src.Width / src.Height), h);
            using (var g = Graphics.FromImage(bmp)) { g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic; g.DrawImage(src, 0, 0, bmp.Width, bmp.Height); }
            if (IsDisposed) { bmp.Dispose(); return; }
            emotes[id] = bmp; foreach (var m in msgs) if (m.Runs?.Any(r => r.EmoteId == id) == true) m.LayoutWidth = -1;
            Dirty();
        }
        catch { }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(BackColor); int y = Height - S(4) + scroll;
        for (int i = msgs.Count - 1; i >= 0 && y > 0; i--)
        {
            var m = msgs[i]; Layout(g, m); y -= m.Height; if (y > Height) continue;
            foreach (var r in m.Runs)
            {
                var rc = r.R; rc.Offset(0, y);
                if (r.EmoteId != null && emotes.TryGetValue(r.EmoteId, out var im) && im != null) g.DrawImageUnscaled(im, rc.Location);
                else TextRenderer.DrawText(g, r.Text, r.Bold ? bold : Font, rc, r.Color, F);
            }
        }
        if (scroll > 0) TextRenderer.DrawText(g, "Scrolled up: scroll down for the newest chat", Font, new Rectangle(0, Height - S(24), Width, S(24)), Color.White, Color.FromArgb(100, 65, 165), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
    protected override void Dispose(bool d) { if (d) { tick.Dispose(); bold?.Dispose(); foreach (var i in emotes.Values) i?.Dispose(); } base.Dispose(d); }
}
