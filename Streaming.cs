using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Twitch and Kick: edit the title, game and tags of the live (the same values go to every connected platform),
// favourites applied in one click, history of the last 15 lives, and a game dictionary that grows by itself.

class LiveInfo
{
    public string Title { get; set; } = "";
    public string GameName { get; set; } = "";
    public List<string> Tags { get; set; } = new();
}

class HistoryEntry : LiveInfo
{
    public DateTime Date { get; set; } = DateTime.Now;
    public string Source { get; set; } = "";

    public bool Same(LiveInfo o) => Title == o.Title && GameName.Equals(o.GameName, StringComparison.OrdinalIgnoreCase) && Tags.SequenceEqual(o.Tags, StringComparer.OrdinalIgnoreCase);
}

/// <summary>A game known by the platforms; ids differ from one platform to the other, the name is the common key.</summary>
class GameEntry
{
    public string Name { get; set; } = "";
    public long? TwitchId { get; set; }
    public long? KickId { get; set; }
    /// <summary>correspondence table: name of the game on each platform ("twitch", "kick") when it differs from Name; editable in games.json</summary>
    public Dictionary<string, string> Names { get; set; } = new();

    public bool Is(string name) => Name.Equals(name, StringComparison.OrdinalIgnoreCase) || Names.Values.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
}

static class Json
{
    public static readonly JsonSerializerOptions Opt = new() { WriteIndented = true };

    public static string Dir
    {
        get
        {
            var d = Environment.GetEnvironmentVariable("STREAMLAUNCHER_DATA") // tests only: keep the real data untouched
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StreamLauncher");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    public static T Load<T>(string file) where T : new()
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(Path.Combine(Dir, file))) ?? new T(); }
        catch { return new T(); }
    }

    public static void Save<T>(string file, T value)
    {
        try { File.WriteAllText(Path.Combine(Dir, file), JsonSerializer.Serialize(value, Opt)); } catch { }
    }
}

/// <summary>Favourites and history (streaming.json in %LOCALAPPDATA%\StreamLauncher).</summary>
class StreamingStore
{
    /// <summary>favourites: a title, a game and tags that always go together</summary>
    public List<LiveInfo> Favorites { get; set; } = new();
    /// <summary>ids of the platforms whose switch is off: updates are not sent to them</summary>
    public List<string> Skipped { get; set; } = new();
    /// <summary>ids of the platforms switched off in the unified chat window</summary>
    public List<string> ChatOff { get; set; } = new();
    /// <summary>text size of the unified chat (Ctrl + mouse wheel)</summary>
    public float ChatFontSize { get; set; } = 10f;
    /// <summary>"platform:kind" pairs hidden in the unified chat (everything is shown by default)</summary>
    public List<string> ChatHidden { get; set; } = new();
    /// <summary>"platform:kind" events and alerts switched on (they are all off by default; see ChatKinds.EventKinds)</summary>
    public List<string> ChatShown { get; set; } = new();
    /// <summary>sound when a message arrives after a quiet moment</summary>
    public bool ChatSoundOn { get; set; } = true;
    public int ChatSoundDelay { get; set; } = 60;
    public string ChatSoundFile { get; set; } = ""; // empty = the sound shipped with the application
    public string ChatSoundDevice { get; set; } = ""; // name of the audio output for chat sounds, empty = Windows default
    public List<string> ChatExcluded { get; set; } = new(); // users (bots...) that never trigger the sound
    /// <summary>local estimate of the YouTube quota used today</summary>
    public string YtQuotaDay { get; set; } = "";
    public int YtQuotaUnits { get; set; }
    public List<HistoryEntry> History { get; set; } = new();

    public const int HistorySize = 20;
    const string File_ = "streaming.json";
    static StreamingStore? current;
    public static StreamingStore Current => current ??= Json.Load<StreamingStore>(File_);
    public void Save() => Json.Save(File_, this);

    /// <summary>newest first, no duplicate of the latest entry, 15 at most</summary>
    public void AddHistory(HistoryEntry e)
    {
        if (History.Count > 0 && History[0].Same(e)) { History[0].Date = e.Date; Save(); return; }
        History.Insert(0, e);
        if (History.Count > HistorySize) History.RemoveRange(HistorySize, History.Count - HistorySize);
        Save();
    }

    /// <returns>false when this combo is already a favourite (or has no title)</returns>
    public bool AddFavorite(LiveInfo info)
    {
        if (info.Title.Trim() == "" || Favorites.Any(f => f.Title == info.Title && f.GameName.Equals(info.GameName, StringComparison.OrdinalIgnoreCase) && f.Tags.SequenceEqual(info.Tags, StringComparer.OrdinalIgnoreCase))) return false;
        Favorites.Add(new LiveInfo { Title = info.Title.Trim(), GameName = info.GameName.Trim(), Tags = info.Tags.ToList() });
        Save();
        return true;
    }
}

/// <summary>Game dictionary: every game seen on a platform, kept in games.json and refreshed from the platforms' category lists.</summary>
class GameDict
{
    public DateTime Updated { get; set; }
    public List<GameEntry> Games { get; set; } = new();

    const string File_ = "games.json";
    static GameDict? current;
    static readonly object Gate = new();
    public static GameDict Current => current ??= Json.Load<GameDict>(File_);

    /// <summary>the game typed by the user, under any of its names (Twitch name, Kick name) or a spelling that normalizes the same</summary>
    public GameEntry? Get(string name)
    {
        name = name.Trim();
        lock (Gate)
            return Games.FirstOrDefault(g => g.Is(name)) ?? (Norm(name) is { Length: > 0 } n ? Games.FirstOrDefault(g => Norm(g.Name) == n || g.Names.Values.Any(v => Norm(v) == n)) : null);
    }

