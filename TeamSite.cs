using System.ComponentModel;
using System.Drawing.Design;
using System.Net.Http;
using System.Text;
using System.Text.Json;

/// <summary>a channel point reward of the Team Rimfire site</summary>
record TeamReward(string Id, string Title, bool Enabled);
/// <summary>an alert type of the Team Rimfire site (follow, sub, raid...)</summary>
record TeamAlert(string Type, string Label, bool Enabled);
record TeamState(string Channel, bool RewardsPaused, List<TeamReward> Rewards, bool AlertsEnabled, List<TeamAlert> Alerts);

/// <summary>
/// Remote control of the Team Rimfire site: channel point rewards and alerts, one by one or all at once.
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

    public static void Disconnect()
    {
        Auth.Access = Auth.UserName = "";
        Secrets.Save();
    }

    public static Task<TeamState> StateAsync(CancellationToken ct) => SendAsync(Token(), HttpMethod.Get, "/state", null, ct);

    /// <param name="ids">reward ids; null = all the rewards at once (the site's general pause)</param>
    public static Task<TeamState> RewardsAsync(bool enabled, string[]? ids, CancellationToken ct) =>
        SendAsync(Token(), HttpMethod.Post, "/rewards", ids == null ? new { enabled, all = true } : new { enabled, ids }, ct);

    /// <param name="types">alert types; null = all the alerts at once (the site's general switch)</param>
    public static Task<TeamState> AlertsAsync(bool enabled, string[]? types, CancellationToken ct) =>
        SendAsync(Token(), HttpMethod.Post, "/alerts", types == null ? new { enabled, all = true } : new { enabled, types }, ct);

    static string Token() => Connected ? Auth.Access : throw new InvalidOperationException("site Team Rimfire non lié (Paramètres > Lier le site Team Rimfire)");

    static async Task<TeamState> SendAsync(string token, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, $"{BaseUrl}/api/remote/{Uri.EscapeDataString(token)}{path}");
        if (body != null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var r = await Http.SendAsync(req, ct);
        var text = await r.Content.ReadAsStringAsync(ct);
        if (!r.IsSuccessStatusCode)
        {
            string? msg = null;
            try { msg = JsonDocument.Parse(text).RootElement.GetProperty("error").GetString(); } catch { }
            throw new InvalidOperationException("site Team Rimfire : " + (r.StatusCode == System.Net.HttpStatusCode.NotFound ? "liaison refusée (jeton régénéré sur le site ?), lie de nouveau le site" : msg ?? $"erreur {(int)r.StatusCode}"));
        }
        return Parse(text);
    }

    static TeamState Parse(string json)
    {
        using var d = JsonDocument.Parse(json);
        var r = d.RootElement;
        var rw = r.GetProperty("rewards");
        var al = r.GetProperty("alerts");
        return new TeamState(
            r.TryGetProperty("channel", out var c) ? c.GetString() ?? "" : "",
            rw.TryGetProperty("paused", out var p) && p.ValueKind == JsonValueKind.True,
            rw.GetProperty("items").EnumerateArray().Select(x => new TeamReward(x.GetProperty("id").GetString() ?? "", x.GetProperty("title").GetString() ?? "", x.GetProperty("enabled").GetBoolean())).ToList(),
            al.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.True,
            al.GetProperty("items").EnumerateArray().Select(x => new TeamAlert(x.GetProperty("type").GetString() ?? "", x.GetProperty("label").GetString() ?? "", x.GetProperty("enabled").GetBoolean())).ToList());
    }

    /// <summary>"a; b; c" as typed in the step settings -> list</summary>
    public static string[] Split(string text) => text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>Drop-down with check boxes for the rewards or alerts the site knows (read from the site when opened)</summary>
abstract class SiteListEditor : UITypeEditor
{
    /// <returns>(value kept in the step, text shown)</returns>
    protected abstract List<(string Value, string Label)> Load(TeamState state);
    protected abstract string Empty { get; }

    public override UITypeEditorEditStyle GetEditStyle(ITypeDescriptorContext? c) => UITypeEditorEditStyle.DropDown;

    public override object? EditValue(ITypeDescriptorContext? c, IServiceProvider provider, object? value)
    {
        if (provider.GetService(typeof(System.Windows.Forms.Design.IWindowsFormsEditorService)) is not System.Windows.Forms.Design.IWindowsFormsEditorService svc) return value;
        if (!TeamSite.Connected) { MessageBox.Show("Lie d'abord le site Team Rimfire : menu Paramètres > Lier le site Team Rimfire."); return value; }
        List<(string Value, string Label)> items;
        try
        {
            using var cts = new CancellationTokenSource(15000);
            items = Load(Task.Run(() => TeamSite.StateAsync(cts.Token)).GetAwaiter().GetResult());
        }
        catch (Exception e) { MessageBox.Show("Lecture impossible : " + e.Message); return value; }
        if (items.Count == 0) { MessageBox.Show(Empty); return value; }
        var chosen = TeamSite.Split(value as string ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var list = new CheckedListBox { Dock = DockStyle.Fill, CheckOnClick = true, IntegralHeight = false, BorderStyle = BorderStyle.None };
        foreach (var (v, label) in items) list.Items.Add(new Entry(v, label), chosen.Contains(v));
        var panel = new Panel { Width = 300, Height = Math.Min(320, 40 + items.Count * 20) };
        panel.Controls.Add(list);
        svc.DropDownControl(panel);
        return string.Join("; ", list.CheckedItems.Cast<Entry>().Select(x => x.Value));
    }

    sealed record Entry(string Value, string Label) { public override string ToString() => Label; }
}

sealed class RewardsEditor : SiteListEditor
{
    protected override string Empty => "Aucune récompense sur le site.";
    protected override List<(string, string)> Load(TeamState s) => s.Rewards.Select(r => (r.Title, r.Title)).ToList();
}

sealed class AlertsEditor : SiteListEditor
{
    protected override string Empty => "Aucune alerte sur le site.";
    protected override List<(string, string)> Load(TeamState s) => s.Alerts.Select(a => (a.Type, a.Label)).ToList();
}
