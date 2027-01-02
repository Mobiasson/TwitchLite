using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
namespace TwitchLite;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize(); Application.SetColorMode(SystemColorMode.Dark); var error = Files.Prepare();
        if (error != null) { MessageBox.Show("TwitchLite could not unpack its player files:\n" + error, "TwitchLite"); return; }
        Application.Run(new MainForm(args));
    }
}

public class MainForm : Form
{
    readonly Settings s = Settings.Load(); readonly Auth auth; readonly Player player; ChatClient chat; Replay replay;
    readonly Panel video = new() { Dock = DockStyle.Fill, BackColor = Color.Black }, side = new() { Dock = DockStyle.Right };
    readonly Panel bar = new() { Dock = DockStyle.Top }, sayBox = new() { Dock = DockStyle.Bottom };
    readonly ChatView view = new() { Dock = DockStyle.Fill }; readonly TextBox say = new() { MaxLength = 500, PlaceholderText = "Send a message", BorderStyle = BorderStyle.FixedSingle };
    readonly SeekBar seek = new() { Dock = DockStyle.Bottom, Visible = false }; string vod; string vodBy; string liveOf; // the live channel, while its own recording is shown because of rewinding
    (string Id, DateTime Start)? rec; string recOf; bool? recKnown; DateTime recAsked;
    DateTime marked; readonly System.Windows.Forms.Timer beat = new() { Interval = 1000 };
    readonly Btn channel; Picker picker; DateTime pickerClosed;
    readonly Label status = new() { Dock = DockStyle.Bottom, ForeColor = Color.Gainsboro, BackColor = Look.Bar, TextAlign = ContentAlignment.MiddleCenter, Visible = false };
    readonly Btn quality, chatBtn, login, mute, pin; readonly Slider volume = new();
    Rectangle wasAt; bool full, wasMax, minimized, cursorHidden, connecting; string current = ""; DateTime renewed; Point lastMouse;
    readonly System.Windows.Forms.Timer minute = new() { Interval = 60000 };
    readonly System.Windows.Forms.Timer settle = new() { Interval = 400 }, idle = new() { Interval = 2500 };
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr p, IntPtr a, string c, string t);
    [DllImport("user32")] static extern bool EnableWindow(IntPtr h, bool on);

    public MainForm(string[] args)
    {
        Text = "TwitchLite"; AutoScaleMode = AutoScaleMode.Dpi; BackColor = Look.Bar; ForeColor = Color.White; Font = new Font("Segoe UI", 9f); KeyPreview = true;
        ClientSize = new Size(L(1280), L(640)); MinimumSize = new Size(L(960), L(400)); StartPosition = FormStartPosition.CenterScreen;
        if (s.Bounds is { Length: 4 } b && Screen.AllScreens.Any(x => x.WorkingArea.IntersectsWith(new Rectangle(b[0], b[1], b[2], b[3])))) { StartPosition = FormStartPosition.Manual; Bounds = new(b[0], b[1], b[2], b[3]); }
        auth = new Auth(s); s.StartCounting(); minute.Tick += (_, _) => CountMinute(); minute.Start();
        bar.Height = L(48); bar.BackColor = side.BackColor = Look.Bar; side.Width = L(330); status.Height = L(30);
        quality = new Btn("\uE7B3", "", "Picture quality: Best, or Light to spare the graphics card", () => { s.Light = !s.Light; Labels(); player.ApplyQuality(); s.Save(); });
        chatBtn = new Btn("\uE8BD", "", "Show or hide chat (right-click the chat to change its font)", () => { s.Chat = !s.Chat; Labels(); s.Save(); JoinChat(); });
        pin = new Btn("\uE718", "", "", TogglePin); TopMost = s.OnTop;
        mute = new Btn("\uE767", "", "Mute (Ctrl+M)", ToggleMute); login = new Btn("\uE77B", "Log in", "Log in with Twitch", LoginClick);
        volume.Size = new Size(L(110), L(32)); volume.Value = Math.Clamp(s.Volume, 0, 100); volume.Changed += async () => { s.Volume = volume.Value; await player.Command("set_property", "volume", s.Volume); };
        FlowLayoutPanel Group(DockStyle d, params Control[] c) { var g = new FlowLayoutPanel { Dock = d, AutoSize = true, WrapContents = false, BackColor = Look.Bar, Padding = new Padding(L(6), L(8), L(6), 0) }; g.Controls.AddRange(c); return g; }
        channel = new Btn("", "Choose a channel", "Your followed channels, or type any channel", OpenPicker, false, 230); say.BorderStyle = BorderStyle.None;
        bar.Controls.Add(Group(DockStyle.Left, channel, new Btn("\uE71D", "Browse", "Followed, top channels, categories and search", async () => await Browse()), new Btn("\uE714", "Videos", "Past streams from this channel, or any other", async () => await Browse(true))));
        bar.Controls.Add(Group(DockStyle.Right, mute, volume, quality, chatBtn, pin, new Btn("\uE740", "", "Full screen (F11)", () => Fullscreen(true)), login));
        sayBox.BackColor = view.BackColor = Look.Page; sayBox.Height = L(48); sayBox.Padding = new Padding(L(8)); sayBox.Controls.Add(new Field(say, 200) { Dock = DockStyle.Fill }); sayBox.Visible = false;
        side.Controls.Add(view); side.Controls.Add(sayBox); Controls.Add(video); Controls.Add(seek); Controls.Add(status); Controls.Add(side); Controls.Add(bar); Look.Title(this);
        player = new Player(video.Handle, s) { Muted = args.Contains("--muted") };
        player.Status += t => Ui(() => { status.Text = t ?? ""; status.Visible = t != null; });
        player.VideoSize += (w, h) => Ui(() => { if (vod == null) FindRecording(); Text = vod != null ? VodTitle : $"{current} ({w}x{h}) - TwitchLite"; Hook(); settle.Start(); });
        seek.Height = L(44); seek.PlayPause += async () => await player.PauseVod(); seek.Jump += async t => await player.Jump(t); seek.Back += GoBack; seek.Moved = () => { if (full || Over) { ShowCursor(); idle.Start(); } };
        player.VodFound += v => Ui(() => { if (vod != v.Id) return; if (liveOf == null) vodBy = Channel(v.Author); channel.Text = v.Author == "" ? "Video" : v.Author; Text = VodTitle = (v.Author + ": " + v.Title).Trim(' ', ':') + " - TwitchLite"; });
        player.VodGone += id => Ui(() => { if (s.LastVod == id) { s.LastVod = ""; s.Save(); } }); // don't try it again at every start
        player.Progress += (p, l, paused) => Ui(() => { if (vod == null) return; if (liveOf != null) ShowBehind(p, paused); else seek.Set(p, l, paused); replay?.At(p, paused); if (paused || DateTime.UtcNow - marked > TimeSpan.FromMinutes(1)) Mark(); });
        player.Live += (behind, back, paused, isBehind) => Ui(() => { if (vod == null && player.IsLive) seek.SetLive(behind, back, paused, isBehind, recKnown == null ? null : rec is { } r ? Elapsed(r.Start) : 0); });
        player.Before += b => Ui(() => { if (vod == null && rec is { } r) WatchVod(r.Id, Math.Max(0, Elapsed(r.Start) - b), false, current); });
        beat.Tick += async (_, _) => { if (vod == null && !seek.Visible && !player.Behind) { beat.Stop(); return; } if (WindowState != FormWindowState.Minimized || DateTime.UtcNow.Second % 10 == 0) await player.Poll(); };
        say.KeyDown += async (_, e) => { if (e.KeyCode != Keys.Enter) return; e.SuppressKeyPress = true; await SayIt(); };
        settle.Tick += (_, _) => { settle.Stop(); Hook(); }; video.SizeChanged += (_, _) => { settle.Stop(); settle.Start(); if (Over && seek.Visible) PlaceSeek(); };
        video.DoubleClick += (_, _) => Fullscreen(!full); video.Click += (_, _) => ActiveControl = null;
        idle.Tick += (_, _) => { idle.Stop(); if ((full || Over) && seek.Visible) { if (seek.Bounds.Contains(PointToClient(Cursor.Position))) { idle.Start(); return; } seek.Visible = false; } if (full && !cursorHidden) { Cursor.Hide(); cursorHidden = true; } };
        video.MouseMove += (_, e) => { if (e.Location == lastMouse) return; lastMouse = e.Location; ShowCursor(); if (full) idle.Start(); }; video.MouseLeave += (_, _) => { ShowCursor(); if (Over && seek.Visible) idle.Start(); };
        view.Use(s.ChatFont, s.ChatSize); view.FontPicked += () => { s.ChatFont = view.Face; s.ChatSize = view.Points; s.Save(); };
        Labels();
        Shown += async (_, _) =>
        {
            var a = args.FirstOrDefault(x => !x.StartsWith("--")); if (a != null) Watch(a); else if (!string.IsNullOrEmpty(s.LastVod) && !s.Finished(s.LastVod)) WatchVod(s.LastVod, null, false); // carry on where the app was closed
            await Connect();
        };
        FormClosing += (_, _) => { if (!full) { var r = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds; s.Bounds = new[] { r.X, r.Y, r.Width, r.Height }; } Mark(); s.Save(); chat?.Dispose(); replay?.Dispose(); player.Dispose(); };
    }
    int L(int v) => v * DeviceDpi / 96;
    string VodTitle = "";
    void CountMinute() { if (!player.Showing || current == "") return; s.Watched(vod != null ? vodBy : current, 1); s.Save(); }
    void Mark() { if (vod == null || player.Where is not { } w || w.Id != vod || w.Len <= 0) return; /* still loading: the place saved before stays */ marked = DateTime.UtcNow; var old = s.SeenAt(vod); s.Mark(w.Id, w.Pos, w.Len); if (s.SeenAt(vod) != old) s.Save(); }
    void ShowCursor() { idle.Stop(); if (full && !Over && !seek.Visible) { PlaceSeek(); seek.Visible = true; } if (liveOf != null || vod == null && player?.IsLive == true) { LiveBar(); } if (cursorHidden) { Cursor.Show(); cursorHidden = false; } }
    // The bar for a live stream lies over the picture while the mouse moves there or a key is used. Nothing is asked or drawn for it otherwise.
    void LiveBar() { if (!seek.Visible) { PlaceSeek(); seek.Visible = true; _ = player.Poll(); } FindRecording(); beat.Start(); idle.Stop(); idle.Start(); }
    /// The bar lies over the picture: live, or a live stream's own recording.
    bool Over => vod == null || liveOf != null;
    // Rewinding further than the memory reaches opens the recording Twitch makes of the stream. It runs a few seconds after live, measured on 5 streams: what is live now is at about this second of it.
    static double Elapsed(DateTime start) => Math.Max(0, (DateTime.UtcNow - start).TotalSeconds - 5);
    void ShowBehind(double pos, bool paused) { if (rec is { } r) { double e = Elapsed(r.Start); seek.SetLive(Math.Max(0, e - pos), 0, paused, true, e); } }
    void GoBack(double behind)
    {
        if (liveOf == null) { _ = player.Back(behind); return; }
        if (behind < 15 || rec is not { } r) Watch(liveOf); else _ = player.Jump(Math.Max(0, Elapsed(r.Start) - behind));
    }
    async void FindRecording()
    {
        if (vod != null || current == "" || recOf == current && DateTime.UtcNow - recAsked < TimeSpan.FromMinutes(rec == null ? 2 : 10)) return; // a stream can end and start again, with a new recording
        var c = current; if (recOf != c) { rec = null; recKnown = null; player.Recorded = false; } recOf = c; recAsked = DateTime.UtcNow;
        for (int i = 0; i < 3; i++)
        {
            try { var f = await Vod.OfLive(c, default); if (recOf != c || vod != null) return; rec = f; recKnown = f != null; player.Recorded = f != null; return; } catch (Exception) { }
            await Task.Delay(1500); if (IsDisposed || recOf != c || vod != null) return;
        }
        recAsked = default; // no answer: ask again the next time the bar is used
    }
    // Lets clicks fall through the video to this window, so F11, Esc and double-click always work.
    void Hook() { for (var h = FindWindowEx(video.Handle, 0, null, null); h != 0; h = FindWindowEx(video.Handle, h, null, null)) EnableWindow(h, false); }
    void Ui(Action a) { if (IsHandleCreated && !IsDisposed) try { BeginInvoke(a); } catch (InvalidOperationException) { } }
    // Every window this one opens needs the same TopMost. Otherwise it opens behind the pinned main window, which then waits for it and looks frozen.
    void TogglePin() { TopMost = s.OnTop = !s.OnTop; Labels(); s.Save(); }
    void Labels() { pin.On = s.OnTop; pin.Tip = s.OnTop ? "Always on top is on. Click to turn it off (Ctrl+T)" : "Always on top: keep TwitchLite above other windows (Ctrl+T)"; quality.Text = s.Light ? "Light" : "Best"; side.Visible = s.Chat && !full; mute.Glyph = player?.Muted == true ? "\uE74F" : "\uE767"; }
    async void ToggleMute() { player.Muted = !player.Muted; Labels(); await player.Command("set_property", "mute", player.Muted); }

    public static string Channel(string t)
    {
        t = (t ?? "").Trim(); var m = Regex.Match(t, @"twitch\.tv/([A-Za-z0-9_]+)", RegexOptions.IgnoreCase); if (m.Success) t = m.Groups[1].Value; else t = t.Split(' ')[0];
        return Regex.IsMatch(t, "^[A-Za-z0-9_]{2,25}$") && t.ToLowerInvariant() is not ("videos" or "directory" or "settings") ? t.ToLowerInvariant() : null;
    }
    void OpenPicker()
    {
        if (picker != null || DateTime.UtcNow - pickerClosed < TimeSpan.FromMilliseconds(250)) return; // the click that closed it
        picker = new Picker(auth, s, Watch, LoginClick) { TopMost = TopMost, Videos = c => BeginInvoke(async () => await Browse(true, c)) }; picker.Location = channel.PointToScreen(new Point(0, channel.Height + L(4))); picker.FormClosed += (_, _) => { picker = null; pickerClosed = DateTime.UtcNow; }; picker.Show(this);
    }
    internal void Watch(string t) => Watch(t, false);
    void Watch(string t, bool again)
    {
        if (Vod.Parse(t) is { } v) { WatchVod(v.Id, v.At, again); return; }
        var c = Channel(t); if (c != null && c == current && !again) return; if (c == null) { status.Text = "Type a channel name, or paste a twitch.tv link."; status.Visible = true; return; }
        Mark(); vod = liveOf = null; beat.Stop(); seek.Visible = false; seek.SetLive(0, 0, false, false); Labels();
        s.LastVod = ""; current = s.Channel = c; Text = c + " - TwitchLite"; s.Recent.Remove(c); s.Recent.Insert(0, c); if (s.Recent.Count > 12) s.Recent.RemoveRange(12, s.Recent.Count - 12); s.Save();
        channel.Text = c; player.Play(c); JoinChat(); video.Focus();
    }
    void WatchVod(string id, double? at, bool again, string of = null)
    {
        if (vod == id && !again) { if (at != null) _ = player.Jump(at.Value); return; }
        Mark(); vod = id; liveOf = of; s.LastVod = of == null ? id : ""; s.Save(); vodBy = of; current = "videos/" + id; Text = VodTitle = "Video - TwitchLite"; channel.Text = of ?? "Video"; marked = DateTime.UtcNow; if (of == null) seek.Set(0, 0, false); else ShowBehind(at ?? 0, false);
        player.PlayVod(id, at ?? s.SeenAt(id)); JoinChat(); Labels(); PlaceSeek(); seek.Visible = true; beat.Start(); video.Focus(); if (full || Over) idle.Start();
    }
    // Below the picture for videos. In full screen, and always for live streams, it lies over the picture, and only while the mouse moves.
    void PlaceSeek()
    {
        if (!full && !Over) { seek.Dock = DockStyle.Bottom; Controls.SetChildIndex(seek, Controls.GetChildIndex(video) + 1); return; }
        seek.Dock = DockStyle.None; var r = full ? ClientRectangle : video.Bounds; seek.SetBounds(r.X, r.Bottom - seek.Height, r.Width, seek.Height); seek.BringToFront();
    }
    void JoinChat()
    {
        chat?.Dispose(); chat = null; replay?.Dispose(); replay = null; view.Clear(null); view.ForgetExtras(); sayBox.Visible = auth.Login != null && vod == null; if (auth.Login == null && !auth.Saved) { login.Text = "Log in"; login.Tip = "Log in with Twitch"; } if (!s.Chat || current == "") return; if (vod != null) { ReplayChat(); return; }
        var n = chat = new ChatClient(current, auth.Login, auth.Token);
        n.Room += r => Ui(async () => { if (chat == n) await view.LoadExtras(r); }); n.AuthFailed += () => Ui(async () => { if (chat == n) await Renew(); });
        n.Message += m => Ui(() => { if (chat == n) view.Add(m); }); n.UserCleared += u => Ui(() => { if (chat == n) view.Clear(u); }); n.MessageDeleted += i => Ui(() => { if (chat == n) view.Delete(i); });
    }
    // The old chat of a video, following the position the player reports.
    void ReplayChat()
    {
        var n = replay = new Replay(vod); n.Room += async r => { if (replay == n) await view.LoadExtras(r); };
        n.Messages += (l, again) => { if (replay != n) return; if (again) view.Clear(null); foreach (var m in l) view.Add(m); };
        if (player.Where is { } w && w.Id == vod) n.At(w.Pos, true); // chat switched on while paused: no report is coming
    }
    // Chat refused the login: renew it, and read along without it until that works.
    async Task Renew()
    {
        if (DateTime.UtcNow - renewed < TimeSpan.FromMinutes(2)) await Task.Delay(120000); if (IsDisposed) return; renewed = DateTime.UtcNow;
        auth.Forget(); JoinChat(); await Connect();
    }
    // Picks up the saved login. If Twitch or the internet is down, keeps trying quietly, less and less often.
    async Task Connect()
    {
        if (connecting) return; connecting = true;
        try
        {
            for (int wait = 10; !IsDisposed && auth.Login == null; wait = Math.Min(wait * 2, 600))
            {
                if (await auth.Restore()) { if (IsDisposed) return; LoggedIn(); if (current != "") JoinChat(); return; }
                if (!auth.Saved) { Labels(); return; }
                login.Text = "Reconnecting"; login.Tip = "Your login is saved. Waiting for Twitch to answer."; await Task.Delay(wait * 1000);
            }
        }
        finally { connecting = false; }
    }
    async Task SayIt()
    {
        var t = say.Text.Trim(); if (t == "" || chat == null) return;
        if (await chat.Say(t)) { say.Clear(); view.Add(new ChatMessage { Login = auth.Login, Name = auth.Login, Text = t }); } else view.Add(new ChatMessage { System = true, Text = "Not sent: chat is not connected." });
    }
    async Task Browse(bool videos = false, string of = null)
    {
        if (auth.Login == null) { LoginClick(); if (auth.Login == null) return; }
        Mark(); using var f = new BrowseForm(auth, s, of ?? (vod != null ? vodBy : current == "" ? null : current), videos) { TopMost = TopMost }; if (f.ShowDialog(this) == DialogResult.OK) Watch(f.Picked);
        await Task.CompletedTask;
    }
    protected override async void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e); if (player == null) return; if (full && seek.Visible) PlaceSeek(); bool min = WindowState == FormWindowState.Minimized;
        if (min != minimized) { minimized = min; if (min && player.Behind) return; /* what is in memory would lose its picture */ await player.Command("set_property", "vid", min ? "no" : "auto"); if (!min) settle.Start(); } // minimized: sound only
    }
    void Fullscreen(bool on)
    {
        if (full == on) return; full = on; ShowCursor(); SuspendLayout(); bar.Visible = !on; Labels();
        if (on) { wasMax = WindowState == FormWindowState.Maximized; wasAt = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds; WindowState = FormWindowState.Normal; FormBorderStyle = FormBorderStyle.None; WindowState = FormWindowState.Maximized; }
        else { WindowState = FormWindowState.Normal; FormBorderStyle = FormBorderStyle.Sizable; Bounds = wasAt; if (wasMax) WindowState = FormWindowState.Maximized; } // Windows would otherwise make it a little smaller each time
        PlaceSeek(); seek.Visible = !Over; if (on && vod != null) idle.Start(); ResumeLayout();
    }
    protected override bool ProcessCmdKey(ref Message m, Keys k)
    {
        if (k == Keys.F11) { Fullscreen(!full); return true; }
        if (k == Keys.Escape && full) { Fullscreen(false); return true; }
        if (k == Keys.F5 && current != "") { Watch(liveOf ?? current, true); return true; }
        if ((vod != null || player.IsLive) && !say.Focused)
        {
            if (Over)
            {
                if (k is Keys.Left or Keys.Right or Keys.Space or Keys.End or Keys.Home or (Keys.Control | Keys.Left) or (Keys.Control | Keys.Right)) LiveBar();
                if (k == Keys.End) { GoBack(0); return true; } if (k == Keys.Home) { GoBack(1e7); return true; }
                if (liveOf != null && (k is Keys.Right or (Keys.Control | Keys.Right)) && rec is { } r && player.Where is { } at && at.Pos + (k == Keys.Right ? 10 : 300) > Elapsed(r.Start) - 15) { GoBack(0); return true; }
            }
            double by = k switch { Keys.Left => -10, Keys.Right => 10, Keys.Control | Keys.Left => -300, Keys.Control | Keys.Right => 300, _ => 0 };
            if (by != 0) { _ = player.Skip(by); return true; } if (k == Keys.Space) { _ = player.PauseVod(); return true; }
        }
        if (k == (Keys.Control | Keys.T)) { TogglePin(); return true; }
        if (k == (Keys.Control | Keys.M)) { ToggleMute(); return true; }
        return base.ProcessCmdKey(ref m, k);
    }
    void LoggedIn() { login.Text = auth.Login; login.Tip = "Log out"; sayBox.Visible = vod == null; }
    void LoginClick()
    {
        if (auth.Login == null && auth.Saved) { MessageBox.Show(this, "You are still logged in. TwitchLite is waiting for Twitch to answer and will reconnect by itself.", "TwitchLite"); return; }
        if (auth.Login != null) { if (MessageBox.Show(this, "Log out of Twitch? You would have to log in again.", "TwitchLite", MessageBoxButtons.YesNo, MessageBoxIcon.None, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return; auth.SignOut(); login.Text = "Log in"; JoinChat(); return; }
        using var f = new LoginForm(auth, s) { TopMost = TopMost }; if (f.ShowDialog(this) == DialogResult.OK) { LoggedIn(); JoinChat(); }
    }
}

public class LoginForm : Form
{
    readonly CancellationTokenSource cts = new();
    public LoginForm(Auth auth, Settings s)
    {
        Look.Title(this); BackColor = Look.Bar; ForeColor = Look.Ink; Text = "Log in with Twitch"; Font = new Font("Segoe UI", 10f); AutoScaleMode = AutoScaleMode.Dpi; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false; StartPosition = FormStartPosition.CenterParent; AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink; Padding = new Padding(14);
        int w = 460 * DeviceDpi / 96; var p = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Dock = DockStyle.Fill };
        var info = new Label { AutoSize = true, MaximumSize = new Size(w, 0), Text = "One-time setup: Twitch needs this app registered under your own account.\n\n1. Open the Twitch developer page and choose Register Your Application.\n2. Name: anything unique. OAuth Redirect URL: http://localhost. Category: Other. Client Type: Public.\n3. Create it, open Manage, and copy the Client ID here." };
        var open = new LinkLabel { AutoSize = true, Text = "Open dev.twitch.tv/console/apps", LinkColor = Look.AccentHover }; open.LinkClicked += (_, _) => Open("https://dev.twitch.tv/console/apps");
        var id = new TextBox { Width = w, PlaceholderText = "Client ID", Text = s.ClientId }; var go = new Button { Text = "Continue", AutoSize = true }; var msg = new Label { AutoSize = true, MaximumSize = new Size(w, 0) };
        go.Click += async (_, _) =>
        {
            s.ClientId = id.Text.Trim(); s.Save(); go.Enabled = false; msg.Text = "Asking Twitch for a code…";
            try
            {
                var err = await auth.SignIn((code, url) => { msg.Text = $"Your code: {code}\nApprove it on the Twitch page that just opened. This window closes by itself."; Open(url); }, cts.Token);
                if (err == null) DialogResult = DialogResult.OK; else { msg.Text = err; go.Enabled = true; }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { msg.Text = "Could not reach Twitch: " + e.Message; go.Enabled = true; }
        };
        FormClosed += (_, _) => cts.Cancel(); AcceptButton = go; p.Controls.AddRange(new Control[] { info, open, id, go, msg }); Controls.Add(p);
    }
    static void Open(string u) { try { Process.Start(new ProcessStartInfo(u) { UseShellExecute = true }); } catch { } }
}
