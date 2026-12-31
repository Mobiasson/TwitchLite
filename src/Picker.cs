using System.Text.Json;
namespace TwitchLite;

public record Followed(string Login, string Name, bool Live, int Viewers, string Game, string Title);

/// The channel dropdown: followed channels (live first), a box to filter or type any channel. Fetched only when opened.
public class Picker : Form
{
    record Row(string Login, string Name, string Right, string Sub, bool Live, bool Action = false, bool Typed = false, bool Head = false);
    readonly TextBox find = new() { PlaceholderText = "Filter, or type any channel", BorderStyle = BorderStyle.None, MaxLength = 100 };
    readonly ListBox list = new() { Dock = DockStyle.Fill, DrawMode = DrawMode.OwnerDrawVariable, BorderStyle = BorderStyle.None, BackColor = Look.Page, ForeColor = Look.Ink, IntegralHeight = false };
    readonly Auth auth; readonly Settings s; readonly Action<string> pick; readonly Action logIn; readonly Font bold; public Action<string> Videos;
    static List<Followed> known = new(), extra = new(); // extra: most viewed channels that are not followed
    const int MostRows = 5; static bool looked; List<string> most = new();
    static DateTime when; static string whose; static List<(string Login, string Name)> all; string note = ""; int hover = -1; bool closing;
    // Streamer pictures, already cut round. Kept until the app closes, so each is fetched once.
    static readonly Dictionary<string, Bitmap> faces = new(); readonly HashSet<string> asked = new(); readonly List<string> todo = new(); readonly SemaphoreSlim gate = new(6);
    int L(int v) => v * DeviceDpi / 96;