    public List<GameEntry> Find(string text, int max = 30)
    {
        text = text.Trim();
        lock (Gate)
            return Games.Where(g => text == "" || g.Name.Contains(text, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(g => g.Name.StartsWith(text, StringComparison.OrdinalIgnoreCase)).ThenBy(g => g.Name).Take(max).ToList();
    }

    /// <summary>the same game spelled differently on two platforms must compare equal: no case, accents, punctuation, "the"; roman numerals as digits</summary>
    public static string Norm(string s)
    {
        var d = s.Replace("&", " and ").Normalize(System.Text.NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var c in d)
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)
                sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        var toks = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Where((t, i) => !(i == 0 && t == "the")).Select(t => Roman.TryGetValue(t, out var n) ? n : t);
        return string.Join(' ', toks);
    }

    static readonly Dictionary<string, string> Roman = new() { ["ii"] = "2", ["iii"] = "3", ["iv"] = "4", ["v"] = "5", ["vi"] = "6", ["vii"] = "7", ["viii"] = "8", ["ix"] = "9", ["x"] = "10", ["xi"] = "11", ["xii"] = "12" };

    /// <summary>the platform's category that is this game: exact name, then same normalized name, then a very close one (token overlap >= 0.8); null if none</summary>
    public static GameEntry? Best(IEnumerable<GameEntry> found, string name)
    {
        var list = found.ToList();
        name = name.Trim();
        var hit = list.FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? list.FirstOrDefault(f => Norm(f.Name) == Norm(name));
        if (hit != null) return hit;
        var a = Norm(name).Split(' ').ToHashSet();
        return list.Select(f => (f, s: Overlap(a, Norm(f.Name).Split(' ').ToHashSet()))).Where(x => x.s >= 0.8).OrderByDescending(x => x.s).Select(x => x.f).FirstOrDefault();
    }

    static double Overlap(HashSet<string> a, HashSet<string> b) => (double)a.Intersect(b).Count() / a.Union(b).Count();

    /// <summary>adds what a platform returned; a game already known under another spelling is the same entry, and the platform's own name goes into its correspondence table</summary>
    public void Merge(IEnumerable<GameEntry> found)
    {
        lock (Gate)
        {
            foreach (var f in found)
            {
                var plat = f.TwitchId != null ? "twitch" : "kick";
                var g = Games.FirstOrDefault(x => x.Is(f.Name)) ?? Games.FirstOrDefault(x => Norm(x.Name) == Norm(f.Name) || x.Names.Values.Any(v => Norm(v) == Norm(f.Name)));
                if (g == null) Games.Add(g = new GameEntry { Name = f.Name });
                g.TwitchId ??= f.TwitchId; g.KickId ??= f.KickId;
                if (!g.Name.Equals(f.Name, StringComparison.OrdinalIgnoreCase)) g.Names[plat] = f.Name;
            }
        }
    }

    /// <summary>pairs a game with the category a platform has for it (found by search), so it is never searched again</summary>
    public void Link(string name, string plat, GameEntry cat)
    {
        var known = Get(name);
        lock (Gate)
        {
            var g = known ?? new GameEntry { Name = name.Trim() };
            if (known == null) Games.Add(g);
            if (plat == "twitch") g.TwitchId = cat.TwitchId; else g.KickId = cat.KickId;
            if (!g.Name.Equals(cat.Name, StringComparison.OrdinalIgnoreCase)) g.Names[plat] = cat.Name;
        }
    }

    public void Save()
    {
        lock (Gate) Json.Save(File_, this);
    }
}

/// <summary>Per-platform credentials and tokens, encrypted for the current Windows user (DPAPI) in streaming-auth.bin.</summary>
class PlatformAuth
{
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    public string Access { get; set; } = "";
    public string Refresh { get; set; } = "";
    public DateTime Expires { get; set; }
    public string UserId { get; set; } = "";
    public string UserName { get; set; } = "";
    public string Login { get; set; } = "";   // chat login (Twitch IRC)
    public string Scopes { get; set; } = "";  // scopes granted at the last connection (space separated)
}

static class Secrets
{
    static Dictionary<string, PlatformAuth>? all;
    static string FilePath => Path.Combine(Json.Dir, "streaming-auth.bin");

    public static PlatformAuth Of(string id)
    {
        if (all == null)
        {
            try { all = JsonSerializer.Deserialize<Dictionary<string, PlatformAuth>>(Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(FilePath), null, DataProtectionScope.CurrentUser))); }
            catch { }
            all ??= new();
        }
        if (!all.TryGetValue(id, out var a)) all[id] = a = new PlatformAuth();
        return a;
    }

    public static void Save()
    {
        try { File.WriteAllBytes(FilePath, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(all ?? new()), null, DataProtectionScope.CurrentUser)); } catch { }
    }
}

enum Health { Off, Checking, Ok, Error }

abstract class Platform
{
    protected static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract bool NeedsSecret { get; }
    /// <summary>false when the platform has no game catalogue (YouTube): its games are not in the dictionary</summary>
    public virtual bool UsesGameIds => true;
    protected PlatformAuth Auth => Secrets.Of(Id);

    /// <summary>application id built into Stream Launcher for this platform (a public id, not a secret); empty when the user must bring their own</summary>
    protected virtual string DefaultClientId => "";
    protected virtual string DefaultClientSecret => "";
    /// <summary>the built-in application id</summary>
    public string ClientId => DefaultClientId;
    public string UserName => Auth.UserName;
    /// <summary>the built-in application secret (injected at release time, see BuiltIn)</summary>
    protected string Secret => DefaultClientSecret;
    public bool Configured => ClientId != "" && (!NeedsSecret || Secret != "");
    public bool Connected => Auth.Refresh != "" || Auth.Access != "";

    /// <summary>people watching the live right now, null when not live (or unknown)</summary>
    public virtual Task<int?> ViewersAsync(CancellationToken ct) => Task.FromResult<int?>(null);

    /// <summary>rights the unified chat needs; an account connected before they existed has to be connected again</summary>
    protected virtual string[] WantedScopes => Array.Empty<string>();

    /// <summary>why the account should be connected again (shown with a "Reconnecter" button), or null</summary>
    public string? ReconnectReason
    {
        get
        {
            if (!Connected) return null;
            if (WantedScopes.Any(sc => !HasScope(sc))) return "nouveaux droits à accepter";
            return State == Health.Error && StateText.Contains("reconnecte", StringComparison.OrdinalIgnoreCase) ? "session expirée" : null;
        }
    }

    public void Disconnect()
    {
        Auth.Access = Auth.Refresh = Auth.UserName = Auth.UserId = "";
        Secrets.Save();
        Mark(Health.Off, "Non connecté");
    }

    // ---- is the connection working? (indicator in the header and in the live dialog)
    public Health State { get; private set; } = Health.Off;
    public string StateText { get; private set; } = "Non connecté";
    public event Action? StateChanged; // may be raised from any thread

    public void Mark(Health h, string text)
    {
        State = h;
        StateText = text;
        StateChanged?.Invoke();
    }

    /// <summary>asks the platform for the channel: proves that the token and the network work</summary>
    public async Task CheckAsync()
    {
        if (!Connected) { Mark(Health.Off, Configured ? $"{Name} : non connecté" : $"{Name} : indisponible dans cette version (version de développement)"); return; }
        Mark(Health.Checking, $"{Name} : vérification…");
        try
        {
            using var cts = new CancellationTokenSource(10000);
            await GetLiveAsync(cts.Token);
            Mark(Health.Ok, $"{Name} : connexion opérationnelle ({UserName})");
        }
        catch (Exception e) { Mark(Health.Error, $"{Name} : {e.Message}"); }
    }

