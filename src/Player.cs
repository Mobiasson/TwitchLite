using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
namespace TwitchLite;

/// Fetches the stream without its ad segments and plays it in mpv, decoding on the graphics card.
public class Player : IDisposable
{
    static readonly string Engine = Files.Engine;
    public event Action<string> Status; public event Action<int, int> VideoSize;
    /// One attempt to watch a channel. While switching, the previous one keeps playing until this one has a picture.
    class Session { public readonly CancellationTokenSource Cts = new(); public string Channel; public Session Previous; public volatile bool Playing;
        // Only for videos: what is open, which part, where, and whether a jump is still under way.
        public string VodId; public Vod V; public int Part; public double Pos, Len; public double? Want; public volatile bool Paused, Busy, Ended, Restart; public volatile Job Group;
        // Only for live streams: where live is right now (as a distance from the clock), whether we are behind it, and jumps waiting for fresh numbers.
        public double Edge; public volatile bool Behind; public long BusyUntil; public readonly System.Collections.Concurrent.ConcurrentQueue<Func<double, double, double>> Jumps = new();
        // Closing the group stops its programs at once; searching for them one by one takes Windows seconds.
        public void End() { Task.Run(() => { Group?.Dispose(); Cts.Cancel(); }); } public void EndNow() { Group?.Dispose(); End(); } }
    readonly IntPtr host; readonly Settings s; readonly object swap = new();
    Session cur; NamedPipeClientStream pipe; readonly SemaphoreSlim gate = new(1, 1); static int serial;
    public bool Muted;
    /// Memory for rewinding a live stream, in MiB. 640 is about 10 minutes of a sharp stream (8 Mbit/s), more for lighter ones. The tests use less.
    internal static int Keep = 640;
    public Player(IntPtr host, Settings s) { this.host = host; this.s = s; }

    public void Play(string channel) => Play(new Session { Channel = channel });
    public void PlayVod(string id, double at) => Play(new Session { Channel = "the video", VodId = id, Pos = at });
    void Play(Session me)
    {
        lock (swap)
        {
            var old = cur;
            if (old != null) { if (old.Playing) me.Previous = old; else { me.Previous = old.Previous; old.Previous = null; old.End(); } }
            cur = me;
        }
        _ = Task.Run(() => Loop(me));
    }
    // Starting a program and putting it in its group must not be split by the app closing: it would be left running on its own.
    readonly object starting = new(); bool closed;
    public void Stop() { lock (starting) closed = true; lock (swap) { cur?.Previous?.EndNow(); cur?.EndNow(); cur = null; } }
    void Say(Session me, string t) { if (cur == me) Status?.Invoke(t); }
    void DropPrevious(Session me) { lock (swap) { me.Previous?.End(); me.Previous = null; } }

