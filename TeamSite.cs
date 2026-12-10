using System.Net.Http;
using System.Text;
using System.Text.Json;

/// <summary>
/// Remote control of the Team Rimfire site: channel point rewards and alerts, all at once (the site's general pause / general switch).
/// Twitch only lets the app that created a reward change it, so everything goes through the site, with a secret token
/// (generated in the site's panel, in "Télécommande Stream Launcher") that stands for the login. The token is kept encrypted like the platform tokens.
/// </summary>
static class TeamSite
{
    const string DefaultUrl = "https://www.rimfire.fr";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    static PlatformAuth Auth => Secrets.Of("team-rimfire"); // Access = token, UserName = channel

    static string BaseUrl => (Environment.GetEnvironmentVariable("STREAMLAUNCHER_TEAM_URL") ?? DefaultUrl).TrimEnd('/');

    public static bool Connected => Auth.Access != "";
    public static string Channel => Auth.UserName;

    /// <summary>
    /// Links the app to the streamer's site account (device code flow, like Twitch): the browser opens on the site, the streamer logs in there
    /// if needed and clicks "Autoriser", and the app receives its remote token by itself.
    /// </summary>
    public static async Task LinkAsync(Action<string> info, CancellationToken ct)
    {
        var start = await PostAsync("/api/remote/link/start", new { }, ct);
        var userCode = start.GetProperty("userCode").GetString() ?? "";
        var device = start.GetProperty("deviceCode").GetString() ?? "";
        var url = start.GetProperty("url").GetString() ?? "";
        int interval = start.TryGetProperty("interval", out var iv) ? Math.Max(1, iv.GetInt32()) : 3;
        var end = DateTime.UtcNow.AddSeconds(start.TryGetProperty("expiresIn", out var ex) ? ex.GetInt32() : 600);
        // only the path and the code of the returned address are used: the site can write its internal host there (behind its proxy), the app already knows the public one
        if (!Uri.TryCreate(url, UriKind.Absolute, out var given) || !given.AbsolutePath.StartsWith("/lier-stream-launcher", StringComparison.Ordinal))
            throw new InvalidOperationException("site Team Rimfire : adresse de liaison invalide");
        var page = new Uri(BaseUrl + given.PathAndQuery);
        info($"Dans la page du site qui s'ouvre, connecte-toi si besoin, vérifie que le code est :\n\n{userCode}\n\npuis clique « Autoriser » (en attente…)");
        if (Environment.GetEnvironmentVariable("STREAMLAUNCHER_NO_BROWSER") != null) File.WriteAllText(Path.Combine(Json.Dir, "last-browser-url.txt"), url); // tests only
        else System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true });

        while (DateTime.UtcNow < end)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), ct);
            var r = await PostAsync("/api/remote/link/poll", new { deviceCode = device }, ct);
            switch (r.GetProperty("status").GetString())
            {
                case "linked":
                    Auth.Access = r.GetProperty("token").GetString() ?? "";
                    Auth.UserName = r.TryGetProperty("channel", out var ch) ? ch.GetString() ?? "" : "";
                    Secrets.Save();
                    return;
                case "denied": throw new InvalidOperationException("liaison refusée sur le site");
                case "expired": throw new TimeoutException("code expiré, recommence");
            }
        }
        throw new TimeoutException("code expiré, recommence");
    }

    static async Task<JsonElement> PostAsync(string path, object body, CancellationToken ct)
    {
        using var r = await Http.PostAsync(BaseUrl + path, new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"), ct);
        var text = await r.Content.ReadAsStringAsync(ct);
        if (!r.IsSuccessStatusCode)
        {
            string? msg = null;
            try { msg = JsonDocument.Parse(text).RootElement.GetProperty("error").GetString(); } catch { }
            throw new InvalidOperationException("site Team Rimfire : " + (msg ?? $"erreur {(int)r.StatusCode}"));
        }
        using var d = JsonDocument.Parse(text);
        return d.RootElement.Clone();
    }

    /// <summary>a section of the site's streamer panel (Id is what "?section=" takes), possibly with sub-sections</summary>
    public record PanelSection(string Id, string Label, List<PanelSection> Children);

    /// <summary>the panel menu, as the site shows it to this streamer (rights, beta...)</summary>
    public static async Task<List<PanelSection>> SectionsAsync(CancellationToken ct)
    {
        using var r = await Http.GetAsync($"{BaseUrl}/api/remote/{Uri.EscapeDataString(Token())}/sections", ct);
        var text = await r.Content.ReadAsStringAsync(ct);
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException("site Team Rimfire : " + (r.StatusCode == System.Net.HttpStatusCode.NotFound ? "liaison refusée (jeton régénéré sur le site ?), lie de nouveau le site" : $"erreur {(int)r.StatusCode}"));
        using var d = JsonDocument.Parse(text);
        static List<PanelSection> Read(JsonElement a) => a.EnumerateArray().Select(e => new PanelSection(
            e.GetProperty("id").GetString() ?? "", e.GetProperty("label").GetString() ?? "",
            e.TryGetProperty("children", out var c) && c.ValueKind == JsonValueKind.Array ? Read(c) : new())).ToList();
        return Read(d.RootElement.GetProperty("sections"));
    }

    /// <summary>one-time address (valid a few seconds) that opens the panel already logged in, on the given section</summary>
    public static async Task<Uri> PanelUrlAsync(string? section, CancellationToken ct)
    {
        var r = await PostAsync($"/api/remote/{Uri.EscapeDataString(Token())}/panel", new { section }, ct);
        // like the link address: only path and query are kept, the host is the one the app knows
        var given = new Uri(r.GetProperty("url").GetString() ?? "", UriKind.Absolute);
        if (!given.AbsolutePath.StartsWith("/api/remote/panel-login", StringComparison.Ordinal)) throw new InvalidOperationException("site Team Rimfire : adresse du panel invalide");
        return new Uri(BaseUrl + given.PathAndQuery);
    }

    public static string SiteHost => new Uri(BaseUrl).Host;

    public static void Disconnect()
    {
        Auth.Access = Auth.UserName = "";
        Secrets.Save();
    }

    /// <summary>reward pause: enabled = rewards available again, false = all paused (each reward keeps its own setting)</summary>
    public static Task RewardsAsync(bool enabled, CancellationToken ct) => SendAsync(Token(), "/rewards", new { enabled, all = true }, ct);

    /// <summary>general switch of the alerts</summary>
    public static Task AlertsAsync(bool enabled, CancellationToken ct) => SendAsync(Token(), "/alerts", new { enabled, all = true }, ct);

    static string Token() => Connected ? Auth.Access : throw new InvalidOperationException("site Team Rimfire non lié (Paramètres > Lier le site Team Rimfire)");

    static async Task SendAsync(string token, string path, object body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/api/remote/{Uri.EscapeDataString(token)}{path}") { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        using var r = await Http.SendAsync(req, ct);
        if (r.IsSuccessStatusCode) return;
        string? msg = null;
        try { msg = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("error").GetString(); } catch { }
        throw new InvalidOperationException("site Team Rimfire : " + (r.StatusCode == System.Net.HttpStatusCode.NotFound ? "liaison refusée (jeton régénéré sur le site ?), lie de nouveau le site" : msg ?? $"erreur {(int)r.StatusCode}"));
    }
}