    public abstract Task ConnectAsync(Action<string> info, CancellationToken ct);
    public abstract Task<LiveInfo> GetLiveAsync(CancellationToken ct);
    /// <returns>a warning (game not found on this platform...) or null</returns>
    public abstract Task<string?> SetLiveAsync(string? title, string? gameName, List<string>? tags, CancellationToken ct);
    public abstract Task<List<GameEntry>> SearchGamesAsync(string query, CancellationToken ct);
    public abstract Task<List<GameEntry>> ListGamesAsync(CancellationToken ct);
    public virtual Task<List<HistoryEntry>> RecentLivesAsync(CancellationToken ct) => Task.FromResult(new List<HistoryEntry>());

    protected abstract Task RefreshAsync(CancellationToken ct);
    protected abstract long? IdOf(GameEntry g);

    protected void Store(JsonElement tokens)
    {
        Auth.Access = tokens.GetProperty("access_token").GetString() ?? "";
        if (tokens.TryGetProperty("refresh_token", out var r) && r.GetString() is { Length: > 0 } rt) Auth.Refresh = rt;
        Auth.Expires = DateTime.UtcNow.AddSeconds(tokens.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 3600);
        if (tokens.TryGetProperty("scope", out var sc))
            Auth.Scopes = sc.ValueKind == JsonValueKind.Array ? string.Join(' ', sc.EnumerateArray().Select(x => x.GetString())) : sc.GetString() ?? Auth.Scopes;
        Secrets.Save();
    }

    // ---- used by the unified chat
    public Task<string> AccessTokenAsync(CancellationToken ct) => TokenAsync(ct);
    public bool HasScope(string scope) => Auth.Scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(scope);
    public string UserId => Auth.UserId;
    public string Login => Auth.Login;

    protected async Task<string> TokenAsync(CancellationToken ct)
    {
        if (!Connected) throw new InvalidOperationException($"{Name} : compte non connecté");
        if (Stale)
        {
            // one refresh at a time: the refresh token is single-use, so two calls in parallel (chat, health check, viewers...) make the second one fail as "session expired"
            await refreshLock.WaitAsync(ct);
            try { if (Stale) await RefreshAsync(ct); }
            catch (Exception e) when (e is not OperationCanceledException) { RunLog.Write($"{Name} : renouvellement du jeton refusé ({e.Message})"); throw new InvalidOperationException($"{Name} : session expirée, reconnecte le compte ({e.Message})"); }
            finally { refreshLock.Release(); }
        }
        return Auth.Access;
    }

    readonly SemaphoreSlim refreshLock = new(1, 1);
    bool Stale => Auth.Access == "" || Auth.Expires < DateTime.UtcNow.AddSeconds(60);

    protected static async Task<JsonElement> ReadAsync(string what, HttpResponseMessage r, CancellationToken ct)
    {
        var body = await r.Content.ReadAsStringAsync(ct);
        if (!r.IsSuccessStatusCode)
            throw new InvalidOperationException($"{what} : {(int)r.StatusCode} {(body.Length > 200 ? body[..200] : body)}");
        if (string.IsNullOrWhiteSpace(body)) return default;
        using var d = JsonDocument.Parse(body);
        return d.RootElement.Clone();
    }

    /// <summary>id of a game on this platform: from the dictionary, else by searching the platform</summary>
    protected async Task<long?> ResolveGameAsync(string name, CancellationToken ct)
    {
        var dict = GameDict.Current;
        var g = dict.Get(name);
        if (g != null && IdOf(g) is { } known) return known;
        // search under every name we have for the game (the name typed, the dictionary's, this platform's own), keep the first close match
        var queries = new[] { g?.Names.GetValueOrDefault(Id), name.Trim(), g?.Name }.Where(q => !string.IsNullOrWhiteSpace(q)).Select(q => q!).Distinct(StringComparer.OrdinalIgnoreCase);
        var all = new List<GameEntry>();
        foreach (var q in queries)
        {
            var found = await SearchGamesAsync(q, ct);
            all.AddRange(found);
            var hit = GameDict.Best(found, name) ?? (g == null ? null : GameDict.Best(found, g.Name));
            if (hit != null && IdOf(hit) is { } id)
            {
                dict.Merge(all);
                dict.Link(g?.Name ?? name, Id, hit);
                dict.Save();
                return id;
            }
        }
        dict.Merge(all); // the categories seen still join the dictionary
        dict.Save();
        LastCandidates = all.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToList();
        return null;
    }

    /// <summary>closest categories of the platform when the last game was not found (to tell the user what to type)</summary>
    protected List<string> LastCandidates { get; private set; } = new();

    protected string NotFound(string name) => $"jeu « {name} » introuvable sur {Name} (non modifié)" + (LastCandidates.Count > 0 ? $" — catégories proches : {string.Join(" ; ", LastCandidates.Select(c => "« " + c + " »"))}, à associer dans games.json (champ Names)" : "");

    protected static void OpenBrowser(string url)
    {
        if (Environment.GetEnvironmentVariable("STREAMLAUNCHER_NO_BROWSER") != null) { File.WriteAllText(Path.Combine(Json.Dir, "last-browser-url.txt"), url); return; } // tests only
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }
}

/// <summary>Twitch: device code flow (public application, no secret), Helix API.</summary>
sealed class TwitchPlatform : Platform
{
    static string Api => Environment.GetEnvironmentVariable("STREAMLAUNCHER_TWITCH_API") ?? "https://api.twitch.tv/helix";
    static string OAuth => Environment.GetEnvironmentVariable("STREAMLAUNCHER_TWITCH_AUTH") ?? "https://id.twitch.tv/oauth2";
    protected override string[] WantedScopes => new[] { "chat:read", "chat:edit", "channel:read:redemptions", "moderator:manage:banned_users", "moderator:manage:chat_messages", "channel:manage:moderators", "channel:manage:vips", "moderator:read:followers", "channel:read:hype_train", "channel:read:polls", "channel:read:predictions", "moderator:manage:automod", "clips:edit", "channel:manage:raids", "moderator:manage:shoutouts", "moderator:manage:announcements" };
    const string Scope = "channel:manage:broadcast chat:read chat:edit channel:read:redemptions moderator:manage:banned_users moderator:manage:chat_messages channel:manage:moderators channel:manage:vips moderator:read:followers channel:read:hype_train channel:read:polls channel:read:predictions moderator:manage:automod clips:edit channel:manage:raids moderator:manage:shoutouts moderator:manage:announcements"; // chat:* = unified chat window (IRC), redemptions = channel point rewards (EventSub)