    async Task Loop(Session me)
    {
        int fails = 0; var ch = me.Channel; var ct = me.Cts.Token;
        while (!ct.IsCancellationRequested && (cur == me || me.Playing))
        {
            try
            {
                Say(me, fails == 0 ? $"Finding {ch}…" : $"Reconnecting to {ch}…");
                var sw = Stopwatch.StartNew(); var (played, err) = await Run(me); if (cur != me) return; me.Playing = false; if (!played) DropPrevious(me);
                if (played) { fails = sw.Elapsed.TotalSeconds > 60 ? 1 : fails + 1; await Task.Delay(Math.Min(30000, 500 * fails * fails), ct); continue; }
                fails++; bool off = err.Contains("No playable streams");
                if (off && me.VodId != null) { if (cur == me) VodGone?.Invoke(me.VodId); Say(me, "This video can't be played. It may be only for subscribers, or deleted."); return; }
                Say(me, off ? $"{ch} is offline. Checking again every minute. Its past streams are under Videos." : "Could not get the stream, retrying. " + err);
                await Task.Delay(off && fails > 2 ? 60000 : Math.Min(60000, 3000 * fails), ct);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { DropPrevious(me); Say(me, "Player problem, retrying: " + e.Message); fails++; try { await Task.Delay(Math.Min(60000, 5000 * fails), ct); } catch { return; } }
        }
    }

    // Chosen by shrinking and enlarging real Twitch frames and comparing them with the originals.
    // deband-grain: the player adds a little noise of its own unless this is 0.
    public static readonly (string, string)[] Best = { ("scale", "ewa_lanczos4sharpest"), ("scale-antiring", "0.6"), ("cscale", "ewa_lanczossharp"), ("dscale", "catmull_rom"), ("correct-downscaling", "yes"), ("linear-downscaling", "yes"), ("sigmoid-upscaling", "yes"), ("deband", "yes"), ("deband-grain", "0"), ("dither-depth", "auto") };
    public static readonly (string, string)[] Light = { ("scale", "bilinear"), ("scale-antiring", "0"), ("cscale", "bilinear"), ("dscale", "bilinear"), ("correct-downscaling", "no"), ("linear-downscaling", "no"), ("sigmoid-upscaling", "no"), ("deband", "no"), ("dither-depth", "no") };

    async Task<(bool Played, string Error)> Run(Session me)
    {
        var ch = me.Channel; var ct = me.Cts.Token;
        var name = $"twitchlite-{Environment.ProcessId}-{Interlocked.Increment(ref serial)}";
        var o = new List<string> { "--no-config", "--wid=" + host, "--input-ipc-server=" + name, "--vo=gpu-next", "--gpu-api=d3d11", "--hwdec=d3d11va",
            "--osc=no", "--osd-level=0", "--load-scripts=no", "--ytdl=no", "--input-default-bindings=no", "--input-vo-keyboard=no", "--input-cursor=no", "--stop-screensaver=yes",
            "--priority=abovenormal", /* behind a game, which runs at high, but ahead of other programs; a full processor otherwise costs frames */ "--cache=yes", "--video-sync=audio", "--audio-client-name=TwitchLite", "--audio-fallback-to-null=yes",
            "--volume=" + s.Volume, "--mute=" + (Muted ? "yes" : "no") };
        foreach (var (k, v) in s.Light ? Light : Best) o.Add($"--{k}={v}");
        using var group = new Job(); me.Group = group; Vod vod = null; ct.ThrowIfCancellationRequested();
        if (me.VodId != null)
        {
            (vod, var why) = await Vod.Find(me.VodId, group, ct); if (vod == null) return (false, why);
            me.V = vod; me.Len = vod.Length; if (me.Pos > vod.Length - 5) me.Pos = vod.Recording ? Math.Max(0, vod.Length - 10) : 0; me.Part = vod.PartAt(me.Pos); me.Restart = me.Ended = me.Paused = false; me.Busy = true; if (cur == me) VodFound?.Invoke(vod);
        }
        var i = new ProcessStartInfo(Path.Combine(Engine, "sl", "bin", "streamlink.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        // All three formats are allowed, so channels with the newer, sharper versions use them.
        // The video goes straight from this helper to mpv, never through this app. The helper leaves ad segments out.
        if (vod != null)
        {
            // Videos have no ads in them, so mpv reads them directly and can jump anywhere.
            i.FileName = Path.Combine(Engine, "mpv", "mpv.exe"); o.AddRange(new[] { "--demuxer-max-bytes=64MiB", "--demuxer-max-back-bytes=32MiB", "--keep-open=yes", "--hr-seek=no", "--demuxer-lavf-o=live_start_index=0,seg_max_retry=5", "--start=" + Num(me.Pos - vod.Parts[me.Part].From), vod.Parts[me.Part].Url });
            foreach (var a in o) i.ArgumentList.Add(a);
        }
        else
        {
            // One shared budget: what has been played may use all the room that what is still to come does not need. With 0 for the first, mpv keeps nothing.
            o.AddRange(new[] { $"--demuxer-max-bytes={Keep}MiB", "--demuxer-max-back-bytes=1MiB" });
            // player-no-close: when the stream ends while rewound, the rest is still shown.
            foreach (var a in new[] { "--no-config", "--player-no-close", "--twitch-supported-codecs", "av1,h265,h264", "--stream-timeout", "240", "--player", Path.Combine(Engine, "mpv", "mpv.exe"), "--player-args=" + string.Join(" ", o), "twitch.tv/" + ch, "best" }) i.ArgumentList.Add(a);
        }
        Process started; lock (starting) { if (closed || ct.IsCancellationRequested) throw new OperationCanceledException(); started = Process.Start(i); group.Add(started); }
        using var p = started;
        using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = p.WaitForExitAsync(ct).ContinueWith(_ => { try { life.Cancel(); } catch { } }, TaskScheduler.Default);
        string error = ""; long adUntil = 0; bool played = false, playing = false; CancellationTokenSource stall = null;
        void Line(string l)
        {
            if (l == null) return;
            if (l.Contains("error:")) error = l[(l.IndexOf("error:") + 6)..].Trim();
            var m = System.Text.RegularExpressions.Regex.Match(l, @"advertisement break of (\d+) second"); int sec = m.Success ? int.Parse(m.Groups[1].Value) : l.Contains("pre-roll ads") ? 30 : 0;
            if (sec > 0) { Volatile.Write(ref adUntil, Environment.TickCount64 + Math.Min(sec, 300) * 1000L); if (!me.Behind) Say(me, m.Success ? $"Ad break skipped, the stream is back in about {sec} seconds." : "Skipping the opening ad, the stream starts in a moment."); int until = sec; _ = Task.Delay((until + 10) * 1000).ContinueWith(_ => { if (playing && !ct.IsCancellationRequested) Say(me, null); }); }
        }
        p.OutputDataReceived += (_, e) => Line(e.Data); p.ErrorDataReceived += (_, e) => Line(e.Data); p.BeginOutputReadLine(); p.BeginErrorReadLine();
        try
        {
            using var np = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            // Look for the player ten times a second instead of the built-in wait, which keeps a core busy.
            for (long end = Environment.TickCount64 + 240000; ;)
            {
                if (File.Exists(@"\\.\pipe\" + name)) { await np.ConnectAsync(5000, life.Token); break; }
                if (Environment.TickCount64 > end) throw new TimeoutException(); await Task.Delay(100, life.Token);
            }
            await Send(np, "observe_property", 1, "video-params"); await Send(np, "observe_property", 3, "core-idle"); await Send(np, "observe_property", 6, "current-ao"); await Send(np, "observe_property", 7, "audio-device-list"); await Send(np, "observe_property", 4, "pause"); if (vod != null) { await Send(np, "observe_property", 5, "eof-reached"); }
            using var rd = new StreamReader(np, new UTF8Encoding(false)); int w = 0, hh = 0;
            // When the headset goes away, mpv sends the sound nowhere ("null") and stays there. Try again once there is something to play on.
            bool silent = false, device = false; int wait = 1000; CancellationTokenSource sound = null;
            void Sound()
            {
                if (!silent || !device) { sound?.Cancel(); sound = null; return; }
                if (sound == null) { sound = CancellationTokenSource.CreateLinkedTokenSource(life.Token); _ = Retry(sound.Token); }
            }
            async Task Retry(CancellationToken tk)
            {
                try { while (true) { await Task.Delay(wait, tk); wait = Math.Min(10000, wait * 2); if (me.Playing) await Send(np, "ao-reload"); } } catch (OperationCanceledException) { }
            }
            // The new stream has a picture and is running: take over from the old one.
            async Task Ready()
            {
                lock (swap) { if (cur != me || played) return; played = true; me.Playing = true; pipe = np; }
                await Command("set_property", "volume", s.Volume); await Command("set_property", "mute", Muted); foreach (var (k, v) in s.Light ? Light : Best) await Command("set", k, v);
                DropPrevious(me); VideoSize?.Invoke(w, hh); Say(me, null);
                if (me.Want is { } t) { me.Want = null; await Go(me, np, t); } // jumped while it was still loading
            }
            while (!me.Restart && await rd.ReadLineAsync(life.Token) is { } line)
            {
                using var d = JsonDocument.Parse(line); var r = d.RootElement;
                if (vod != null ? await VodLine(me, np, r) : await LiveLine(me, np, r)) continue;
                if (!r.TryGetProperty("name", out var n)) continue; bool has = r.TryGetProperty("data", out var v);
                if (n.GetString() == "current-ao") { silent = !has || v.ValueKind != JsonValueKind.String || v.GetString() == "null"; Sound(); continue; }
                if (!has) continue;
                if (n.GetString() == "video-params" && v.ValueKind == JsonValueKind.Object && v.TryGetProperty("w", out var jw) && v.TryGetProperty("h", out var jh))
                { if (w == 0) { w = jw.GetInt32(); hh = jh.GetInt32(); if (playing) await Ready(); } }
                else if (n.GetString() == "audio-device-list") { device = v.ValueKind == JsonValueKind.Array && v.GetArrayLength() > 1; /* the first is always "auto" */ wait = 1000; Sound(); }
                else if (n.GetString() == "core-idle")
                {
                    // Frozen for 20 seconds outside an ad break: drop this attempt and reconnect. The timer exists only while frozen.
                    stall?.Cancel(); stall = null; playing = v.ValueKind == JsonValueKind.False;
                    if (v.ValueKind == JsonValueKind.True)
                    {
                        stall = new(); var tk = stall.Token;
                        _ = Task.Run(async () => { try { do await Task.Delay((int)Math.Max(vod != null && !played ? 45000 : 20000, Volatile.Read(ref adUntil) - Environment.TickCount64 + 20000), tk); while (Environment.TickCount64 < Volatile.Read(ref adUntil) + 15000 || me.Paused || vod?.Recording == true && me.Pos > me.Len - 60); KillTree(p); } catch { } });
                    }
                    else if (playing) { if (w > 0) await Ready(); Say(me, null); }
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (TimeoutException) { error = "Twitch did not answer in time."; }
        catch (IOException) { }
        finally { stall?.Cancel(); if (me == cur) pipe = null; group.Dispose(); KillTree(p); vod?.Clean(); }
        return (played, error);
    }
    static void KillTree(Process p) { try { if (!p.HasExited) p.Kill(true); } catch { } }

    public Task Command(params object[] a) => Send(pipe, a);
    Task Send(NamedPipeClientStream np, params object[] a) => Raw(np, new { command = a });
    async Task Raw(NamedPipeClientStream np, object o)
    {
        await gate.WaitAsync();
        try { if (np?.IsConnected == true) await np.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(o) + "\n")); } catch { } finally { gate.Release(); }
    }
    // ---- Rewinding live streams ----
    // mpv keeps the last minutes in memory and jumps inside them. Nothing is fetched again and nothing is written to disk.
    public event Action<double, double, bool, bool> Live;
    /// Asked to go further back than the memory reaches, this many seconds before live. Only when there is a recording to take it from.
    public event Action<double> Before; public bool Recorded;
    Session OnAir => cur is { Playing: true, VodId: null } c ? c : null;
    public bool IsLive => OnAir != null;
    /// Rewound or paused, so not showing what happens right now.
    public bool Behind => OnAir?.Behind == true;
    Task Move(Func<double, double, double> to) { if (OnAir is not { } me) return Task.CompletedTask; me.Jumps.Enqueue(to); return Poll(); }
    /// Goes to this many seconds before live. 0 is live.
    public Task Back(double behind) => Move((_, live) => live - behind);
    async Task<bool> LiveLine(Session me, NamedPipeClientStream np, JsonElement r)
    {
        if (r.TryGetProperty("request_id", out var id) && id.GetInt32() is 103 or 104)
        {
            if (!r.TryGetProperty("data", out var v)) return true;
            if (id.GetInt32() == 104) { if (v.ValueKind == JsonValueKind.Number && Environment.TickCount64 > me.BusyUntil) me.Pos = v.GetDouble(); }
            else if (v.ValueKind == JsonValueKind.Object) await Window(me, np, v);
            return true;
        }
        if (r.TryGetProperty("event", out var ev) && ev.GetString() == "playback-restart") { me.BusyUntil = 0; return true; }
        if (!r.TryGetProperty("name", out var n) || n.GetString() != "pause" || !r.TryGetProperty("data", out var d)) return false;
        me.Paused = d.ValueKind == JsonValueKind.True; if (me == cur) await Poll(); return true;
    }
    /// Handles what mpv says about the part it has in memory, and does the jumps that were waiting for it.
    async Task Window(Session me, NamedPipeClientStream np, JsonElement v)
    {
        double now = Environment.TickCount64 / 1000.0; if (!me.Behind && !me.Paused && Environment.TickCount64 > me.BusyUntil) me.Edge = me.Pos - now;
        double live = me.Edge + now, start = me.Pos, end = me.Pos; long ahead = v.TryGetProperty("fw-bytes", out var f) ? f.GetInt64() : 0, all = v.TryGetProperty("total-bytes", out var b) ? b.GetInt64() : 0, room = Keep * 1048576L;
        // No range at all for a few seconds after the window was minimized: mpv starts over then.
        if (v.TryGetProperty("seekable-ranges", out var g) && g.GetArrayLength() > 0) { var l = g[g.GetArrayLength() - 1]; start = l.GetProperty("start").GetDouble(); end = l.GetProperty("end").GetDouble(); } else if (!Recorded) me.Jumps.Clear();
        // Rewinding all the way would fill the memory with what is still to come, and the stream would stop loading. Stay a little inside.
        if (all > 0) start = Math.Max(start, end - .88 * room * (end - start) / all); start = Math.Min(start, live);
        double to = me.Pos; bool jump = false; while (me.Jumps.TryDequeue(out var m)) { to = Recorded ? Math.Min(m(to, live), live) : Math.Clamp(m(to, live), start, live); jump = true; }
        if (jump && to < start) { if (to < start - 1 && me == cur) { Before?.Invoke(live - to); return; } to = start; } if (end <= start) jump = false;
        async Task Seek(double t, string how) { me.Pos = t; me.BusyUntil = Environment.TickCount64 + 1500; await Send(np, "seek", t, how); }
        if (jump && live - to < 3) { if (me.Behind) { me.Behind = false; await Seek(Math.Min(live, end - .5), "absolute+exact"); if (me.Paused) await Send(np, "set_property", "pause", false); } }
        else if (jump) { me.Behind = true; await Seek(to, "absolute+exact"); }
        else if (me.Paused) me.Behind = true;
        // Paused or rewound so long that the memory is full: let go of the oldest part, so the stream keeps loading.
        if (!jump && me.Behind && ahead > .94 * room) await Seek(Math.Min(end - .5, me.Pos + Math.Max(4, .08 * (end - me.Pos))), "absolute+exact"); // exact: a rougher jump can land where it started
        if (me == cur) Live?.Invoke(me.Behind ? Math.Max(0, live - me.Pos) : 0, live - start, me.Paused, me.Behind);
    }
    // ---- Videos ----
    public event Action<Vod> VodFound; public event Action<string> VodGone; public event Action<double, double, bool> Progress;
    static string Num(double d) => Math.Max(0, d).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
    /// Handles what mpv says about position, pause and the end. True if the line needs nothing more.
    async Task<bool> VodLine(Session me, NamedPipeClientStream np, JsonElement r)
    {
        var part = me.V.Parts[me.Part];
        if (r.TryGetProperty("request_id", out var id) && id.GetInt32() is 101 or 102)
        {
            if (me.Busy || !r.TryGetProperty("data", out var v) || v.ValueKind != JsonValueKind.Number) return true; var t = v.GetDouble();
            if (id.GetInt32() == 101) me.Pos = part.From + t; else if (me.Part == me.V.Parts.Count - 1) me.Len = Math.Max(me.V.Length, part.From + t); Report(me); return true;
        }
        if (r.TryGetProperty("event", out var ev) && ev.GetString() == "playback-restart") { me.Busy = false; return true; }
        if (!r.TryGetProperty("name", out var n) || !r.TryGetProperty("data", out var d)) return false;
        if (n.GetString() == "pause") { me.Paused = d.ValueKind == JsonValueKind.True; Report(me); return true; }
        if (n.GetString() != "eof-reached") return false; if (d.ValueKind != JsonValueKind.True) return true; // even during a jump: one that lands at the end can report the end first
        double end = me.Part == me.V.Parts.Count - 1 ? me.Len : part.To;
        if (me.Pos < end - 30) me.Restart = true;                                             // stopped early: the connection dropped, carry on from here
        else if (me.Part < me.V.Parts.Count - 1) await Go(me, np, me.V.Parts[me.Part + 1].From); // on to the next part
        else if (me.V.Recording && me.V.Parts.Count > 1) me.Restart = true;                     // still being streamed: fetch what came since
        else { me.Ended = true; me.Pos = me.Len; Report(me); Say(me, "The video has ended."); }
        return true;
    }
    // Jumps land on the nearest point the picture can start from, up to 10 seconds early. Exact ones have to decode everything from there first.
    async Task Go(Session me, NamedPipeClientStream np, double t, bool exact = false)
    {
        t = Math.Clamp(t, 0, Math.Max(0, me.Len - 2)); int i = me.V.PartAt(t); var part = me.V.Parts[i]; me.Busy = true; me.Pos = t;
        if (i == me.Part) await Send(np, "seek", t - part.From, exact ? "absolute+exact" : "absolute+keyframes"); else { me.Part = i; await Send(np, "loadfile", part.Url, "replace", -1, "start=" + Num(t - part.From)); me.Paused = false; await Send(np, "set_property", "pause", false); }
        if (me.Ended) { me.Ended = false; Say(me, null); await Send(np, "set_property", "pause", false); }
        Report(me);
    }
    void Report(Session me) { if (cur == me) Progress?.Invoke(me.Pos, me.Len, me.Paused); }
    /// A picture is running, so not paused, ended, offline or still loading.
    public bool Showing => cur is { Playing: true, Paused: false, Ended: false };
    Session Open => cur is { Playing: true, V: not null } c ? c : null;
    public (string Id, double Pos, double Len)? Where => cur is { V: not null } c ? (c.VodId, c.Pos, c.Len) : null;
    public Task Jump(double t) { if (Open is { } me) return Go(me, pipe, t); if (cur is { VodId: not null } c) c.Want = t; return Task.CompletedTask; }
    public Task Skip(double by) => OnAir != null ? Move((pos, _) => pos + by) : Open is { } me ? Go(me, pipe, me.Pos + by, true) : Task.CompletedTask;
    public Task PauseVod() => OnAir is { } on ? Command("set_property", "pause", !on.Paused) : Open is not { } me ? Task.CompletedTask : me.Ended ? Go(me, pipe, 0) : Command("set_property", "pause", !me.Paused);
    /// Asks for the position. mpv would otherwise report it for every frame.
    public async Task Poll()
    {
        if (OnAir != null) { var np = pipe; await Raw(np, new { command = new object[] { "get_property", "time-pos" }, request_id = 104 }); await Raw(np, new { command = new object[] { "get_property", "demuxer-cache-state" }, request_id = 103 }); return; }
        if (Open == null || Open.Paused) return; await Raw(pipe, new { command = new object[] { "get_property", "time-pos" }, request_id = 101 }); await Raw(pipe, new { command = new object[] { "get_property", "duration" }, request_id = 102 });
    }
    public async void ApplyQuality() { foreach (var (k, v) in s.Light ? Light : Best) await Command("set", k, v); }
    public void Dispose() => Stop();
}

/// Windows closes everything in the job if this app goes away, even after a crash.
public sealed class Job : IDisposable
{
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr a, string n);
    [DllImport("kernel32")] static extern bool SetInformationJobObject(IntPtr h, int c, IntPtr p, int l);
    [DllImport("kernel32")] static extern bool AssignProcessToJobObject(IntPtr h, IntPtr p);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);
    IntPtr h = CreateJobObject(IntPtr.Zero, null);
    public Job() { var b = Marshal.AllocHGlobal(144); for (int i = 0; i < 144; i++) Marshal.WriteByte(b, i, 0); Marshal.WriteInt32(b, 16, 0x2000); SetInformationJobObject(h, 9, b, 144); Marshal.FreeHGlobal(b); }
    public void Add(Process p) { try { AssignProcessToJobObject(h, p.Handle); } catch { } }
    public void Dispose() { var x = Interlocked.Exchange(ref h, IntPtr.Zero); if (x != IntPtr.Zero) CloseHandle(x); }
}
