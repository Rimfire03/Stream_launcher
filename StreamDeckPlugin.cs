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

    /// <summary>
    /// update: closes the Stream Deck app (and the plugins it runs), replaces the plugin folder with the bundled one, then starts Stream Deck again
    /// (only if it was running). Nothing is touched when the plugin folder is a link (developer setup).
    /// </summary>
    public static async Task InstallRestartingAsync()
    {
        string? exe = null;
        var running = Process.GetProcessesByName("StreamDeck");
        foreach (var p in running)
        {
            try { exe ??= p.MainModule?.FileName; } catch { /* access denied */ }
            try { p.Kill(true); await p.WaitForExitAsync(new CancellationTokenSource(15000).Token); } catch { }
            p.Dispose();
        }
        if (running.Length > 0 && exe == null)
        {
            var guess = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Elgato", "StreamDeck", "StreamDeck.exe");
            if (File.Exists(guess)) exe = guess;
        }
        if (running.Length > 0) await Task.Delay(1500); // let Windows release the plugin files

        var target = Path.Combine(PluginsDir, Folder);
        if (Directory.Exists(target))
        {
            if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("le dossier du plugin est un lien : non modifié");
            for (int i = 0; ; i++)
            {
                try { Directory.Delete(target, true); break; }
                catch when (i < 5) { await Task.Delay(1000); }
            }
        }
        using (var z = Open())
        {
            var root = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
            foreach (var e in z.Entries)
            {
                if (e.FullName.EndsWith('/') || !e.FullName.StartsWith(Folder + "/")) continue;
                var dest = Path.GetFullPath(Path.Combine(PluginsDir, e.FullName));
                if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // never write outside the plugin folder
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                e.ExtractToFile(dest, true);
            }
        }
        if (exe != null) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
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