    protected override string DefaultClientId => "gwjqrmds3c2ewc58x51mnr99v2d74z"; // Stream Launcher's Twitch application (public client)
    public override string Id => "twitch";
    public override string Name => "Twitch";
    public override bool NeedsSecret => false;
    protected override long? IdOf(GameEntry g) => g.TwitchId;

    static async Task<JsonElement> PostFormAsync(string url, Dictionary<string, string> form, CancellationToken ct, bool allowError = false)
    {
        using var r = await Http.PostAsync(url, new FormUrlEncodedContent(form), ct);
        if (allowError && !r.IsSuccessStatusCode)
        {
            var body = await r.Content.ReadAsStringAsync(ct);
            try { return JsonDocument.Parse(body).RootElement.Clone(); } catch { throw new InvalidOperationException(body); }
        }
        return await ReadAsync("Twitch", r, ct);
    }

    public override async Task ConnectAsync(Action<string> info, CancellationToken ct)
    {
        var dev = await PostFormAsync(OAuth + "/device", new() { ["client_id"] = ClientId, ["scopes"] = Scope }, ct);
        var code = dev.GetProperty("user_code").GetString() ?? "";
        var url = dev.GetProperty("verification_uri").GetString() ?? "https://www.twitch.tv/activate";
        var device = dev.GetProperty("device_code").GetString() ?? "";
        int interval = dev.TryGetProperty("interval", out var iv) ? iv.GetInt32() : 5;
        var end = DateTime.UtcNow.AddSeconds(dev.TryGetProperty("expires_in", out var ex) ? ex.GetInt32() : 600);
        info($"Dans la page Twitch qui s'ouvre, saisis le code :\n\n{code}\n\n(en attente de ton autorisation…)");
        OpenBrowser(url);

        while (DateTime.UtcNow < end)
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, interval)), ct);
            var t = await PostFormAsync(OAuth + "/token", new()
            {
                ["client_id"] = ClientId, ["scopes"] = Scope, ["device_code"] = device,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            }, ct, allowError: true);
            if (t.TryGetProperty("access_token", out _))
            {
                Store(t);
                var me = await SendAsync(HttpMethod.Get, "/users", null, ct);
                var u = me.GetProperty("data")[0];
                Auth.UserId = u.GetProperty("id").GetString() ?? "";
                Auth.UserName = u.GetProperty("display_name").GetString() ?? u.GetProperty("login").GetString() ?? "";
                Auth.Login = u.GetProperty("login").GetString() ?? "";
                Secrets.Save();
                return;
            }
            var msg = t.TryGetProperty("message", out var m) ? m.GetString() : "";
            if (msg == "slow_down") interval += 5;
            else if (msg != "authorization_pending") throw new InvalidOperationException("Twitch : " + msg);
        }
        throw new TimeoutException("Twitch : code expiré, recommence");
    }

    protected override async Task RefreshAsync(CancellationToken ct) =>
        Store(await PostFormAsync(OAuth + "/token", new() { ["grant_type"] = "refresh_token", ["refresh_token"] = Auth.Refresh, ["client_id"] = ClientId }, ct));

    /// <summary>EventSub events shown in the chat: (type, version, right needed, also needs the moderator id)</summary>
    public static readonly (string Type, string Version, string Scope, bool Moderator)[] EventTypes =
    {
        ("channel.channel_points_custom_reward_redemption.add", "1", "channel:read:redemptions", false),
        ("channel.follow", "2", "moderator:read:followers", true),
        ("channel.hype_train.begin", "2", "channel:read:hype_train", false),
        ("channel.hype_train.end", "2", "channel:read:hype_train", false),
        ("channel.poll.begin", "1", "channel:read:polls", false),
        ("channel.poll.end", "1", "channel:read:polls", false),
        ("channel.prediction.begin", "1", "channel:read:predictions", false),
        ("channel.prediction.lock", "1", "channel:read:predictions", false),
        ("channel.prediction.end", "1", "channel:read:predictions", false),
        ("automod.message.hold", "2", "moderator:manage:automod", true),
    };

    /// <summary>asks Twitch to push these events of the channel to this EventSub WebSocket session (only those whose right was granted)</summary>
    /// <returns>the types that were subscribed</returns>
    public async Task<HashSet<string>> SubscribeEventsAsync(string sessionId, CancellationToken ct)
    {
        var done = new HashSet<string>();
        foreach (var (type, version, scope, moderator) in EventTypes)
        {
            if (!HasScope(scope)) continue;
            try
            {
                await SendAsync(HttpMethod.Post, "/eventsub/subscriptions", new
                {
                    type, version,
                    condition = moderator ? (object)new { broadcaster_user_id = Auth.UserId, moderator_user_id = Auth.UserId } : new { broadcaster_user_id = Auth.UserId },
                    transport = new { method = "websocket", session_id = sessionId },
                }, ct);
                done.Add(type);
            }
            catch (Exception e) { RunLog.Write($"EventSub {type} : {e.Message}"); }
        }
        return done;
    }

    // ---- during the live

    public override async Task<int?> ViewersAsync(CancellationToken ct)
    {
        var d = (await SendAsync(HttpMethod.Get, "/streams?user_id=" + Auth.UserId, null, ct)).GetProperty("data");
        return d.GetArrayLength() > 0 ? d[0].GetProperty("viewer_count").GetInt32() : null;
    }

    /// <returns>the address of the new clip</returns>
    public async Task<string> ClipAsync(CancellationToken ct)
    {
        var r = await SendAsync(HttpMethod.Post, $"/clips?broadcaster_id={Auth.UserId}", null, ct);
        return "https://clips.twitch.tv/" + r.GetProperty("data")[0].GetProperty("id").GetString();
    }

    public Task MarkerAsync(string description, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "/streams/markers", new { user_id = Auth.UserId, description = description.Length > 140 ? description[..140] : description }, ct);

    public Task RaidAsync(string toUserId, CancellationToken ct) => SendAsync(HttpMethod.Post, $"/raids?from_broadcaster_id={Auth.UserId}&to_broadcaster_id={toUserId}", null, ct);

    public Task CancelRaidAsync(CancellationToken ct) => SendAsync(HttpMethod.Delete, $"/raids?broadcaster_id={Auth.UserId}", null, ct);

    public Task ShoutoutAsync(string toUserId, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"/chat/shoutouts?from_broadcaster_id={Auth.UserId}&to_broadcaster_id={toUserId}&moderator_id={Auth.UserId}", null, ct);

    /// <param name="color">primary (channel colour), blue, green, orange or purple</param>
    public Task AnnounceAsync(string message, string color, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"/chat/announcements?broadcaster_id={Auth.UserId}&moderator_id={Auth.UserId}", new { message = message.Length > 500 ? message[..500] : message, color }, ct);

    /// <summary>accepts or refuses a message held by AutoMod</summary>
    public Task AutomodAsync(string messageId, bool allow, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "/moderation/automod/message", new { user_id = Auth.UserId, msg_id = messageId, action = allow ? "ALLOW" : "DENY" }, ct);

    async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, Api + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(ct));
        req.Headers.Add("Client-Id", ClientId);
        if (body != null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var r = await Http.SendAsync(req, ct);
        return await ReadAsync("Twitch", r, ct);
    }

    // ---- moderation (the streamer is the moderator of their own channel)
    string Mod => $"broadcaster_id={Auth.UserId}&moderator_id={Auth.UserId}";

    /// <param name="seconds">timeout length, null for a ban</param>
    public Task BanAsync(string userId, int? seconds, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"/moderation/bans?{Mod}", new { data = seconds == null ? (object)new { user_id = userId } : new { user_id = userId, duration = Math.Clamp(seconds.Value, 1, 1209600) } }, ct);

    public Task UnbanAsync(string userId, CancellationToken ct) => SendAsync(HttpMethod.Delete, $"/moderation/bans?{Mod}&user_id={Uri.EscapeDataString(userId)}", null, ct);

    /// <param name="path">moderation/moderators or channels/vips</param>
    public Task SetRoleAsync(string path, string userId, bool give, CancellationToken ct) =>
        SendAsync(give ? HttpMethod.Post : HttpMethod.Delete, $"/{path}?broadcaster_id={Auth.UserId}&user_id={Uri.EscapeDataString(userId)}", null, ct);

    /// <param name="messageId">null clears the whole chat</param>
    public Task DeleteMessageAsync(string? messageId, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, $"/moderation/chat?{Mod}" + (messageId == null ? "" : "&message_id=" + Uri.EscapeDataString(messageId)), null, ct);

    /// <summary>the emotes of Twitch itself and of the streamer's channel: (name, image url)</summary>
    public async Task<List<(string Name, string Url)>> EmotesAsync(CancellationToken ct)
    {
        var list = new List<(string, string)>();
        foreach (var path in new[] { "/chat/emotes/global", "/chat/emotes?broadcaster_id=" + Auth.UserId })
            foreach (var e in (await SendAsync(HttpMethod.Get, path, null, ct)).GetProperty("data").EnumerateArray())
                list.Add((e.GetProperty("name").GetString() ?? "", $"https://static-cdn.jtvnw.net/emoticons/v2/{e.GetProperty("id").GetString()}/default/dark/2.0"));
        return list;
    }

    public async Task<string?> UserIdByLoginAsync(string login, CancellationToken ct)
    {
        var d = (await SendAsync(HttpMethod.Get, "/users?login=" + Uri.EscapeDataString(login.TrimStart('@')), null, ct)).GetProperty("data");
        return d.GetArrayLength() > 0 ? d[0].GetProperty("id").GetString() : null;
    }

    /// <summary>badge images: "set/version" -> url (global badges, then the channel's own: subscriber months, bits...)</summary>
    public async Task<Dictionary<string, string>> BadgeUrlsAsync(CancellationToken ct)
    {
        var map = new Dictionary<string, string>();
        foreach (var path in new[] { "/chat/badges/global", "/chat/badges?broadcaster_id=" + Auth.UserId })
        {
            var r = await SendAsync(HttpMethod.Get, path, null, ct);
            foreach (var set in r.GetProperty("data").EnumerateArray())
                foreach (var v in set.GetProperty("versions").EnumerateArray())
                    map[$"{set.GetProperty("set_id").GetString()}/{v.GetProperty("id").GetString()}"] = v.GetProperty("image_url_1x").GetString()!;
        }
        return map;
    }

    /// <summary>profile picture of a Twitch channel (shown in the chat for the messages of a shared chat)</summary>
    public async Task<string?> AvatarUrlAsync(string userId, CancellationToken ct)
    {
        var data = (await SendAsync(HttpMethod.Get, "/users?id=" + Uri.EscapeDataString(userId), null, ct)).GetProperty("data");
        return data.GetArrayLength() > 0 ? data[0].GetProperty("profile_image_url").GetString() : null;
    }

    /// <summary>the chat login (IRC): stored at connection, read from Helix for accounts connected before the chat existed</summary>
    public async Task<string> LoginAsync(CancellationToken ct)
    {
        if (Auth.Login != "") return Auth.Login;
        var u = (await SendAsync(HttpMethod.Get, "/users", null, ct)).GetProperty("data")[0];
        Auth.Login = u.GetProperty("login").GetString() ?? "";
        Secrets.Save();
        return Auth.Login;
    }

    public override async Task<LiveInfo> GetLiveAsync(CancellationToken ct)
    {
        var c = (await SendAsync(HttpMethod.Get, "/channels?broadcaster_id=" + Auth.UserId, null, ct)).GetProperty("data")[0];
        return new LiveInfo
        {
            Title = c.GetProperty("title").GetString() ?? "",
            GameName = c.GetProperty("game_name").GetString() ?? "",
            Tags = c.TryGetProperty("tags", out var t) ? t.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : new(),
        };
    }

    public override async Task<string?> SetLiveAsync(string? title, string? gameName, List<string>? tags, CancellationToken ct)
    {
        var body = new Dictionary<string, object>();
        string? warning = null;
        if (title != null) body["title"] = title;
        if (tags != null) body["tags"] = tags;
        if (!string.IsNullOrWhiteSpace(gameName))
        {
            if (await ResolveGameAsync(gameName, ct) is { } id) body["game_id"] = id.ToString();
            else warning = NotFound(gameName);
        }
        if (body.Count > 0) await SendAsync(new HttpMethod("PATCH"), "/channels?broadcaster_id=" + Auth.UserId, body, ct);
        return warning;
    }

    static List<GameEntry> Games(JsonElement data) => data.EnumerateArray()
        .Where(g => long.TryParse(g.GetProperty("id").GetString(), out _))
        .Select(g => new GameEntry { Name = g.GetProperty("name").GetString() ?? "", TwitchId = long.Parse(g.GetProperty("id").GetString()!) }).ToList();

    public override async Task<List<GameEntry>> SearchGamesAsync(string query, CancellationToken ct) =>
        Games((await SendAsync(HttpMethod.Get, "/search/categories?first=20&query=" + Uri.EscapeDataString(query), null, ct)).GetProperty("data"));

    public override async Task<List<GameEntry>> ListGamesAsync(CancellationToken ct)
    {
        var all = new List<GameEntry>();
        string cursor = "";
        for (int page = 0; page < 5; page++) // the 500 most watched categories
        {
            var r = await SendAsync(HttpMethod.Get, "/games/top?first=100" + (cursor == "" ? "" : "&after=" + Uri.EscapeDataString(cursor)), null, ct);
            all.AddRange(Games(r.GetProperty("data")));
            cursor = r.TryGetProperty("pagination", out var p) && p.TryGetProperty("cursor", out var c) ? c.GetString() ?? "" : "";
            if (cursor == "") break;
        }
        return all;
    }

    /// <summary>titles of the latest past broadcasts (VODs); Twitch does not give the game there</summary>
    public override async Task<List<HistoryEntry>> RecentLivesAsync(CancellationToken ct)
    {
        var r = await SendAsync(HttpMethod.Get, $"/videos?user_id={Auth.UserId}&type=archive&first={StreamingStore.HistorySize}", null, ct);
        return r.GetProperty("data").EnumerateArray().Select(v => new HistoryEntry
        {
            Title = v.GetProperty("title").GetString() ?? "",
            Date = DateTime.TryParse(v.GetProperty("created_at").GetString(), out var d) ? d.ToLocalTime() : DateTime.Now,
            Source = "Twitch (VOD)",
        }).ToList();
    }
}

