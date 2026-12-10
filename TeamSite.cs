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

    /// <summary>accepts the token alone or the whole address copied from the site (".../api/remote/&lt;token&gt;")</summary>
    public static string TokenOf(string text)
    {
        text = text.Trim().TrimEnd('/');
        var i = text.IndexOf("/api/remote/", StringComparison.OrdinalIgnoreCase);
        if (i >= 0) text = text[(i + 12)..];
        var slash = text.IndexOf('/');
        return slash >= 0 ? text[..slash] : text;
    }

    /// <summary>checks the token against the site, then keeps it</summary>
    public static async Task<TeamState> ConnectAsync(string text, CancellationToken ct)
    {
        var token = TokenOf(text);
        if (token.Length < 16 || token.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '_'))) throw new InvalidOperationException("jeton invalide : copie l'adresse de la télécommande affichée dans le panel du site");
        var state = await SendAsync(token, HttpMethod.Get, "/state", null, ct);
        Auth.Access = token;
        Auth.UserName = state.Channel;
        Secrets.Save();
        return state;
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

    static string Token() => Connected ? Auth.Access : throw new InvalidOperationException("site Team Rimfire non connecté (Paramètres > Connecter le site Team Rimfire)");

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
            throw new InvalidOperationException("site Team Rimfire : " + (r.StatusCode == System.Net.HttpStatusCode.NotFound ? "jeton refusé (régénéré sur le site ?), reconnecte le site" : msg ?? $"erreur {(int)r.StatusCode}"));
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
        if (!TeamSite.Connected) { MessageBox.Show("Connecte d'abord le site Team Rimfire : menu Paramètres > Connecter le site Team Rimfire."); return value; }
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
