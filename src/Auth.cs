using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace TwitchLite;

public record Seen(string Id, double At, bool Done = false);
public class Settings
{
    public double SeenAt(string id) => Vods.Find(x => x.Id == id) is { Done: false } v ? v.At : 0;
    public bool Finished(string id) => Vods.Find(x => x.Id == id)?.Done == true;
    /// Remembers how far a video was watched, for the last 100. Under a minute in, or at the end, it starts over next time.
    public void Mark(string id, double at, double len) { Vods.RemoveAll(x => x.Id == id); if (at > 60) Vods.Insert(0, new(id, Math.Floor(at), at >= len - 60)); if (Vods.Count > 100) Vods.RemoveRange(100, Vods.Count - 100); }
    /// Minutes watched per channel, live and past streams together. Counted by this app, because Twitch does not give this out.
    public Dictionary<string, double> Minutes { get; set; } = new();
    public void Watched(string channel, double min) { if (channel == null) return; Minutes[channel] = Minutes.GetValueOrDefault(channel) + min; if (Minutes.Count > 300) Minutes.Remove(Minutes.MinBy(x => x.Key == channel ? double.MaxValue : x.Value).Key); }
    public List<string> MostViewed(int n) => Minutes.OrderByDescending(x => x.Value).Take(n).Select(x => x.Key).ToList();
    /// The first time there is nothing counted yet: start from the recent channels, newest first, with a few minutes each.
    public void StartCounting() { if (Minutes.Count == 0) for (int i = 0; i < Math.Min(5, Recent.Count); i++) Minutes[Recent[i]] = 5 - i; }
    public string Channel { get; set; } = ""; public int Volume { get; set; } = 60; public bool Light { get; set; } public bool OnTop { get; set; }
    public bool Chat { get; set; } = true; public string ClientId { get; set; } = ""; public List<string> Recent { get; set; } = new();
    public string Secret { get; set; } = ""; // login tokens, encrypted by Windows for this user account only
    public List<Seen> Vods { get; set; } = new(); public int[] Bounds { get; set; } public string ChatFont { get; set; } = "Segoe UI"; public float ChatSize { get; set; } = 9.5f;
    /// The video that is open, or was when the app closed. Empty when a live channel was watched last.
    public string LastVod { get; set; } = "";
    static string FilePath => Path.Combine(Files.Home, "settings.json");
    public static Settings Load() { try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); } catch { return new(); } }
    public void Save() { try { File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(this)); File.Move(FilePath + ".tmp", FilePath, true); } catch { } }
}

/// Twitch's official "enter this code" sign-in. The password is only ever typed on twitch.tv.
public class Auth
{
    const string Scopes = "chat:read chat:edit user:read:follows user:read:subscriptions";
    internal static HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
    readonly Settings s; string refresh, userId; readonly SemaphoreSlim renewing = new(1, 1);
    public string Token { get; private set; } public string Login { get; private set; }
    public Auth(Settings s) { this.s = s; }