    public Picker(Auth auth, Settings s, Action<string> pick, Action logIn)
    {
        this.auth = auth; this.s = s; this.pick = pick; this.logIn = logIn; Font = new Font("Segoe UI", 9.5f); bold = new Font(Font, FontStyle.Bold);
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.None; BackColor = Look.Field; Padding = new Padding(1); ClientSize = new Size(L(340), L(520));
        var top = new Panel { Dock = DockStyle.Top, Height = L(48), BackColor = Look.Bar, Padding = new Padding(L(8)) }; top.Controls.Add(new Field(find, 200) { Dock = DockStyle.Fill });
        list.ItemHeight = L(44); list.MeasureItem += (_, e) => e.ItemHeight = e.Index >= 0 && e.Index < list.Items.Count && ((Row)list.Items[e.Index]).Head ? L(28) : L(44); most = s.MostViewed(MostRows); Controls.Add(list); Controls.Add(top);
        find.TextChanged += (_, _) => Fill(); find.KeyDown += Keys_; list.KeyDown += Keys_;
        list.DrawItem += Draw; list.MouseClick += (_, e) => { int i = list.IndexFromPoint(e.Location); if (i >= 0) Choose(i); };
        list.MouseUp += (_, e) => { int i = list.IndexFromPoint(e.Location); if (e.Button == MouseButtons.Right && !closing && i >= 0 && i < list.Items.Count && ((Row)list.Items[i]) is { Login: not null } r && Vod.Parse(r.Login) == null) { Done(); Videos?.Invoke(r.Login); } }; // right-click: that channel's videos
        list.MouseMove += (_, e) => { int i = list.IndexFromPoint(e.Location); if (i != hover && i >= 0 && i < list.Items.Count && !((Row)list.Items[i]).Head) { hover = i; list.SelectedIndex = i; } };
        Deactivate += (_, _) => Done(); Shown += async (_, _) => { find.Focus(); await Refresh_(); }; FormClosed += (_, _) => bold.Dispose();
    }
    void Done() { if (closing) return; closing = true; BeginInvoke(Close); }
    void Choose(int i) { if (closing || i < 0 || i >= list.Items.Count) return; var r = (Row)list.Items[i]; if (r.Login == null && !r.Action) return; Done(); if (r.Action) logIn(); else pick(r.Login); }
    void Keys_(object o, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) Done(); else if (e.KeyCode == Keys.Enter) Choose(list.SelectedIndex);
        else if (e.KeyCode is Keys.Down or Keys.Up) { Step(e.KeyCode == Keys.Down ? 1 : -1); } else return;
        e.Handled = e.SuppressKeyPress = true;
    }
    void Step(int d) { int i = list.SelectedIndex + d; while (i >= 0 && i < list.Items.Count && ((Row)list.Items[i]).Head) i += d; if (i >= 0 && i < list.Items.Count) list.SelectedIndex = i; else if (d < 0) list.TopIndex = 0; }
    async Task Refresh_()
    {
        if (auth.Login != whose) { known = new(); extra = new(); looked = false; all = null; when = default; whose = auth.Login; }
        note = auth.Login != null && known.Count == 0 ? "Loading your channels…" : ""; Fill();
        if (auth.Login == null || DateTime.UtcNow - when < TimeSpan.FromSeconds(30)) return;
        try { var me = auth.Login; all ??= await AllFollowed(auth); var f = await Merge(auth, all); if (me != auth.Login) return; known = f; await Extra(); when = DateTime.UtcNow; note = known.Count == 0 ? "You don't follow any channels yet." : ""; }
        catch { note = known.Count == 0 ? "Could not load your channels. Close and open this list to retry." : ""; }
        if (!closing && !IsDisposed) Fill();
    }
    // Whether the most viewed channels that are not followed are live. If this fails, they are listed without it.
    async Task Extra()
    {
        var l = most.Where(m => known.All(k => k.Login != m)).ToList(); extra = new(); looked = false; if (l.Count == 0) return;
        try
        {
            if (await auth.Get("streams?" + string.Join("&", l.Select(x => "user_login=" + Uri.EscapeDataString(x)))) is not { } j) return;
            extra = j.GetProperty("data").EnumerateArray().Select(Live).ToList(); looked = true;
        }
        catch { }
    }
    static Followed Live(JsonElement e) => new(Auth.Text(e, "user_login"), Auth.Text(e, "user_name"), true, e.GetProperty("viewer_count").GetInt32(), Auth.Text(e, "game_name"), Auth.Text(e, "title"));
    static async Task<List<JsonElement>> Pages(Auth auth, string path, int max)
    {
        var l = new List<JsonElement>(); string after = "";
        for (int i = 0; i < max; i++)
        {
            var j = await auth.Get(path + after) ?? throw new Exception("no answer"); l.AddRange(j.GetProperty("data").EnumerateArray());
            var c = j.TryGetProperty("pagination", out var p) ? Auth.Text(p, "cursor") : ""; if (c == "") break; after = "&after=" + Uri.EscapeDataString(c);
        }
        return l;
    }
    public static async Task<List<(string, string)>> AllFollowed(Auth a) => (await Pages(a, "channels/followed?first=100&user_id=" + a.UserId, 10)).Select(e => (Auth.Text(e, "broadcaster_login"), Auth.Text(e, "broadcaster_name"))).ToList();
    public static async Task<List<Followed>> Merge(Auth a, List<(string Login, string Name)> all)
    {
        var live = (await Pages(a, "streams/followed?first=100&user_id=" + a.UserId, 5)).Select(Live).OrderByDescending(x => x.Viewers).ToList();
        var on = live.Select(x => x.Login).ToHashSet(); return live.Concat(all.Where(x => !on.Contains(x.Login)).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Select(x => new Followed(x.Login, x.Name, false, 0, "", ""))).ToList();
    }
    // Called while drawing, so only pictures for rows on screen are fetched. One that fails is tried again the next time the list opens.
    Bitmap Face(string login)
    {
        if (faces.TryGetValue(login, out var b) || auth.Login == null || !asked.Add(login)) return b;
        todo.Add(login); if (todo.Count == 1) BeginInvoke(LoadFaces); return null;
    }
    async void LoadFaces()
    {
        var l = todo.ToList(); todo.Clear();
        foreach (var part in l.Chunk(100))
            try
            {
                var j = await auth.Get("users?" + string.Join("&", part.Select(x => "login=" + Uri.EscapeDataString(x)))); if (j == null || closing) return;
                await Task.WhenAll(j.Value.GetProperty("data").EnumerateArray().ToArray().Select(e => LoadFace(Auth.Text(e, "login"), Auth.Text(e, "profile_image_url"))));
            }
            catch { }
    }
    async Task LoadFace(string login, string url)
    {
        if (!url.StartsWith("https://")) return; await gate.WaitAsync();
        try
        {
            if (closing) return; int d = L(32); byte[] data; var small = url.Replace("-300x300.", d > 70 ? "-150x150." : "-70x70.");
            try { data = await Auth.Image(small); } catch when (small != url) { data = await Auth.Image(url); }
            using var src = Image.FromStream(new MemoryStream(data)); using var fit = new Bitmap(d, d); var b = new Bitmap(d, d);
            using (var g = Graphics.FromImage(fit)) { g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic; g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality; g.DrawImage(src, 0, 0, d, d); }
            using (var g = Graphics.FromImage(b)) using (var tb = new TextureBrush(fit)) { g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias; g.FillEllipse(tb, 0, 0, d - 1, d - 1); }
            faces[login] = b; if (closing || IsDisposed) return;
            for (int i = 0; i < list.Items.Count; i++) if (((Row)list.Items[i]).Login == login) { var q = list.GetItemRectangle(i); if (q.IntersectsWith(list.ClientRectangle)) list.Invalidate(new Rectangle(q.X, q.Y, L(48), q.Height)); }
        }
        catch { }
        finally { gate.Release(); }
    }
    void Fill()
    {
        var q = find.Text.Trim(); var typed = MainForm.Channel(q); var rows = new List<Row>(); bool Hit(string a, string b) => q == "" || a.Contains(q, StringComparison.OrdinalIgnoreCase) || b.Contains(q, StringComparison.OrdinalIgnoreCase) || a == typed;
        Row Of(Followed f) => new(f.Login, f.Name, f.Live ? f.Viewers.ToString("N0") : "offline", f.Live ? f.Game : "", f.Live);
        // Most viewed first, the live ones at the top, then the followed channels that are not already there.
        foreach (var r in most.Select(m => (known.Find(k => k.Login == m) ?? extra.Find(k => k.Login == m)) is { } f ? Of(f) : new Row(m, m, looked ? "offline" : "", "", false)).OrderByDescending(r => r.Live)) if (Hit(r.Login, r.Name)) rows.Add(r);
        int split = rows.Count; foreach (var f in known) if (!most.Contains(f.Login) && Hit(f.Login, f.Name)) rows.Add(Of(f));
        if (q == "" && split > 0) { if (rows.Count > split) rows.Insert(split, new(null, "Followed", "", "", false, Head: true)); rows.Insert(0, new(null, "Most viewed", "", "", false, Head: true)); }
        if (known.Count == 0) foreach (var r in s.Recent) if (!most.Contains(r) && Hit(r, r)) rows.Add(new(r, r, "", "Watched recently", false));
        if (auth.Login == null && q == "") rows.Insert(0, auth.Saved ? new(null, "Connecting to Twitch…", "", "Your followed channels appear when it answers", false, true) : new(null, "Log in to see your followed channels", "", "One time only", false, true));
        if (note != "" && q == "") rows.Insert(0, new(null, note, "", "", false));
        int best = typed == null ? Math.Max(0, rows.FindIndex(r => !r.Head)) : rows.FindIndex(r => r.Login == typed); if (best < 0) best = rows.FindIndex(r => r.Login?.StartsWith(typed) == true);
        if (typed != null && rows.All(r => r.Login != typed)) rows.Add(new(typed, "Watch " + typed, "", "", false, Typed: true));
        if (Vod.Parse(q) != null) { rows.Clear(); rows.Add(new(q, "Watch this video", "", "", false, Typed: true)); best = 0; }
        list.BeginUpdate(); int keep = list.TopIndex; list.Items.Clear(); list.Items.AddRange(rows.ToArray()); hover = -1;
        if (rows.Count > 0) { list.SelectedIndex = best >= 0 ? best : rows.Count - 1; if (q == "") list.TopIndex = Math.Max(0, Math.Min(keep, rows.Count - 1)); }
        list.EndUpdate(); list.Invalidate();
    }
    void Draw(object o, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= list.Items.Count) return; var r = (Row)list.Items[e.Index]; var g = e.Graphics; var b = e.Bounds; bool on = (e.State & DrawItemState.Selected) != 0 && !r.Head;
        using (var back = new SolidBrush(on ? Look.Hover : Look.Page)) g.FillRectangle(back, b);
        const TextFormatFlags F = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter;
        if (r.Head) { TextRenderer.DrawText(g, r.Name, Font, new Rectangle(b.X + L(12), b.Y + L(4), b.Width - L(24), b.Height - L(4)), Look.Dim, F); return; }
        bool who = r.Login != null && !r.Typed; int d = L(32), x = b.X + (who ? L(50) : L(12)), rw = r.Right == "" ? 0 : L(88), h = r.Sub == "" ? b.Height : b.Height / 2; g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        if (who)
        {
            var at = new Rectangle(b.X + L(9), b.Y + (b.Height - d) / 2, d, d); var face = Face(r.Login);
            if (face != null) g.DrawImage(face, at); // until it arrives: the first letter on a plain circle
            else { using var disc = new SolidBrush(Look.Field); g.FillEllipse(disc, at.X, at.Y, d - 1, d - 1); TextRenderer.DrawText(g, r.Name[..1].ToUpperInvariant(), bold, at, Look.Dim, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding); }
        }
        TextRenderer.DrawText(g, r.Name, bold, new Rectangle(x, b.Y + (r.Sub == "" ? 0 : L(3)), b.Right - x - rw - L(8), h), r.Right == "offline" ? Look.Dim : Look.Ink, F);
        if (rw > 0) TextRenderer.DrawText(g, r.Right, Font, new Rectangle(b.Right - rw - L(8), b.Y, rw, b.Height), r.Live ? Look.Ink : Look.Dim, F | TextFormatFlags.Right);
        if (r.Live) { int w = TextRenderer.MeasureText(g, r.Right, Font, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width; using var dot = new SolidBrush(Color.FromArgb(255, 77, 92)); g.FillEllipse(dot, b.Right - L(8) - w - L(8), b.Y + (b.Height - L(8)) / 2, L(8), L(8)); }
        if (r.Sub != "") TextRenderer.DrawText(g, r.Sub, Font, new Rectangle(x, b.Y + b.Height / 2 - L(2), b.Right - x - rw - L(8), b.Height / 2), Look.Dim, F);
    }
}