/// <summary>Kick: OAuth 2.1 with PKCE through a local callback, public API (docs.kick.com).</summary>
sealed class KickPlatform : Platform
{
    static string Api => Environment.GetEnvironmentVariable("STREAMLAUNCHER_KICK_API") ?? "https://api.kick.com/public";
    static string OAuth => Environment.GetEnvironmentVariable("STREAMLAUNCHER_KICK_AUTH") ?? "https://id.kick.com/oauth";
    public const int CallbackPort = 43117;
    public const string RedirectUri = "http://localhost:43117/callback"; // to declare as-is in the Kick application settings
    protected override string[] WantedScopes => new[] { "chat:write", "events:subscribe" };
    const string Scope = "channel:read channel:write";
    const string ChatScope = "channel:read channel:write chat:write events:subscribe"; // chat:write and events:subscribe must be enabled on the Kick application
    const string ModScope = ChatScope + " moderation:ban moderation:chat_message:manage"; // moderation too (optional: also to enable on the Kick application)
    const string SendScope = "channel:read channel:write chat:write";

    protected override string DefaultClientId => BuiltIn.KickId;
    protected override string DefaultClientSecret => BuiltIn.KickSecret;
    public override string Id => "kick";
    public override string Name => "Kick";
    public override bool NeedsSecret => true;
    protected override long? IdOf(GameEntry g) => g.KickId;

