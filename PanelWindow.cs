using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

/// <summary>
/// The streamer panel of the Team Rimfire site in a window of the app (WebView2, the Edge engine of Windows): no browser opens,
/// no password is typed: the site gives a one-time address that logs the linked streamer in.
/// </summary>
sealed class PanelWindow : Form
{
    static PanelWindow? current;
    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(24, 22, 33) };
    readonly Label status = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Color.White, Font = Ui.Base };
    static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StreamLauncher", "panel-webview");

    PanelWindow()
    {
        Text = "Panel streamer — Team Rimfire";
        Size = new Size(1280, 860);
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Color.FromArgb(24, 22, 33);
        Controls.Add(web);
        Controls.Add(status);
        FormClosed += (_, _) => { if (current == this) current = null; web.Dispose(); };
    }

    /// <summary>opens (or reuses) the window on a section of the panel (null = the panel's home)</summary>
    public static async Task OpenAsync(IWin32Window owner, string? section)
    {
        try
        {
            using var cts = new CancellationTokenSource(20000);
            var url = await TeamSite.PanelUrlAsync(section, cts.Token);
            if (current == null || current.IsDisposed)
            {
                current = new PanelWindow { Icon = (owner as Form)?.Icon };
                current.Show(owner);
                await current.InitAsync();
            }
            else { current.WindowState = current.WindowState == FormWindowState.Minimized ? FormWindowState.Normal : current.WindowState; current.Activate(); }
            current.web.CoreWebView2.Navigate(url.AbsoluteUri);
        }
        catch (Exception e) { current?.Close(); MessageBox.Show(owner, "Panel indisponible : " + e.Message, "Panel streamer", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    async Task InitAsync()
    {
        status.Text = "Ouverture du panel…";
        Directory.CreateDirectory(DataDir);
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, DataDir);
            await web.EnsureCoreWebView2Async(env);
        }
        catch (Exception e) when (e is WebView2RuntimeNotFoundException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            throw new InvalidOperationException("le composant WebView2 de Windows est absent (installe « Microsoft Edge WebView2 Runtime »)");
        }
        var core = web.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.UserAgent += " StreamLauncher/" + typeof(PanelWindow).Assembly.GetName().Version?.ToString(3);
        // a link that wants a new window stays in this one (site pages) or goes to the default browser (anything else)
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) && u.Host.EndsWith(TeamSite.SiteHost, StringComparison.OrdinalIgnoreCase)) core.Navigate(u.AbsoluteUri);
            else if (Uri.TryCreate(e.Uri, UriKind.Absolute, out u) && u.Scheme == Uri.UriSchemeHttps) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true });
        };
        core.NavigationCompleted += (_, _) => status.Visible = false;
        core.DocumentTitleChanged += (_, _) => Text = string.IsNullOrWhiteSpace(core.DocumentTitle) ? "Panel streamer — Team Rimfire" : core.DocumentTitle + " — Team Rimfire";
        status.Visible = true;
    }

    /// <summary>on unlink: close the window and forget the panel session</summary>
    public static void Forget()
    {
        current?.Close();
        try { if (Directory.Exists(DataDir)) Directory.Delete(DataDir, true); } catch { } // locked by a running WebView2: cleaned on a later unlink
    }
}
