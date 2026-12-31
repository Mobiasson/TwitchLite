using System.Text.Json;
namespace TwitchLite;

/// Channel browser. Everything is fetched when opened and freed when closed.
public class BrowseForm : Form
{
    record Item(string Key, string Title, string Sub, string Image, bool Category, string UserId = "", double Watched = 0);
    public string Picked { get; private set; }
    readonly Auth auth; readonly CancellationTokenSource life = new(); CancellationTokenSource load = new();
    readonly ImageList pics = new() { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(256, 144) };
    readonly ListView list = new() { Dock = DockStyle.Fill, View = View.LargeIcon, MultiSelect = false, BorderStyle = BorderStyle.None, BackColor = Look.Page, ForeColor = Color.White, ShowItemToolTips = true, Activation = ItemActivation.OneClick };
    readonly FlowLayoutPanel bar = new() { Dock = DockStyle.Top, WrapContents = false, AutoSize = true, BackColor = Look.Bar };
    readonly TextBox find = new() { PlaceholderText = "Search live channels", BackColor = Color.FromArgb(45, 45, 50), ForeColor = Color.White }; readonly Label info = new() { AutoSize = true, ForeColor = Color.Gainsboro };
    readonly Btn more; string cursor = "", videosOf, userId; bool videos; readonly Settings s; Func<string, Task> source;