    static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>asks for the chat right too; if Kick refuses it (not enabled on the application), connects again without it</summary>
    public override async Task ConnectAsync(Action<string> info, CancellationToken ct)
    {
        foreach (var scope in new[] { ModScope, ChatScope, SendScope })
        {
            try { await ConnectWithAsync(scope, info, ct); return; }
            catch (InvalidOperationException e) when (e.Message.StartsWith("Kick : ")) { }
        }
        await ConnectWithAsync(Scope, info, ct);
    }

    async Task ConnectWithAsync(string scope, Action<string> info, CancellationToken ct)
    {
        var verifier = B64Url(RandomNumberGenerator.GetBytes(48));
        var challenge = B64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = B64Url(RandomNumberGenerator.GetBytes(16));
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{CallbackPort}/");
        listener.Start();

        info("Autorise l'application dans la page Kick qui s'ouvre…\n\n(en attente de ton autorisation)");
        OpenBrowser($"{OAuth}/authorize?client_id={Uri.EscapeDataString(ClientId)}&response_type=code&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
            $"&scope={Uri.EscapeDataString(scope)}&code_challenge={challenge}&code_challenge_method=S256&state={state}");

        using var reg = ct.Register(listener.Stop);
        string code;
        while (true)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync(); }
            catch { ct.ThrowIfCancellationRequested(); throw; }
            var q = ctx.Request.QueryString;
            bool ok = q["code"] != null && q["state"] == state;
            var html = Encoding.UTF8.GetBytes(ok ? "<html><body style='font-family:Segoe UI'><h3>Connexion réussie.</h3>Tu peux fermer cet onglet et revenir à Stream Launcher.</body></html>"
                : "<html><body style='font-family:Segoe UI'>Requête ignorée.</body></html>");
            ctx.Response.ContentType = "text/html; charset=utf-8";
            await ctx.Response.OutputStream.WriteAsync(html, ct);
            ctx.Response.Close();
            if (q["error"] != null) throw new InvalidOperationException("Kick : " + q["error"]);
            if (!ok) continue; // favicon & co
            code = q["code"]!;
            break;
        }

        using var r = await Http.PostAsync(OAuth + "/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["client_id"] = ClientId, ["client_secret"] = Secret,
            ["redirect_uri"] = RedirectUri, ["code_verifier"] = verifier,
        }), ct);
        Store(await ReadAsync("Kick", r, ct));
        var me = (await SendAsync(HttpMethod.Get, "/v1/channels", null, ct)).GetProperty("data")[0];
        Auth.UserId = me.GetProperty("broadcaster_user_id").GetRawText();
        Auth.UserName = me.GetProperty("slug").GetString() ?? "";
        Secrets.Save();
    }

    protected override async Task RefreshAsync(CancellationToken ct)
    {
        using var r = await Http.PostAsync(OAuth + "/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token", ["refresh_token"] = Auth.Refresh, ["client_id"] = ClientId, ["client_secret"] = Secret,
        }), ct);
        Store(await ReadAsync("Kick", r, ct));
    }

    async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, Api + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(ct));
        if (body != null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var r = await Http.SendAsync(req, ct);
        return await ReadAsync("Kick", r, ct);
    }

    public override async Task<LiveInfo> GetLiveAsync(CancellationToken ct)
    {
        var c = (await SendAsync(HttpMethod.Get, "/v1/channels", null, ct)).GetProperty("data")[0];
        return new LiveInfo
        {
            Title = c.GetProperty("stream_title").GetString() ?? "",
            GameName = c.TryGetProperty("category", out var cat) && cat.ValueKind == JsonValueKind.Object ? cat.GetProperty("name").GetString() ?? "" : "",
            Tags = c.TryGetProperty("stream", out var s) && s.TryGetProperty("custom_tags", out var t) && t.ValueKind == JsonValueKind.Array
                ? t.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : new(),
        };
    }

    async Task<bool> IsLiveAsync(CancellationToken ct)
    {
        var r = await SendAsync(HttpMethod.Get, "/v1/livestreams?broadcaster_user_id=" + Auth.UserId, null, ct);
        return r.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Array && d.GetArrayLength() > 0;
    }

    CancellationTokenSource? watch;

    /// <summary>Kick resets title, category and tags when the stream starts: the values are sent again once it is on air (checked every 30 s, 12 h at most)</summary>
    void WatchStart(string? title, string? gameName, List<string>? tags)
    {
        watch?.Cancel();
        var cts = watch = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                for (var end = DateTime.UtcNow.AddHours(12); DateTime.UtcNow < end && Connected; await Task.Delay(TimeSpan.FromSeconds(30), cts.Token))
                {
                    try { if (!await IsLiveAsync(cts.Token)) continue; } catch (OperationCanceledException) { throw; } catch { continue; }
                    for (int i = 0; i < 3; i++) // Kick may reset a few seconds after the start: send, then check
                    {
                        await Task.Delay(TimeSpan.FromSeconds(i == 0 ? 15 : 20), cts.Token);
                        await SetNowAsync(title, gameName, tags, cts.Token);
                        if (string.IsNullOrEmpty(title) || (await GetLiveAsync(cts.Token)).Title == title) break;
                    }
                    Mark(Health.Ok, "Kick : live démarré, infos du stream réappliquées");
                    RunLog.Write("Kick : infos réappliquées au démarrage du live");
                    return;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Mark(Health.Error, "Kick : " + e.Message); }
        });
    }

    public override async Task<string?> SetLiveAsync(string? title, string? gameName, List<string>? tags, CancellationToken ct)
    {
        watch?.Cancel();
        var warning = await SetNowAsync(title, gameName, tags, ct);
        bool onAir;
        try { onAir = await IsLiveAsync(ct); } catch (Exception e) when (e is not OperationCanceledException) { onAir = false; }
        if (!onAir)
        {
            WatchStart(title, gameName, tags);
            warning = (warning == null ? "" : warning + " ; ") + "Kick remet ses infos à zéro au démarrage du live : elles seront renvoyées automatiquement dès qu'il démarre (laisse l'application ouverte)";
        }
        return warning;
    }

    async Task<string?> SetNowAsync(string? title, string? gameName, List<string>? tags, CancellationToken ct)
    {
        var body = new Dictionary<string, object>();
        string? warning = null;
        if (!string.IsNullOrEmpty(title)) body["stream_title"] = title;
        if (tags != null) body["custom_tags"] = tags;
        if (!string.IsNullOrWhiteSpace(gameName))
        {
            if (await ResolveGameAsync(gameName, ct) is { } id) body["category_id"] = id;
            else warning = NotFound(gameName);
        }
        if (body.Count == 0) return warning;
        var patch = new HttpMethod("PATCH");
        try { await SendAsync(patch, "/v1/channels", body, ct); }
        catch (Exception e) when (body.Count > 1 && e.Message.Contains("500"))
        {
            // Kick answers 500 without saying which field it dislikes: send them one by one, report the refused ones
            var ok = new List<string>(); var ko = new List<string>(); string? last = null;
            foreach (var kv in body)
            {
                try { await SendAsync(patch, "/v1/channels", new Dictionary<string, object> { [kv.Key] = kv.Value }, ct); ok.Add(Label(kv.Key)); }
                catch (Exception e2)
                {
                    // the id of the dictionary (v2 list) may not be the one the channel update takes: retry with the id of the v1 search
                    if (kv.Key == "category_id" && gameName != null
                        && GameDict.Best(await SearchGamesAsync(gameName, ct), gameName)?.KickId is { } v1 && !v1.Equals(kv.Value))
                    {
                        try { await SendAsync(patch, "/v1/channels", new Dictionary<string, object> { [kv.Key] = v1 }, ct); ok.Add(Label(kv.Key)); continue; }
                        catch (Exception e3) { e2 = e3; }
                    }
                    ko.Add(Label(kv.Key)); last = e2.Message;
                }
            }
            if (ok.Count == 0) throw new InvalidOperationException(last ?? e.Message);
            if (ko.Count > 0) warning = (warning == null ? "" : warning + " ; ") + $"refusé par Kick : {string.Join(", ", ko)} (appliqué : {string.Join(", ", ok)}) — {last}";
        }
        return warning;

        static string Label(string k) => k switch { "stream_title" => "titre", "category_id" => "jeu", _ => "tags" };
    }

    /// <summary>makes Kick send these events of the streamer's channel as webhooks to the relay (only the missing ones are created)</summary>
    public async Task SubscribeEventsAsync(string[] names, CancellationToken ct)
    {
        var list = await SendAsync(HttpMethod.Get, "/v1/events/subscriptions?broadcaster_user_id=" + Auth.UserId, null, ct);
        var have = list.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Array
            ? d.EnumerateArray().Select(x => x.TryGetProperty("event", out var e) ? e.GetString() : null).ToHashSet() : new HashSet<string?>();
        var missing = names.Where(n => !have.Contains(n)).Select(n => new { name = n, version = 1 }).ToArray();
        if (missing.Length == 0) return;
        var r = await SendAsync(HttpMethod.Post, "/v1/events/subscriptions", new { broadcaster_user_id = long.Parse(Auth.UserId), events = missing, method = "webhook" }, ct);
        if (r.TryGetProperty("data", out var res) && res.ValueKind == JsonValueKind.Array)
            foreach (var x in res.EnumerateArray())
                if (x.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String && err.GetString() is { Length: > 0 } msg)
                {
                    var name = x.GetProperty("name").GetString();
                    RunLog.Write($"Kick : abonnement à {name} refusé ({msg})");
                    if (name == "chat.message.sent") throw new InvalidOperationException($"Kick : lecture du chat refusée ({msg})"); // the other events are optional
                }
    }

    // ---- moderation
    /// <param name="minutes">timeout length (1 to 10080), null for a ban</param>
    public Task BanAsync(long userId, int? minutes, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "/v1/moderation/bans", minutes == null
            ? new { broadcaster_user_id = long.Parse(Auth.UserId), user_id = userId }
            : (object)new { broadcaster_user_id = long.Parse(Auth.UserId), user_id = userId, duration = minutes.Value }, ct);

    public Task UnbanAsync(long userId, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, "/v1/moderation/bans", new { broadcaster_user_id = long.Parse(Auth.UserId), user_id = userId }, ct);

    public override async Task<int?> ViewersAsync(CancellationToken ct)
    {
        var r = await SendAsync(HttpMethod.Get, "/v1/livestreams?broadcaster_user_id=" + Auth.UserId, null, ct);
        return r.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Array && d.GetArrayLength() > 0 && d[0].TryGetProperty("viewer_count", out var v) ? v.GetInt32() : null;
    }

    public async Task<string?> UserIdBySlugAsync(string slug, CancellationToken ct)
    {
        var r = await SendAsync(HttpMethod.Get, "/v1/channels?slug=" + Uri.EscapeDataString(slug.TrimStart('@')), null, ct);
        return r.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Array && d.GetArrayLength() > 0 ? d[0].GetProperty("broadcaster_user_id").GetInt64().ToString() : null;
    }

    public Task DeleteMessageAsync(string messageId, CancellationToken ct) => SendAsync(HttpMethod.Delete, "/v1/chat/" + Uri.EscapeDataString(messageId), null, ct);

    /// <summary>a chat message as the streamer, in their own channel (scope chat:write)</summary>
    public async Task SendChatAsync(string text, string? replyTo, CancellationToken ct)
    {
        var body = new Dictionary<string, object> { ["broadcaster_user_id"] = long.Parse(Auth.UserId), ["content"] = text, ["type"] = "user" };
        if (replyTo != null) body["reply_to_message_id"] = replyTo;
        var r = await SendAsync(HttpMethod.Post, "/v1/chat", body, ct);
        if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty("data", out var d) && d.TryGetProperty("is_sent", out var ok) && !ok.GetBoolean())
            throw new InvalidOperationException("Kick : message non envoyé");
    }

    static List<GameEntry> Games(JsonElement data) => data.EnumerateArray()
        .Select(g => new GameEntry { Name = g.GetProperty("name").GetString() ?? "", KickId = g.GetProperty("id").GetInt64() }).ToList();

    // the keyword search only exists in v1 (marked deprecated by Kick): the dictionary (v2 list) is the fallback
    public override async Task<List<GameEntry>> SearchGamesAsync(string query, CancellationToken ct) =>
        Games((await SendAsync(HttpMethod.Get, "/v1/categories?q=" + Uri.EscapeDataString(query), null, ct)).GetProperty("data"));

    public override async Task<List<GameEntry>> ListGamesAsync(CancellationToken ct)
    {
        var all = new List<GameEntry>();
        string cursor = "";
        for (int page = 0; page < 5; page++)
        {
            var r = await SendAsync(HttpMethod.Get, "/v2/categories?limit=1000" + (cursor == "" ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), null, ct);
            all.AddRange(Games(r.GetProperty("data")));
            cursor = r.TryGetProperty("pagination", out var p) && p.TryGetProperty("next_cursor", out var c) ? c.GetString() ?? "" : "";
            if (cursor == "") break;
        }
        return all;
    }
}

