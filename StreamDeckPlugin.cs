using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;

/// <summary>
/// The Stream Deck plugin "Team Rimfire" ships inside this exe (assets\rimfire.streamDeckPlugin, built by tools\Build-Plugin.ps1 from the
/// Streamdeck_rimfire repository). Opening a .streamDeckPlugin file makes the Stream Deck app install it and reload it by itself.
/// </summary>
static class StreamDeckPlugin
{
    const string Folder = "fr.tomline.rimfire.sdPlugin";
    const string Resource = "rimfire.streamDeckPlugin";

    public enum State { NoStreamDeck, NotInstalled, Outdated, UpToDate, DevLink }

    static string PluginsDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Elgato", "StreamDeck", "Plugins");

    static Version? ReadVersion(string manifestJson)
    {
        using var d = JsonDocument.Parse(manifestJson);
        return d.RootElement.TryGetProperty("Version", out var v) && Version.TryParse(v.GetString(), out var ver) ? ver : null;
    }

    static ZipArchive Open() => new(Assembly.GetExecutingAssembly().GetManifestResourceStream(Resource)!);

    public static Version? Bundled()
    {
        using var z = Open();
        var e = z.GetEntry(Folder + "/manifest.json");
        if (e == null) return null;
        using var r = new StreamReader(e.Open());
        return ReadVersion(r.ReadToEnd());
    }

    /// <summary>where the plugin stands; a folder that is a link (developer setup) is never touched</summary>
    public static State Status(out Version? installed, out Version? bundled)
    {
        installed = null;
        bundled = Bundled();
        if (!Directory.Exists(PluginsDir)) return State.NoStreamDeck;
        var dir = Path.Combine(PluginsDir, Folder);
        if (!Directory.Exists(dir)) return State.NotInstalled;
        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return State.DevLink;
        var manifest = Path.Combine(dir, "manifest.json");
        try { installed = File.Exists(manifest) ? ReadVersion(File.ReadAllText(manifest)) : null; } catch { }
        return installed == null || (bundled != null && installed < bundled) ? State.Outdated : State.UpToDate;
    }

    /// <summary>hands the plugin to the Stream Deck app (it asks for no more than its own confirmation)</summary>
    public static void Install()
    {
        var file = Path.Combine(Path.GetTempPath(), "rimfire.streamDeckPlugin");
        using (var src = Assembly.GetExecutingAssembly().GetManifestResourceStream(Resource)!)
        using (var dst = File.Create(file)) src.CopyTo(dst);
        Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
    }
}