    /// With videosOf set it opens on that channel's past streams.
    public BrowseForm(Auth auth, Settings s = null, string channel = null, bool openVideos = false)
    {
        this.auth = auth; this.s = s ?? new(); videosOf = channel; Text = "Browse Twitch"; AutoScaleMode = AutoScaleMode.Dpi; Font = new Font("Segoe UI", 9.5f); BackColor = Look.Bar; ForeColor = Color.White; StartPosition = FormStartPosition.CenterParent; ShowInTaskbar = false; KeyPreview = true;
        int L(int v) => v * DeviceDpi / 96; ClientSize = new Size(L(1000), L(680));
        Btn B(string i, string t, Action f) => new(i, t, t, f); Look.Title(this); bar.Padding = new Padding(L(6), L(8), L(6), L(8)); find.BorderStyle = BorderStyle.None; info.Margin = new Padding(L(8), L(7), 0, 0);
        more = B("\uE710", "More", async () => await Fetch(source, false)); more.Visible = false;
        bar.Controls.AddRange(new Control[] { B("\uEB51", "Following", () => Start(Following)), B("\uE9D2", "Top channels", () => Start(a => Streams("streams?first=40", a))), B("\uE71D", "Categories", () => Start(Categories)), B("\uE714", "Videos", () => ShowVideos(MainForm.Channel(find.Text) ?? videosOf)), new Field(find, 230), more, info });
        find.KeyDown += (_, e) => { if (e.KeyCode != Keys.Enter) return; e.SuppressKeyPress = true; var q = find.Text.Trim(); if (videos) { if (MainForm.Channel(q) is { } c) ShowVideos(c); } else if (q != "") Start(a => Search(q, a)); };
        list.LargeImageList = pics; list.ItemActivate += (_, _) => Pick(); Controls.Add(list); Controls.Add(bar);
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        Shown += (_, _) => { if (openVideos) ShowVideos(videosOf); else Start(Following); }; FormClosed += (_, _) => { life.Cancel(); load.Cancel(); pics.Dispose(); };
    }
    void Pick()
    {
        if (list.SelectedItems.Count == 0) return; var i = (Item)list.SelectedItems[0].Tag;
        if (i.Category) Start(a => Streams("streams?first=40&game_id=" + Uri.EscapeDataString(i.Key), a)); else { Picked = i.Key; DialogResult = DialogResult.OK; }
    }
    void ShowVideos(string c)
    {
        videosOf = c; userId = null; Start(Videos); videos = true; find.PlaceholderText = "Channel name, then Enter"; find.Text = ""; Text = c == null ? "Videos" : "Videos from " + c;
        if (c == null) { load.Cancel(); more.Visible = false; info.Text = "Type a channel name and press Enter."; find.Focus(); }
    }
    async Task Videos(string after)
    {
        if (videosOf == null) return; var mine = load;
        if (userId == null) { var u = await Page("users?login=" + Uri.EscapeDataString(videosOf)); if (u.Length == 0) throw new Exception("there is no channel called " + videosOf + "."); userId = Auth.Text(u[0], "id"); }
        Show((await Page($"videos?user_id={userId}&first=30" + after)).Select(e =>
        {
            var id = Auth.Text(e, "id"); var seen = s.SeenAt(id); var day = DateTimeOffset.TryParse(Auth.Text(e, "created_at"), System.Globalization.CultureInfo.InvariantCulture, out var t) ? t.LocalDateTime.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture) : "";
            var kind = Auth.Text(e, "type") switch { "highlight" => ", highlight", "upload" => ", upload", _ => "" };
            return new Item("videos/" + id, $"{day} ({(seen > 0 ? Vod.Clock(seen) + " of " : "")}{Auth.Text(e, "duration")}{kind})", Auth.Text(e, "title"), Auth.Text(e, "thumbnail_url").Replace("%{width}", "320").Replace("%{height}", "180"), false, Watched: s.Finished(id) ? 1 : seen > 0 ? Math.Clamp(seen / Math.Max(1, Vod.Seconds(Auth.Text(e, "duration"))), .02, 1) : 0);
        }).ToList());
    }
    async void Start(Func<string, Task> f) { videos = false; find.PlaceholderText = "Search live channels"; Text = "Browse Twitch"; source = f; await Fetch(f, true); }
    async Task Fetch(Func<string, Task> f, bool fresh)
    {
        if (fresh) { load.Cancel(); load = CancellationTokenSource.CreateLinkedTokenSource(life.Token); list.Items.Clear(); pics.Images.Clear(); cursor = ""; }
        var mine = load; info.Text = "Loading…"; more.Visible = false;
        try { await f(cursor == "" ? "" : "&after=" + Uri.EscapeDataString(cursor)); if (mine == load && !IsDisposed) { more.Visible = cursor != ""; info.Text = list.Items.Count == 0 ? videos ? videosOf == null ? "Type a channel name and press Enter." : "No videos saved on this channel." : "Nothing live here right now." : ""; } }
        catch (OperationCanceledException) { }
        catch (Exception e) { if (mine == load && !IsDisposed) info.Text = "Could not load: " + e.Message; }
    }
    async Task<JsonElement[]> Page(string path)
    {
        var mine = load; var j = await auth.Get(path); mine.Token.ThrowIfCancellationRequested(); if (j == null) throw new Exception("Twitch did not accept the request.");
        cursor = j.Value.TryGetProperty("pagination", out var p) ? Auth.Text(p, "cursor") : ""; return j.Value.GetProperty("data").EnumerateArray().ToArray();
    }
    static Item Stream(JsonElement e) => new(Auth.Text(e, "user_login"), $"{Auth.Text(e, "user_name")} ({e.GetProperty("viewer_count").GetInt32():N0})", Auth.Text(e, "game_name") + "\n" + Auth.Text(e, "title"), Auth.Text(e, "thumbnail_url").Replace("{width}", "320").Replace("{height}", "180"), false, Auth.Text(e, "user_id"));
    async Task Streams(string path, string after) => Show((await Page(path + after)).Select(Stream).ToList());
    async Task Following(string after)
    {
        var mine = load; var l = (await Page($"streams/followed?first=100&user_id={auth.UserId}" + after)).Select(Stream).ToList();
        // Twitch has no "all my subscriptions" list, so each live followed channel is checked once per opening.
        using var gate = new SemaphoreSlim(8);
        var subs = await Task.WhenAll(l.Select(async i => { await gate.WaitAsync(); try { return await auth.Get($"subscriptions/user?broadcaster_id={i.UserId}&user_id={auth.UserId}") != null; } catch { return false; } finally { gate.Release(); } }));
        mine.Token.ThrowIfCancellationRequested();
        Show(l.Zip(subs).OrderByDescending(x => x.Second).Select(x => x.Second ? x.First with { Title = "★ " + x.First.Title } : x.First).ToList());
    }
    async Task Categories(string after) => Show((await Page("games/top?first=40" + after)).Select(e => new Item(Auth.Text(e, "id"), Auth.Text(e, "name"), "", Auth.Text(e, "box_art_url").Replace("{width}", "144").Replace("{height}", "192"), true)).ToList());
    async Task Search(string q, string after) => Show((await Page("search/channels?live_only=true&first=30&query=" + Uri.EscapeDataString(q) + after)).Select(e => new Item(Auth.Text(e, "broadcaster_login"), Auth.Text(e, "display_name"), Auth.Text(e, "game_name") + "\n" + Auth.Text(e, "title"), Auth.Text(e, "thumbnail_url"), false)).ToList());

    async void Show(List<Item> items)
    {
        var ct = load.Token; var rows = new List<ListViewItem>(); list.BeginUpdate();
        foreach (var i in items) { var v = new ListViewItem(i.Sub == "" ? i.Title : i.Title + "\n" + i.Sub.Split('\n')[0]) { Tag = i, ToolTipText = i.Sub }; rows.Add(v); list.Items.Add(v); }
        list.EndUpdate(); using var gate = new SemaphoreSlim(6);
        await Task.WhenAll(rows.Select(async v =>
        {
            await gate.WaitAsync();
            try
            {
                var item = (Item)v.Tag; var url = item.Image; bool pic = url.StartsWith("https://"); if (!pic && item.Watched == 0 || ct.IsCancellationRequested) return;
                byte[] data = null; if (pic) try { data = await Auth.Image(url); } catch when (item.Watched > 0) { } if (ct.IsCancellationRequested || IsDisposed) return;
                using var src = data == null ? new Bitmap(256, 144) : Image.FromStream(new MemoryStream(data)); using var b = new Bitmap(256, 144); double k = Math.Min(256.0 / src.Width, 144.0 / src.Height); int w = (int)(src.Width * k), h = (int)(src.Height * k);
                using (var g = Graphics.FromImage(b)) { g.Clear(list.BackColor); g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic; if (data == null) g.Clear(Look.Field); else g.DrawImage(src, (256 - w) / 2, (144 - h) / 2, w, h);
                    if (item.Watched > 0) { using var rest = new SolidBrush(Color.FromArgb(200, 70, 70, 78)); using var done = new SolidBrush(Look.Accent); g.FillRectangle(rest, 0, 138, 256, 6); g.FillRectangle(done, 0, 138, (int)Math.Round(256 * item.Watched), 6); } } // how far it was watched
                pics.Images.Add(b); v.ImageIndex = pics.Images.Count - 1;
            }
            catch { }
            finally { gate.Release(); }
        }));
    }
}