static class Streaming
{
    public static readonly Platform[] Platforms = { new TwitchPlatform(), new KickPlatform(), new YouTubePlatform() };
    public static IEnumerable<Platform> Connected => Platforms.Where(p => p.Connected);
    /// <summary>where an update goes: the connected platforms whose switch is on</summary>
    public static IEnumerable<Platform> Targets => Connected.Where(p => !StreamingStore.Current.Skipped.Contains(p.Id));

    /// <summary>tags the platforms accept: letters and digits only, 25 characters, 10 at most</summary>
    public static List<string> NormalizeTags(string text) => text.Split(new[] { ',', ';', '#', '\n' }, StringSplitOptions.RemoveEmptyEntries)
        .Select(t => new string(t.Where(char.IsLetterOrDigit).ToArray()))
        .Where(t => t != "").Select(t => t.Length > 25 ? t[..25] : t)
        .Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToList();

    /// <summary>same title, game and tags on every connected platform; null fields stay unchanged</summary>
    /// <returns>one line per platform (done, warning or error)</returns>
    public static async Task<List<(Platform P, string? Warning, Exception? Error)>> ApplyAsync(string? title, string? game, List<string>? tags, IEnumerable<Platform>? only = null, CancellationToken ct = default)
    {
        var results = new List<(Platform, string?, Exception?)>();
        foreach (var p in (only ?? Targets).Where(x => x.Connected)) // "only": the retry after a failure targets just the platforms that failed
        {
            try
            {
                results.Add((p, await p.SetLiveAsync(title, game, tags, ct), null));
                p.Mark(Health.Ok, $"{p.Name} : connexion opérationnelle ({p.UserName})");
            }
            catch (Exception e)
            {
                results.Add((p, null, e));
                p.Mark(Health.Error, $"{p.Name} : {e.Message}");
            }
        }
        return results;
    }