    static async Task<(bool Ok, JsonElement J)> Post(string url, Dictionary<string, string> f)
    {
        using var r = await http.PostAsync(url, new FormUrlEncodedContent(f));
        using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync()); return (r.IsSuccessStatusCode, d.RootElement.Clone());
    }
    static string Str(JsonElement j, string n) => j.TryGetProperty(n, out var v) ? v.ToString() : "";
    // The login lives in its own file, encrypted by Windows so only this user account can read it.
    static string LoginFile => Path.Combine(Files.Home, "login.dat");
    /// True while there is a saved login, even if Twitch can't be reached right now.
    public bool Saved => File.Exists(LoginFile);
    void Write()
    {
        File.WriteAllBytes(LoginFile + ".tmp", ProtectedData.Protect(Encoding.UTF8.GetBytes(Token + "\n" + refresh), null, DataProtectionScope.CurrentUser)); File.Move(LoginFile + ".tmp", LoginFile, true);
    }
    bool Read()
    {
        try
        {
            if (!Saved && s.Secret != "") { File.WriteAllBytes(LoginFile, Convert.FromBase64String(s.Secret)); s.Secret = ""; s.Save(); } // from the first version
            if (!Saved) return false; var p = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(LoginFile), null, DataProtectionScope.CurrentUser)).Split('\n'); Token = p[0]; refresh = p[1]; return true;
        }
        catch { return false; }
    }
    void Store(JsonElement j) { Token = Str(j, "access_token"); refresh = Str(j, "refresh_token"); Write(); }
    /// False with Saved still true means "try again later", never "log in again".
    public async Task<bool> Restore()
    {
        if (s.ClientId == "" || !Read()) return false;
        try { if (await Validate() || await Refresh()) return true; } catch { }
        Forget(); return false;
    }
    async Task<bool> Validate()
    {
        using var q = new HttpRequestMessage(HttpMethod.Get, "https://id.twitch.tv/oauth2/validate"); q.Headers.Authorization = new("OAuth", Token);
        using var r = await http.SendAsync(q); if ((int)r.StatusCode == 401) return false; r.EnsureSuccessStatusCode();
        using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync()); Login = Str(d.RootElement, "login"); userId = Str(d.RootElement, "user_id"); return Login != "";
    }
    // The renewal key works once, so simultaneous requests must share one renewal.
    async Task<bool> Refresh(string old = null)
    {
        await renewing.WaitAsync();
        try { return old != null && Token != null && Token != old || await RefreshOnce(); } finally { renewing.Release(); }
    }
    async Task<bool> RefreshOnce()
    {
        for (int go = 0; go < 2; go++)
        {
            var sent = refresh;
            var (ok, j) = await Post("https://id.twitch.tv/oauth2/token", new() { ["client_id"] = s.ClientId, ["grant_type"] = "refresh_token", ["refresh_token"] = sent });
            if (ok) { Store(j); return await Validate(); }
            // Only a clear "this login is no longer valid" from Twitch removes it. Anything else is a passing problem.
            if (!Str(j, "message").Contains("refresh token", StringComparison.OrdinalIgnoreCase)) throw new HttpRequestException("Twitch is having trouble: " + Str(j, "message"));
            // A second TwitchLite window may have renewed the login already: use what it saved.
            if (!Read() || refresh == sent) break; if (await Validate()) return true;
        }
        SignOut(); return false;
    }
    public void Forget() { Token = Login = userId = null; } // keeps the saved login for next time
    public void SignOut() { Token = Login = refresh = userId = null; try { File.Delete(LoginFile); } catch { } }
    public async Task<string> SignIn(Action<string, string> show, CancellationToken ct)
    {
        var (ok, d) = await Post("https://id.twitch.tv/oauth2/device", new() { ["client_id"] = s.ClientId, ["scopes"] = Scopes });
        if (!ok) return "Twitch did not accept that Client ID: " + Str(d, "message");
        var url = Str(d, "verification_uri"); if (!url.StartsWith("https://www.twitch.tv/")) return "Unexpected sign-in address from Twitch.";
        show(Str(d, "user_code"), url);
        int wait = Math.Max(5, d.TryGetProperty("interval", out var iv) ? iv.GetInt32() : 5); var end = DateTime.UtcNow.AddSeconds(d.TryGetProperty("expires_in", out var ex) ? ex.GetInt32() : 1800);
        while (DateTime.UtcNow < end)
        {
            await Task.Delay(wait * 1000, ct);
            var (done, j) = await Post("https://id.twitch.tv/oauth2/token", new() { ["client_id"] = s.ClientId, ["scopes"] = Scopes, ["device_code"] = Str(d, "device_code"), ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code" });
            if (done) { Store(j); return await Validate() ? null : "Twitch did not confirm the login."; }
            if (Str(j, "message") != "authorization_pending") return "Login stopped: " + Str(j, "message");
        }
        return "The code expired.";
    }
    public string UserId => userId;
    /// One Twitch API request. Only made when a list is opened, never in the background.
    public async Task<JsonElement?> Get(string path, bool retry = true)
    {
        if (Token == null) return null; var used = Token;
        using var q = new HttpRequestMessage(HttpMethod.Get, "https://api.twitch.tv/helix/" + path);
        q.Headers.Authorization = new AuthenticationHeaderValue("Bearer", used); q.Headers.Add("Client-Id", s.ClientId);
        using var r = await http.SendAsync(q);
        if ((int)r.StatusCode == 401 && retry && await Refresh(used)) return await Get(path, false);
        if (!r.IsSuccessStatusCode) return null;
        using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync()); return d.RootElement.Clone();
    }
    public static Task<byte[]> Image(string url) => http.GetByteArrayAsync(url);
    public static string Text(JsonElement j, string n) => Str(j, n);
}
