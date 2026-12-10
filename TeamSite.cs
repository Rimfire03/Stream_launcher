using System.ComponentModel;
using System.Drawing.Design;
using System.Net.Http;
using System.Text;
using System.Text.Json;

/// <summary>
/// Remote control of the Team Rimfire site: the modules of its streamer panel (rewards, alerts, overlays...), turned on or off.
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

    /// <summary>a module of the site's streamer panel that has an on/off switch (Id = its id in the panel)</summary>
    public record SiteModule(string Id, string Label, string Group, bool Enabled);

    static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>every module of the panel with its current state, as the site shows it to this streamer</summary>
    public static async Task<List<SiteModule>> ModulesStateAsync(CancellationToken ct)
    {
        using var r = await Http.GetAsync($"{BaseUrl}/api/remote/{Uri.EscapeDataString(Token())}/modules", ct);
        var text = await r.Content.ReadAsStringAsync(ct);
        if (!r.IsSuccessStatusCode) throw Failure(r.StatusCode, text);
        using var d = JsonDocument.Parse(text);
        var list = d.RootElement.GetProperty("modules").EnumerateArray().Select(e => new SiteModule(
            e.GetProperty("id").GetString() ?? "", e.GetProperty("label").GetString() ?? "",
            e.TryGetProperty("group", out var g) ? g.GetString() ?? "" : "", e.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True)).ToList();
        foreach (var m in list) Labels[m.Id] = m.Label;
        return list;
    }

    /// <summary>turns the given modules on or off (all or nothing: the site refuses the whole call for an unknown id)</summary>
    /// <returns>the labels of the modules the site confirms are now in the asked state; throws when the site's answer shows one that is not</returns>
    public static async Task<string[]> ModulesAsync(bool enabled, string[] ids, CancellationToken ct)
    {
        var text = await SendAsync(Token(), "/modules", new { enabled, ids }, ct);
        using var d = JsonDocument.Parse(text);
        var state = d.RootElement.GetProperty("modules").EnumerateArray().ToDictionary(
            e => e.GetProperty("id").GetString() ?? "", e => (Label: e.GetProperty("label").GetString() ?? "", On: e.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True), StringComparer.OrdinalIgnoreCase);
        foreach (var kv in state) Labels[kv.Key] = kv.Value.Label;
        var wrong = ids.Where(i => !state.TryGetValue(i, out var m) || m.On != enabled).Select(i => state.TryGetValue(i, out var m) ? m.Label : i).ToList();
        if (wrong.Count > 0) throw new InvalidOperationException($"le site n'a pas confirmé : {string.Join(", ", wrong)} (état non {(enabled ? "activé" : "désactivé")} après l'action)");
        return ids.Select(i => state[i].Label).ToArray();
    }

    public static string[] Split(string text) => text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>readable names of the saved ids (labels seen on the last read of the site, else the ids)</summary>
    public static string Names(string ids) => string.Join(", ", Split(ids).Select(i => Labels.GetValueOrDefault(i, i)));

    static Exception Failure(System.Net.HttpStatusCode code, string body)
    {
        string? msg = null;
        try { msg = JsonDocument.Parse(body).RootElement.GetProperty("error").GetString(); } catch { }
        return new InvalidOperationException("site Team Rimfire : " + (code == System.Net.HttpStatusCode.NotFound ? "liaison refusée (jeton régénéré sur le site ?), lie de nouveau le site" : msg ?? $"erreur {(int)code}"));
    }

    static string Token() => Connected ? Auth.Access : throw new InvalidOperationException("site Team Rimfire non lié (Paramètres > Lier le site Team Rimfire)");

    static async Task<string> SendAsync(string token, string path, object body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/api/remote/{Uri.EscapeDataString(token)}{path}") { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        using var r = await Http.SendAsync(req, ct);
        var text = await r.Content.ReadAsStringAsync(ct);
        if (!r.IsSuccessStatusCode) throw Failure(r.StatusCode, text);
        return text;
    }
}

/// <summary>drop-down of the panel's modules (grouped as on the site, with their current state) to tick for a "site Rimfire" step</summary>
sealed class ModulesEditor : UITypeEditor
{
    public override UITypeEditorEditStyle GetEditStyle(ITypeDescriptorContext? c) => UITypeEditorEditStyle.DropDown;

    public override object? EditValue(ITypeDescriptorContext? c, IServiceProvider provider, object? value)
    {
        if (provider.GetService(typeof(System.Windows.Forms.Design.IWindowsFormsEditorService)) is not System.Windows.Forms.Design.IWindowsFormsEditorService svc) return value;
        if (!TeamSite.Connected) { MessageBox.Show("Lie d'abord le site Team Rimfire : menu Paramètres > Lier Stream Launcher au site Team Rimfire."); return value; }
        List<TeamSite.SiteModule> modules;
        try
        {
            using var cts = new CancellationTokenSource(15000);
            modules = Task.Run(() => TeamSite.ModulesStateAsync(cts.Token)).GetAwaiter().GetResult();
        }
        catch (Exception e) { MessageBox.Show("Lecture impossible : " + e.Message); return value; }
        if (modules.Count == 0) { MessageBox.Show("Aucun module sur le site."); return value; }
        var chosen = TeamSite.Split(value as string ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var list = new CheckedListBox { Dock = DockStyle.Fill, CheckOnClick = true, IntegralHeight = false, BorderStyle = BorderStyle.None };
        list.Items.Add(new Entry("", "Tous les modules"), modules.All(m => chosen.Contains(m.Id)));
        foreach (var m in modules.OrderBy(m => m.Group == "" ? 0 : 1).ThenBy(m => m.Group))
            list.Items.Add(new Entry(m.Id, (m.Group == "" ? "" : m.Group + " › ") + m.Label + (m.Enabled ? "  (actif)" : "")), chosen.Contains(m.Id));
        list.ItemCheck += (_, e) =>
        {
            if (e.Index != 0) return;
            list.BeginInvoke(() => { for (int i = 1; i < list.Items.Count; i++) list.SetItemChecked(i, e.NewValue == CheckState.Checked); });
        };
        var panel = new Panel { Width = 420, Height = 360 };
        panel.Controls.Add(list);
        svc.DropDownControl(panel);
        return string.Join("; ", list.CheckedItems.Cast<Entry>().Where(x => x.Value != "").Select(x => x.Value));
    }

    sealed record Entry(string Value, string Label) { public override string ToString() => Label; }
}