    /// <summary>remembers what the channel is currently set to (called when a live starts)</summary>
    public static async Task SnapshotAsync()
    {
        var p = Connected.FirstOrDefault();
        if (p == null) return;
        var info = await p.GetLiveAsync(CancellationToken.None);
        if (info.Title == "") return;
        StreamingStore.Current.AddHistory(new HistoryEntry { Title = info.Title, GameName = info.GameName, Tags = info.Tags, Source = p.Name });
    }

    /// <summary>games matching the text: the dictionary first, then the connected platforms (what they return joins the dictionary)</summary>
    public static async Task<List<GameEntry>> SearchGamesAsync(string text, CancellationToken ct)
    {
        var dict = GameDict.Current;
        if (text.Trim().Length >= 2)
        {
            foreach (var p in Connected)
                try { dict.Merge(await p.SearchGamesAsync(text, ct)); } catch (OperationCanceledException) { throw; } catch { }
            dict.Save();
        }
        return dict.Find(text);
    }

    /// <summary>re-reads the category lists of every connected platform into the dictionary</summary>
    public static async Task<int> RefreshGamesAsync(CancellationToken ct = default)
    {
        var dict = GameDict.Current;
        foreach (var p in Connected)
            try { dict.Merge(await p.ListGamesAsync(ct)); } catch (OperationCanceledException) { throw; } catch (Exception e) { RunLog.Write($"dictionnaire des jeux ({p.Name}) : {e.Message}"); }
        dict.Updated = DateTime.Now;
        dict.Save();
        return dict.Games.Count;
    }
}
