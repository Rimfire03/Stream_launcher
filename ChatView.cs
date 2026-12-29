using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Collections.Concurrent;

/// <summary>Draws the platform logo (same drawing for the on/off buttons and for each chat line).</summary>
static class PlatformLogos
{
    public static Color ColorOf(string id) => id switch
    {
        "twitch" => ColorTranslator.FromHtml("#9146FF"),
        "kick" => ColorTranslator.FromHtml("#53FC18"),
        "youtube" => ColorTranslator.FromHtml("#FF3B30"),
        _ => Color.Gray,
    };

    static readonly Dictionary<string, Bitmap?> Glyphs = new();

    // the official glyphs (Simple Icons, CC0) are black on transparent; they are tinted at draw time
    static Bitmap? Glyph(string id)
    {
        if (Glyphs.TryGetValue(id, out var b)) return b;
        using var s = typeof(PlatformLogos).Assembly.GetManifestResourceStream($"platform-{id}.png");
        return Glyphs[id] = s == null ? null : new Bitmap(s);
    }

    public static void Draw(Graphics g, string id, Rectangle r, bool on = true)
    {
        var glyph = Glyph(id);
        var color = on ? ColorOf(id) : ColorTranslator.FromHtml("#8A8799");
        if (glyph == null) { using var br = new SolidBrush(color); g.FillEllipse(br, r); return; }
        var m = new System.Drawing.Imaging.ColorMatrix(new[]
        {
            new float[] { 0, 0, 0, 0, 0 }, new float[] { 0, 0, 0, 0, 0 }, new float[] { 0, 0, 0, 0, 0 }, new float[] { 0, 0, 0, 1, 0 },
            new float[] { color.R / 255f, color.G / 255f, color.B / 255f, 0, 1 },
        });
        using var ia = new System.Drawing.Imaging.ImageAttributes();
        ia.SetColorMatrix(m);
        var old = (g.InterpolationMode, g.PixelOffsetMode);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
        g.DrawImage(glyph, r, 0, 0, glyph.Width, glyph.Height, GraphicsUnit.Pixel, ia);
        (g.InterpolationMode, g.PixelOffsetMode) = old;
    }
}

/// <summary>A drawn cog in the Android / Material "settings" style (chunky body, 8 flared teeth, big round hole), as a bitmap.</summary>
static class GearIcon
{
    public static Bitmap Make(Color color, int size = 18)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        float c = size / 2f, outer = size * 0.47f, inner = size * 0.36f;
        var pts = new List<PointF>();
        for (int i = 0; i < 8; i++) // each tooth: wide at the body, narrower at the tip
            foreach (var (a, r) in new[] { (-0.19, inner), (-0.11, outer), (0.11, outer), (0.19, inner) })
            {
                double ang = (i + a) * Math.PI / 4;
                pts.Add(new PointF(c + (float)Math.Cos(ang) * r, c + (float)Math.Sin(ang) * r));
            }
        using var br = new SolidBrush(color);
        using var pen = new Pen(color, size * 0.06f) { LineJoin = System.Drawing.Drawing2D.LineJoin.Round };
        g.FillPolygon(br, pts.ToArray());
        g.DrawPolygon(pen, pts.ToArray()); // rounds the corners of the teeth
        g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
        using var hole = new SolidBrush(Color.Transparent);
        g.FillEllipse(hole, c - size * 0.17f, c - size * 0.17f, size * 0.34f, size * 0.34f);
        return bmp;
    }
}

/// <summary>Twitch badge images (broadcaster, moderator, subscriber months...): urls from Helix, bitmaps downloaded once and cached.</summary>
static class ChatBadges
{
    static readonly HttpClient Web = new() { Timeout = TimeSpan.FromSeconds(15) };
    static readonly ConcurrentDictionary<string, Image?> Cache = new();
    static readonly ConcurrentDictionary<string, bool> Loading = new();
    static Dictionary<string, string> urls = new();
    public static event Action? Loaded;
    public static void RaiseLoaded() => Loaded?.Invoke();

    public static void SetUrls(Dictionary<string, string> map) { urls = map; Loaded?.Invoke(); }

    public static bool Known(string key) => urls.ContainsKey(key);

    /// <summary>true when the image could not be downloaded (so the caller falls back to text)</summary>
    public static bool Failed(string url) => Cache.TryGetValue(url, out var i) && i == null;

    /// <returns>the badge image, or null while it is being downloaded (the view is repainted when it arrives)</returns>
    public static Image? Get(string key) => urls.TryGetValue(key, out var url) ? GetUrl(url) : null;

    /// <returns>the image at this url (badge or emote), or null while it downloads or when it failed (see <see cref="Failed"/>)</returns>
    public static Image? GetUrl(string url)
    {
        if (Cache.TryGetValue(url, out var img)) return img;
        if (Loading.TryAdd(url, true))
            _ = Task.Run(async () =>
            {
                try
                {
                    using var ms = new MemoryStream(await Web.GetByteArrayAsync(url));
                    using var src = Image.FromStream(ms);
                    Cache[url] = new Bitmap(src); // a copy: a bitmap read from a closed stream fails when drawn
                }
                catch (Exception e) { RunLog.Write($"image {url} : {e.Message}"); Cache[url] = null; }
                Loaded?.Invoke();
            });
        return null;
    }
}

/// <summary>Profile pictures of the channels of a Twitch shared chat, looked up once per channel.</summary>
static class ChatAvatars
{
    static readonly ConcurrentDictionary<string, string?> Urls = new();
    static readonly ConcurrentDictionary<string, bool> Loading = new();

    /// <returns>the picture of this channel, or null while it is looked up and downloaded (the view is told through <see cref="ChatBadges.Loaded"/>)</returns>
    public static Image? Get(string roomId)
    {
        if (Urls.TryGetValue(roomId, out var url)) return url == null ? null : ChatBadges.GetUrl(url);
        if (Loading.TryAdd(roomId, true))
            _ = Task.Run(async () =>
            {
                try
                {
                    var tw = (TwitchPlatform)Streaming.Platforms.First(p => p.Id == "twitch");
                    Urls[roomId] = await tw.AvatarUrlAsync(roomId, CancellationToken.None);
                }
                catch (Exception e) { RunLog.Write($"logo de chaîne {roomId} : {e.Message}"); Urls[roomId] = null; }
                ChatBadges.RaiseLoaded();
            });
        return null;
    }
}

/// <summary>Colour emoji: GDI text drawing has no colour glyphs, so each emoji is shown as its Twemoji image (the set Twitch itself uses).</summary>
static class ChatEmoji
{
    /// <param name="el">one text element (grapheme cluster: skin tone, flag, ZWJ sequence...)</param>
    public static bool Is(string el)
    {
        int cp = char.IsHighSurrogate(el[0]) && el.Length > 1 && char.IsLowSurrogate(el[1]) ? char.ConvertToUtf32(el[0], el[1]) : el[0];
        if (cp >= 0x1F000 && cp <= 0x1FAFF) return true;
        if (el.Contains('\u20E3')) return true; // keycap
        if (cp >= 0x2600 && cp <= 0x27BF) return true;
        bool symbol = cp is 0x2B50 or 0x2B55 or 0x2B1B or 0x2B1C or 0x2934 or 0x2935 or 0x203C or 0x2049 or 0x2122 or 0x2139 or 0x00A9 or 0x00AE or 0x3030 or 0x303D or 0x3297 or 0x3299 or 0x24C2
            || (cp >= 0x2190 && cp <= 0x21AA) || (cp >= 0x231A && cp <= 0x23FF) || (cp >= 0x25AA && cp <= 0x25FE);
        return symbol && el.Contains('\uFE0F'); // these are plain text characters unless asked for as emoji
    }

    public static string Url(string el)
    {
        bool zwj = el.Contains('\u200D');
        var codes = new List<string>();
        foreach (var r in el.EnumerateRunes())
            if (zwj || r.Value != 0xFE0F) codes.Add(r.Value.ToString("x"));
        return $"https://cdn.jsdelivr.net/gh/jdecked/twemoji@15.1.0/assets/72x72/{string.Join("-", codes)}.png";
    }
}

/// <summary>Animated GIFs linked in messages (direct .gif, Giphy and Tenor pages): resolved to an image url, downloaded once, kept animated.</summary>
static class ChatGifs
{
    static readonly HttpClient Web = new() { Timeout = TimeSpan.FromSeconds(15), DefaultRequestHeaders = { { "User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) StreamLauncher" } } };
    sealed record Gif(Image Image, MemoryStream Stream); // GDI+ needs the stream to stay open as long as the image lives
    static readonly ConcurrentDictionary<string, Gif?> Cache = new();
    static readonly ConcurrentDictionary<string, bool> Loading = new();
    const int MaxBytes = 12_000_000;

    static readonly Regex Direct = new(@"https?://\S+?\.gif(?:\?\S*)?(?=\s|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex Giphy = new(@"https?://(?:www\.)?giphy\.com/(?:gifs|stickers)/(?:[^\s/?]*-)?(?<id>[A-Za-z0-9]+)(?=[/?\s]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex TenorPage = new(@"https?://(?:www\.)?tenor\.com/\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex TenorMedia = new(@"https://(?:media|c)\d*\.tenor\.com/[^""'\s<>]+?\.gif", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <returns>the link of the GIF in the text (an image, or a Giphy/Tenor page), or null</returns>
    public static string? Find(string text)
    {
        var m = Direct.Match(text);
        if (m.Success) return m.Value;
        m = Giphy.Match(text);
        if (m.Success) return $"https://i.giphy.com/media/{m.Groups["id"].Value}/giphy.gif";
        m = TenorPage.Match(text);
        return m.Success ? m.Value : null;
    }

    public static bool Failed(string url) => Cache.TryGetValue(url, out var g) && g == null;

    /// <returns>the animated image, or null while it downloads (the view is told through <see cref="ChatBadges.Loaded"/>) or when it failed</returns>
    public static Image? Get(string url)
    {
        if (Cache.TryGetValue(url, out var g)) return g?.Image;
        if (Loading.TryAdd(url, true))
            _ = Task.Run(async () =>
            {
                try
                {
                    var src = url;
                    if (TenorPage.IsMatch(url) && !url.Contains("media.tenor.com", StringComparison.OrdinalIgnoreCase)) // page: its html names the image
                    {
                        var mm = TenorMedia.Match(await Web.GetStringAsync(url));
                        if (!mm.Success) throw new InvalidOperationException("pas d'image GIF dans la page");
                        src = mm.Value;
                    }
                    var bytes = await Web.GetByteArrayAsync(src);
                    if (bytes.Length > MaxBytes) throw new InvalidOperationException("GIF trop gros");
                    var ms = new MemoryStream(bytes);
                    Image img;
                    try { img = Image.FromStream(ms); }
                    catch (ArgumentException) when (src.Contains(".webp", StringComparison.OrdinalIgnoreCase)) // GDI+ cannot read WebP: Giphy serves the same animation as a GIF
                    {
                        bytes = await Web.GetByteArrayAsync(Regex.Replace(src, @"\.webp", ".gif", RegexOptions.IgnoreCase));
                        if (bytes.Length > MaxBytes) throw new InvalidOperationException("GIF trop gros");
                        ms = new MemoryStream(bytes);
                        img = Image.FromStream(ms);
                    }
                    Cache[url] = new Gif(img, ms);
                }
                catch (Exception e) { RunLog.Write($"gif {url} : {e.Message}"); Cache[url] = null; }
                ChatBadges.RaiseLoaded();
            });
        return null;
    }
}

/// <summary>The chat itself: one row per message with time, platform logo, badges, name, then the text (wrapped). Drawn by hand in one double-buffered pass (a ListBox repaints the whole list and flickers).</summary>
sealed class ChatView : Control
{
    const int Pad = 8, Logo = 16, MaxItems = 600;
    Font body = new("Segoe UI", 10f), bold = new("Segoe UI", 10f, FontStyle.Bold), small = new("Segoe UI", 8.5f);

    public const float DefaultFontSize = 10f;
    float fontSize = DefaultFontSize;
    public event Action<float>? FontSizeChanged; // raised by Ctrl + wheel, so the window can remember it

    /// <summary>text size in points (the small text follows at 85 %); Ctrl + wheel changes it</summary>
    public float FontSize
    {
        get => fontSize;
        set
        {
            value = Math.Clamp(value, 7f, 28f);
            if (value == fontSize) return;
            fontSize = value;
            body.Dispose(); bold.Dispose(); small.Dispose();
            body = new Font("Segoe UI", value); bold = new Font("Segoe UI", value, FontStyle.Bold); small = new Font("Segoe UI", value * 0.85f);
            spaceW = 0; // Metrics() measures again
            if (IsHandleCreated) Remeasure();
        }
    }

    readonly List<ChatMessage> items = new();
    readonly List<int> heights = new();
    readonly VScrollBar bar = new() { Dock = DockStyle.Right, SmallChange = 30 };
    int total, offset; // height of all rows, scroll position in pixels

    public ChatView()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = ColorTranslator.FromHtml("#0E0E10");
        ForeColor = ColorTranslator.FromHtml("#EFEFF1");
        Controls.Add(bar);
        bar.Scroll += (_, e) => { offset = Math.Clamp(e.NewValue, 0, MaxOffset); Invalidate(); };
        ChatBadges.Loaded += () =>
        {
            if (!IsHandleCreated || IsDisposed || Interlocked.Exchange(ref pending, 1) == 1) return; // several images often arrive together: one pass
            BeginInvoke(() => { Interlocked.Exchange(ref pending, 0); Remeasure(); });
        };
    }

    int pending;

    public bool ShowBadges { get; set; } = true;

    int Wide => Math.Max(80, ClientSize.Width - bar.Width);
    int MaxOffset => Math.Max(0, total - ClientSize.Height);
    bool AtBottom() => offset >= MaxOffset - 40;

    const int ReplyH = 16; // the line "↪ name : text" above a message that answers another one
    static int Hdr(ChatMessage m) => m.ReplyName == null ? 0 : ReplyH;

    int RowHeight(ChatMessage m) => Flow(m, Prefix(m).Width, Wide).Height + Hdr(m);

    void Sync()
    {
        int page = Math.Max(1, ClientSize.Height);
        offset = Math.Clamp(offset, 0, MaxOffset);
        bar.LargeChange = page;
        bar.Maximum = Math.Max(total, page) - 1;
        bar.Value = Math.Min(offset, Math.Max(0, bar.Maximum - page + 1));
        bar.Enabled = MaxOffset > 0;
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        Remeasure(); // row heights depend on the width
    }

    void Remeasure()
    {
        bool follow = AtBottom();
        total = 0;
        for (int i = 0; i < items.Count; i++) { heights[i] = RowHeight(items[i]); total += heights[i]; }
        if (follow) offset = MaxOffset;
        Sync();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if ((ModifierKeys & Keys.Control) != 0)
        {
            FontSize = fontSize + (e.Delta > 0 ? 1 : -1);
            FontSizeChanged?.Invoke(fontSize);
            return;
        }
        offset =Math.Clamp(offset - e.Delta / 120 * 60, 0, MaxOffset);
        Sync();
    }

    // ---- selection: drag with the mouse (word by word), Ctrl+C copies, Ctrl+A selects everything
    // a position is a message and a piece of it (-1 = the time and the name, int.MaxValue = the end); messages, not indexes, so new rows do not shift it
    ChatMessage? anchorM, caretM;
    int anchorK, caretK;
    bool selecting;
    (int Idx, int K, int Idx2, int K2)? selRange; // ordered selection, refreshed at each paint and copy

    (int Idx, int K, int Idx2, int K2)? Range()
    {
        if (anchorM == null || caretM == null) return null;
        int a = items.IndexOf(anchorM), c = items.IndexOf(caretM);
        if (a < 0 || c < 0 || (a == c && anchorK == caretK)) return null;
        return a < c || (a == c && anchorK <= caretK) ? (a, anchorK, c, caretK) : (c, caretK, a, anchorK);
    }

    (ChatMessage M, int K)? HitTest(Point pt)
    {
        if (items.Count == 0) return null;
        if (pt.Y < -offset) return (items[0], -1);
        int y = -offset;
        for (int i = 0; i < items.Count; i++)
        {
            if (pt.Y < y + heights[i]) return HitRow(items[i], y, pt);
            y += heights[i];
        }
        return (items[^1], int.MaxValue);
    }

    (ChatMessage, int) HitRow(ChatMessage m, int rowTop, Point pt)
    {
        var (px, _) = Prefix(m);
        var (pieces, lines, _) = Flow(m, px, Wide);
        int y = rowTop + Hdr(m) + 3, line = lines.Count - 1;
        for (int i = 0; i < lines.Count; i++) { if (pt.Y < y + lines[i] + 1) { line = i; break; } y += lines[i] + 1; }
        int best = -1;
        for (int k = 0; k < pieces.Count; k++) if (pieces[k].Line == line && pieces[k].X <= pt.X) best = k;
        if (best >= 0) return (m, best);
        if (line == 0) return (m, -1);
        int first = pieces.FindIndex(p => p.Line == line);
        return (m, first >= 0 ? first : pieces.Count - 1);
    }

    // ---- moderation buttons: shown on the row under the mouse (delete, timeout 10 min, ban, full menu)
    public Func<ChatMessage, bool>? CanModerate; // set by the window: false for own messages, system rows, platforms without a source
    public event Action<ChatMessage, string, Point>? ModClicked; // "delete" | "timeout" | "ban" | "menu"
    static readonly (string Glyph, string Id, string Tip)[] ModButtons = { ("🗑", "delete", "Supprimer le message"), ("⏱", "timeout", "Exclure 10 minutes"), ("🚫", "ban", "Bannir"), ("⋯", "menu", "Plus d'actions") };
    const int ModW = 24, ModH = 20;
    ChatMessage? hover;
    Font? modFont;
    readonly ToolTip modTip = new();

    (ChatMessage M, int Y)? RowAt(int py)
    {
        int y = -offset;
        for (int i = 0; i < items.Count; i++)
        {
            if (py >= y && py < y + heights[i]) return (items[i], y);
            y += heights[i];
        }
        return null;
    }

    bool Moderable(ChatMessage m) => CanModerate?.Invoke(m) == true;

    Rectangle ModRect(int rowTop, int k) => new(Wide - 6 - (ModButtons.Length - k) * (ModW + 2), rowTop + 2, ModW, ModH);

    int ModHit(Point pt)
    {
        if (RowAt(pt.Y) is not { } r || !Moderable(r.M)) return -1;
        for (int k = 0; k < ModButtons.Length; k++) if (ModRect(r.Y, k).Contains(pt)) return k;
        return -1;
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (hover != null) { hover = null; Invalidate(); }
    }

    void DrawModButtons(Graphics g)
    {
        if (hover == null || RowAt(PointToClient(MousePosition).Y) is not { } r || r.M != hover || !Moderable(hover)) return;
        modFont ??= new Font("Segoe UI Emoji", 9f);
        var over = ModHit(PointToClient(MousePosition));
        for (int k = 0; k < ModButtons.Length; k++)
        {
            var rc = ModRect(r.Y, k);
            using (var b = new SolidBrush(k == over ? ColorTranslator.FromHtml("#3A3A44") : ColorTranslator.FromHtml("#26262C"))) g.FillRectangle(b, rc);
            using (var p = new Pen(ColorTranslator.FromHtml("#45454F"))) g.DrawRectangle(p, rc.X, rc.Y, rc.Width - 1, rc.Height - 1);
            TextRenderer.DrawText(g, ModButtons[k].Glyph, modFont, rc, ForeColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button != MouseButtons.Left) return;
        if (ModHit(e.Location) >= 0) return; // a click on a button never starts a selection
        if (HitTest(e.Location) is { } h) { anchorM = caretM = h.M; anchorK = caretK = h.K; selecting = true; Capture = true; }
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!selecting)
        {
            var row = RowAt(e.Y)?.M;
            int k = ModHit(e.Location);
            if (row != hover || k >= 0) { hover = row; Invalidate(); } // k >= 0: repaint the highlighted button
            modTip.SetToolTip(this, k >= 0 ? ModButtons[k].Tip : null);
            Cursor = k >= 0 || LinkAt(e.Location) != null || (AuthorClicked != null && AuthorAt(e.Location) is { Mine: false }) ? Cursors.Hand : Cursors.Default;
            return;
        }
        if (e.Y < 0) offset = Math.Clamp(offset - 20, 0, MaxOffset); // dragging past an edge scrolls
        else if (e.Y > ClientSize.Height) offset = Math.Clamp(offset + 20, 0, MaxOffset);
        if (HitTest(e.Location) is { } h) { caretM = h.M; caretK = h.K; }
        Sync();
    }

    string SelectedText()
    {
        if (Range() is not { } r) return "";
        var sb = new StringBuilder();
        for (int i = r.Idx; i <= r.Idx2; i++)
        {
            var m = items[i];
            var (px, _) = Prefix(m);
            var (pieces, _, _) = Flow(m, px, Wide);
            int from = i == r.Idx ? r.K : -1, to = i == r.Idx2 ? r.K2 : int.MaxValue;
            if (sb.Length > 0) sb.Append("\r\n");
            if (from < 0) sb.Append($"{m.Time:HH:mm} {m.Author}{(m.Extra != null ? " " + m.Extra : "")} : ");
            if (from <= 0 && to >= pieces.Count - 1) { sb.Append(m.Text); continue; } // the whole text keeps its emote names
            sb.Append(string.Join(" ", pieces.Where((p, k) => k >= from && k <= to && p.Word != null).Select(p => p.Word)));
        }
        return sb.ToString();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.C) && Range() != null)
        {
            try { Clipboard.SetText(SelectedText()); } catch { }
            return true;
        }
        if (keyData == (Keys.Control | Keys.A) && items.Count > 0)
        {
            anchorM = items[0]; anchorK = -1; caretM = items[^1]; caretK = int.MaxValue;
            Invalidate();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ---- right click on an author name (copy the name, moderation: see ChatWindow)
    public event Action<ChatMessage, Point>? AuthorRightClicked;
    public event Action<ChatMessage>? AuthorClicked; // left click: mention

    /// <summary>the message whose author name is under the point (never for system rows or my own), or null</summary>
    ChatMessage? AuthorAt(Point pt)
    {
        if (RowAt(pt.Y) is not { } r || r.M.System || r.M.PlatformId == "system") return null;
        var m = r.M;
        Metrics();
        int x = Gut + Logo + 4 + (m.SourceRoom != null ? Logo + 4 : 0) + (m.Also?.Length ?? 0) * (Logo + 4);
        if (ShowBadges && m.Badges != null) foreach (var b in m.Badges) if (ChatBadges.Known(b)) x += Logo + 2;
        int w = TextRenderer.MeasureText(m.Author, bold, new Size(int.MaxValue, 0), TextFormatFlags.NoPadding).Width;
        int top = r.Y + Hdr(m);
        return pt.X >= x && pt.X <= x + w + 2 && pt.Y >= top && pt.Y <= top + 3 + Logo + 6 ? m : null;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left && !selecting && ModHit(e.Location) is >= 0 and var mk && RowAt(e.Y) is { } mr)
        {
            ModClicked?.Invoke(mr.M, ModButtons[mk].Id, PointToScreen(e.Location));
            return;
        }
        if (e.Button == MouseButtons.Left && selecting) { selecting = false; Capture = false; if (Range() == null) { anchorM = caretM = null; if (LinkAt(e.Location) is { } url) OpenLink(url); else if (AuthorAt(e.Location) is { Mine: false } who) AuthorClicked?.Invoke(who); } Invalidate(); }
        if (e.Button == MouseButtons.Right && AuthorAt(e.Location) is { } m) AuthorRightClicked?.Invoke(m, e.Location);
    }

    // ---- layout: the prefix (time, logo, badges, name, label) is drawn by hand, then the text is flowed word by word and emote by emote

    const int Emote = 24, EmojiSize = 20;
    int spaceW, bodyH, timeW;
    int Gut => Math.Max(46, Pad + timeW + 8); // x of the platform logo: after the time, whatever the text size

    void Metrics()
    {
        if (spaceW > 0) return;
        timeW = TextRenderer.MeasureText("00:00", small, new Size(int.MaxValue, 0), TextFormatFlags.NoPadding).Width;
        spaceW = Math.Max(3, TextRenderer.MeasureText("a a", body, new Size(int.MaxValue, 0), TextFormatFlags.NoPadding).Width - TextRenderer.MeasureText("aa", body, new Size(int.MaxValue, 0), TextFormatFlags.NoPadding).Width);
        bodyH = TextRenderer.MeasureText("Ag", body, new Size(int.MaxValue, 0), TextFormatFlags.NoPadding).Height;
    }

    (int Width, List<Image?> Badges) Prefix(ChatMessage m)
    {
        Metrics();
        int x = Gut + Logo + 4 + (m.SourceRoom != null ? Logo + 4 : 0) + (m.Also?.Length ?? 0) * (Logo + 4);
        var imgs = new List<Image?>();
        if (ShowBadges && m.Badges != null)
            foreach (var b in m.Badges) if (ChatBadges.Known(b)) { imgs.Add(ChatBadges.Get(b)); x += Logo + 2; } // room is kept while the image downloads
        x += TextRenderer.MeasureText(m.Author, bold, new Size(int.MaxValue, 0), TextFormatFlags.NoPadding).Width + 6;
        if (m.Extra != null) x += TextRenderer.MeasureText(m.Extra, bold, new Size(int.MaxValue, 0), TextFormatFlags.NoPadding).Width + 8;
        return (x, imgs);
    }

    /// <summary>one word or one emote, placed in a row (x, and the line it sits on)</summary>
    sealed record Piece(string? Word, Image? Image, int X, int Line, int W, int H, bool Gif = false, string? Url = null);

    // ---- links: http(s) URLs and bare domains (raybot.fr/commandes) are underlined and open in the default browser on click
    static readonly System.Text.RegularExpressions.Regex LinkRx = new(
        @"^(?:https?://[^\s/$.?#][^\s]*|(?:[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\.)+(?:fr|com|net|org|tv|gg|io|be|ch|ca|eu|co|me|ly|app|dev|xyz|info|uk|de|es|it|us|live|gl|link|stream)(?::\d+)?(?:[/?#][^\s]*)?)$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    static readonly Color LinkColor = ColorTranslator.FromHtml("#6CB2FF");

    /// <summary>the URL a word stands for (trailing punctuation left out), or null; only http and https ever come out</summary>
    static string? LinkUrl(string word)
    {
        var w = word.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '\'', '"');
        if (w.Length < 4 || !LinkRx.IsMatch(w)) return null;
        if (!w.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !w.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) w = "https://" + w;
        return Uri.TryCreate(w, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps) ? u.AbsoluteUri : null;
    }

    string? LinkAt(Point pt)
    {
        if (RowAt(pt.Y) is not { } r) return null;
        var (px, _) = Prefix(r.M);
        var (pieces, lines, _) = Flow(r.M, px, Wide);
        int y = r.Y + Hdr(r.M) + 3;
        for (int i = 0; i < lines.Count; i++)
        {
            if (pt.Y < y + lines[i] + 1)
                return pieces.FirstOrDefault(p => p.Url != null && p.Line == i && pt.X >= p.X && pt.X < p.X + p.W)?.Url;
            y += lines[i] + 1;
        }
        return null;
    }

    static void OpenLink(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    /// <returns>the pieces, the height of each line, and the row height</returns>
    (List<Piece> Pieces, List<int> Lines, int Height) Flow(ChatMessage m, int prefixWidth, int width)
    {
        Metrics();
        int left = Pad, right = Math.Max(left + 60, width - Pad);
        var pieces = new List<Piece>();
        var lines = new List<int> { bodyH };
        int line = 0, x = prefixWidth;

        void NewLine() { line++; lines.Add(bodyH); x = left; }
        void Place(string? word, Image? img, int w, int h, bool gif = false, string? url = null)
        {
            if (x + w > right && x > (line == 0 ? prefixWidth : left)) NewLine();
            pieces.Add(new Piece(word, img, x, line, w, h, gif, url));
            lines[line] = Math.Max(lines[line], h);
            x += w + spaceW;
        }
        int Measure(string s) => TextRenderer.MeasureText(s, body, new Size(int.MaxValue, 0), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width;
        void Word(string word)
        {
            int w = Measure(word);
            var url = LinkUrl(word);
            if (w <= right - left) { Place(word, null, w, bodyH, url: url); return; }
            // longer than a whole line: cut it
            int from = 0;
            while (from < word.Length)
            {
                int n = word.Length - from;
                while (n > 1 && Measure(word.Substring(from, n)) > right - Math.Max(x, left)) n--;
                var part = word.Substring(from, n);
                Place(part, null, Measure(part), bodyH, url: url);
                from += n;
                if (from < word.Length) NewLine();
            }
        }
        bool emojis = ChatKinds.Shown(m.PlatformId, "emotes");
        void ThirdParty(Emotes.Info tp, string word) // 7TV, BetterTTV, FrankerFaceZ: plain words in the message, shown as images here
        {
            var img = tp.Animated ? ChatGifs.Get(tp.Url) : ChatBadges.GetUrl(tp.Url);
            if (img == null && (tp.Animated ? ChatGifs.Failed(tp.Url) : ChatBadges.Failed(tp.Url))) { Word(word); return; }
            Place(null, img, img == null ? Emote : Math.Max(8, (int)Math.Round(Emote * (double)img.Width / img.Height)), Emote + 2, gif: tp.Animated && img != null);
        }
        void Words(string s)
        {
            foreach (var w in s.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (LinkUrl(w) != null) { Word(w); continue; }
                if (emojis && m.PlatformId == "twitch" && Emotes.TryThirdParty(w, out var tp)) { ThirdParty(tp, w); continue; }
                if (!emojis || !w.Any(c => c >= 0x2190)) { Word(w); continue; } // no emoji can be in this word
                var run = new StringBuilder();
                for (var en = StringInfo.GetTextElementEnumerator(w); en.MoveNext();)
                {
                    var el = (string)en.Current!;
                    if (!ChatEmoji.Is(el)) { run.Append(el); continue; }
                    if (run.Length > 0) { Word(run.ToString()); run.Clear(); }
                    var url = ChatEmoji.Url(el);
                    var img = ChatBadges.GetUrl(url);
                    if (img == null && ChatBadges.Failed(url)) Word(el); // no image: the plain character
                    else Place(null, img, EmojiSize, EmojiSize + 2);
                }
                if (run.Length > 0) Word(run.ToString());
            }
        }

        var spans = m.Emotes != null && ChatKinds.Shown(m.PlatformId, "emotes") ? m.Emotes : null;
        int pos = 0;
        if (spans != null)
            foreach (var sp in spans)
            {
                if (sp.Start < pos || sp.Start + sp.Length > m.Text.Length) continue;
                Words(m.Text[pos..sp.Start]);
                // Twitch serves the animated version under /animated/ (404 for a still emote: then the still image is used); Kick's file is already animated when it is
                var animUrl = sp.Url.Contains("jtvnw.net") ? sp.Url.Replace("/default/", "/animated/") : sp.Url;
                bool anim = !ChatGifs.Failed(animUrl);
                var img = anim ? ChatGifs.Get(animUrl) : ChatBadges.GetUrl(sp.Url);
                if (img == null && !anim && ChatBadges.Failed(sp.Url)) Words(m.Text.Substring(sp.Start, sp.Length)); // no image: show the name
                else Place(null, img, img == null ? Emote : Math.Max(8, (int)Math.Round(Emote * (double)img.Width / img.Height)), Emote + 2, gif: anim && img != null);
                pos = sp.Start + sp.Length;
            }
        Words(m.Text[pos..]);

        // a GIF link: the animation is shown under the text (the link stays readable)
        if (m.Kind == "gif" && (m.GifUrl ?? ChatGifs.Find(m.Text)) is { } gifUrl && ChatGifs.Get(gifUrl) is { } gif)
        {
            double s = Math.Min(1.0, Math.Min(Math.Min(280.0, right - left) / gif.Width, 200.0 / gif.Height));
            if (x > (line == 0 ? prefixWidth : left)) NewLine();
            Place(null, gif, Math.Max(8, (int)(gif.Width * s)), Math.Max(8, (int)(gif.Height * s)), gif: true);
        }

        int height = 6 + lines.Sum(l => l + 1);
        return (pieces, lines, Math.Max(Logo + 8, height));
    }

    // ---- animated GIFs: ImageAnimator moves the frames on, the view repaints while one is on screen
    readonly HashSet<Image> animated = new();
    bool gifVisible;
    int framePending;

    void Animate(Image img)
    {
        if (!ImageAnimator.CanAnimate(img) || !animated.Add(img)) return;
        ImageAnimator.Animate(img, (_, _) =>
        {
            if (!gifVisible || !IsHandleCreated || IsDisposed || Interlocked.Exchange(ref framePending, 1) == 1) return;
            BeginInvoke(() => { Interlocked.Exchange(ref framePending, 0); ImageAnimator.UpdateFrames(); Invalidate(); });
        });
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        gifVisible = false;
        selRange = Range();
        int y = -offset;
        for (int i = 0; i < items.Count && y < ClientSize.Height; i++)
        {
            if (y + heights[i] > 0)
            {
                DrawRow(g, items[i], new Rectangle(0, y, Wide, heights[i]), i);
                if (IsStruck(items[i])) // deleted: dim the row and cross out its first line
                {
                    using var veil = new SolidBrush(Color.FromArgb(150, BackColor));
                    g.FillRectangle(veil, 0, y, Wide, heights[i]);
                    using var pen = new Pen(Color.FromArgb(170, Ui.Muted));
                    int ly = y + Hdr(items[i]) + 3 + bodyH / 2;
                    g.DrawLine(pen, Gut, ly, Wide - Pad, ly);
                }
            }
            y += heights[i];
        }
        DrawModButtons(g);
    }

    void DrawRow(Graphics g, ChatMessage m, Rectangle r, int idx)
    {
        bool Sel(int k) => selRange is { } s && (idx > s.Idx || (idx == s.Idx && k >= s.K)) && (idx < s.Idx2 || (idx == s.Idx2 && k <= s.K2));
        var hl = Color.FromArgb(110, 145, 70, 255);
        bool special = m.Kind != "message" || m.System;
        var accent = m.System ? ColorTranslator.FromHtml("#D64535") : m.Kind switch
        {
            "message" => Color.Transparent, "gif" => ColorTranslator.FromHtml("#3B6FD4"),
            "highlight" => ColorTranslator.FromHtml("#9146FF"), "bits" or "superchat" or "sticker" => ColorTranslator.FromHtml("#E0A030"),
            "reward" => ColorTranslator.FromHtml("#2EB8A6"), "raid" => ColorTranslator.FromHtml("#D9822B"), "follow" => ColorTranslator.FromHtml("#2E9D5B"),
            "hype" => ColorTranslator.FromHtml("#E8590C"), "poll" => ColorTranslator.FromHtml("#4C6EF5"), "prediction" => ColorTranslator.FromHtml("#9B59D0"), "automod" => ColorTranslator.FromHtml("#D64535"), "moderation" => ColorTranslator.FromHtml("#7C8798"), "announcement" => ColorTranslator.FromHtml("#8957E5"), _ => ColorTranslator.FromHtml("#E0508A"),
        };
        using (var bg = new SolidBrush(special ? Color.FromArgb(40, accent) : m.Mine ? ColorTranslator.FromHtml("#17141F") : BackColor)) g.FillRectangle(bg, r);
        if (special) using (var bar = new SolidBrush(accent)) g.FillRectangle(bar, r.X, r.Y, 3, r.Height);

        if (m.ReplyName != null)
        {
            TextRenderer.DrawText(g, $"↪ {m.ReplyName} : {m.ReplyBody}", small, new Rectangle(r.X + Gut, r.Y + 2, r.Width - Gut - 8, ReplyH - 2), Ui.Muted, TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter);
            r = new Rectangle(r.X, r.Y + ReplyH, r.Width, r.Height - ReplyH);
        }
        var (px, badges) = Prefix(m);
        var (pieces, lines, _) = Flow(m, px, r.Width);
        int top = r.Y + 3 + (lines[0] - Logo) / 2; // logos and badges are centred on the first line (taller with a big text or an emote)

        if (Sel(-1)) using (var b = new SolidBrush(hl)) g.FillRectangle(b, r.X + Pad - 2, r.Y + 3, px - Pad + 2, lines[0]);
        int th = Math.Max(Logo + 2, bodyH + 2), ty = top + (Logo - th) / 2; // text boxes as tall as the text, centred on the logo
        TextRenderer.DrawText(g, m.Time.ToString("HH:mm"), small, new Rectangle(r.X + Pad, ty, timeW + 4, th), Ui.Muted, TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter);
        PlatformLogos.Draw(g, m.PlatformId, new Rectangle(r.X + Gut, top, Logo, Logo));
        int x = r.X + Gut + Logo + 4;
        if (m.Also != null) foreach (var pid in m.Also) { PlatformLogos.Draw(g, pid, new Rectangle(x, top, Logo, Logo)); x += Logo + 4; } // same message received on several platforms
        if (m.SourceRoom != null) // shared chat: the channel the message comes from, as a round picture right after the platform logo
        {
            var rect = new Rectangle(x, top, Logo, Logo);
            using var circle = new System.Drawing.Drawing2D.GraphicsPath();
            circle.AddEllipse(rect);
            var avatar = ChatAvatars.Get(m.SourceRoom);
            if (avatar != null)
            {
                g.SetClip(circle);
                g.DrawImage(avatar, rect);
                g.ResetClip();
            }
            else using (var ph = new SolidBrush(Ui.Muted)) g.FillEllipse(ph, rect);
            x += Logo + 4;
        }
        foreach (var b in badges) { if (b != null) g.DrawImage(b, new Rectangle(x, top, Logo, Logo)); x += Logo + 2; }
        var nameColor = m.Mine ? ColorTranslator.FromHtml("#B79BFF") : ParseColor(m.Color);
        var nameSize = TextRenderer.MeasureText(m.Author, bold, new Size(int.MaxValue, 0), TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, m.Author, bold, new Rectangle(x, ty, nameSize.Width + 2, th), nameColor, TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter);
        x += nameSize.Width + 6;
        if (m.Extra != null)
        {
            var exSize = TextRenderer.MeasureText(m.Extra, bold, new Size(int.MaxValue, 0), TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, m.Extra, bold, new Rectangle(x, ty, exSize.Width + 2, th), accent == Color.Transparent ? ForeColor : accent, TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter);
        }

        var color = m.System ? ColorTranslator.FromHtml("#E0A030") : ForeColor;
        var lineTop = new int[lines.Count];
        int y = r.Y + 3;
        for (int i = 0; i < lines.Count; i++) { lineTop[i] = y; y += lines[i] + 1; }
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        for (int k = 0; k < pieces.Count; k++)
        {
            var p = pieces[k];
            int py = lineTop[p.Line] + (lines[p.Line] - p.H) / 2;
            if (Sel(k))
            {
                bool joined = k + 1 < pieces.Count && pieces[k + 1].Line == p.Line && Sel(k + 1); // fill the space between two selected words
                using var b = new SolidBrush(hl);
                g.FillRectangle(b, r.X + p.X - 1, lineTop[p.Line], p.W + (joined ? spaceW : 1) + 1, lines[p.Line]);
            }
            if (p.Word != null)
            {
                TextRenderer.DrawText(g, p.Word, body, new Point(r.X + p.X, py), p.Url != null && !m.System ? LinkColor : color, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                if (p.Url != null && !m.System) { using var pen = new Pen(LinkColor); g.DrawLine(pen, r.X + p.X, py + p.H - 1, r.X + p.X + p.W, py + p.H - 1); }
            }
            else if (p.Image != null && p.Gif) { Animate(p.Image); g.DrawImage(p.Image, new Rectangle(r.X + p.X, py, p.W, p.H)); gifVisible = true; }
            else if (p.Image != null) g.DrawImage(p.Image, new Rectangle(r.X + p.X, py + 1, p.W, p.H - 2));
        }
    }

    static Color ParseColor(string? html)
    {
        try { return html == null ? ColorTranslator.FromHtml("#9AA0A6") : ColorTranslator.FromHtml(html); } catch { return ColorTranslator.FromHtml("#9AA0A6"); }
    }

    // ---- content

    // ---- search: "@name" keeps one author, anything else must be in the author, the text or the label

    readonly List<ChatMessage> all = new(); // every message; items is what the filter lets through
    string filter = "";

    bool Matches(ChatMessage m) =>
        filter == "" || (filter[0] == '@' ? m.Author.Contains(filter[1..], StringComparison.OrdinalIgnoreCase)
            : m.Author.Contains(filter, StringComparison.OrdinalIgnoreCase) || m.Text.Contains(filter, StringComparison.OrdinalIgnoreCase) || (m.Extra?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false));

    /// <summary>every message still held (for the history window of a user)</summary>
    public List<ChatMessage> Snapshot() => all.ToList();

    public void SetFilter(string text)
    {
        filter = text.Trim();
        items.Clear(); heights.Clear(); total = 0;
        foreach (var m in all.Where(Matches)) { items.Add(m); heights.Add(0); }
        for (int i = 0; i < items.Count; i++) { heights[i] = RowHeight(items[i]); total += heights[i]; }
        offset = MaxOffset;
        Sync();
    }

    const int MergeSeconds = 120;

    static readonly System.Text.RegularExpressions.Regex Link = new(@"https?://\S+", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>same text, links apart: a bot posting on every platform gives each one its own tracking link (instream.ly/xxx)</summary>
    static bool SameText(string a, string b) => Link.Replace(a.Trim(), "<link>").Equals(Link.Replace(b.Trim(), "<link>"), StringComparison.OrdinalIgnoreCase);

    /// <summary>same text within 2 min on another platform: the earlier row gets this platform's logo instead of a second row</summary>
    bool MergeDuplicate(ChatMessage m)
    {
        if (m.Kind != "message" || m.System || m.Mine || m.GifUrl != null || string.IsNullOrWhiteSpace(m.Text)) return false;
        for (int i = all.Count - 1; i >= 0 && i >= all.Count - 200; i--)
        {
            var p = all[i];
            if ((m.Time - p.Time).TotalSeconds > MergeSeconds) break; // platforms can be late (announcements, echo of a message sent from here)
            if (p.Kind != "message" || p.System || p.GifUrl != null || !SameText(p.Text, m.Text)) continue;
            if (p.Mine) return true; // the platform's echo of a message sent from this window: the "Moi" row already stands for it
            if (p.PlatformId == m.PlatformId || p.Also?.Contains(m.PlatformId) == true) continue;
            var n = p with { Also = (p.Also ?? Array.Empty<string>()).Append(m.PlatformId).ToArray() };
            all[i] = n;
            int k = items.IndexOf(p);
            if (k >= 0)
            {
                bool follow = AtBottom();
                items[k] = n;
                int h = RowHeight(n); total += h - heights[k]; heights[k] = h;
                if (anchorM == p) anchorM = n;
                if (caretM == p) caretM = n;
                if (follow) offset = MaxOffset;
                Sync();
            }
            return true;
        }
        return false;
    }

    // messages deleted by a moderator (or sent by a user who was banned): kept in the list, drawn dimmed
    readonly HashSet<string> struck = new();

    public void MarkModerated(ChatMessage mod)
    {
        if (mod.MessageId is { Length: > 0 }) struck.Add(mod.PlatformId + ":" + mod.MessageId);
        if (mod.UserId is { Length: > 0 })
            foreach (var m in all) if (m.PlatformId == mod.PlatformId && m.UserId == mod.UserId && m.MessageId != null) struck.Add(m.PlatformId + ":" + m.MessageId);
        Invalidate();
    }

    bool IsStruck(ChatMessage m) => m.MessageId != null && m.Kind != "moderation" && struck.Contains(m.PlatformId + ":" + m.MessageId);

    public void AddMessage(ChatMessage m)
    {
        if (MergeDuplicate(m)) return;
        all.Add(m);
        if (all.Count > MaxItems) all.RemoveAt(0);
        if (!Matches(m)) return;
        bool follow = AtBottom();
        int h = RowHeight(m);
        items.Add(m); heights.Add(h); total += h;
        while (items.Count > MaxItems) { total -= heights[0]; offset -= heights[0]; items.RemoveAt(0); heights.RemoveAt(0); }
        if (follow) offset = MaxOffset;
        Sync();
    }

    public void ScrollToEnd() { offset = MaxOffset; Sync(); }

    public void ClearMessages() { all.Clear(); items.Clear(); heights.Clear(); total = offset = 0; Sync(); }

    /// <summary>the messages in the list, for tests</summary>
    public string DumpText() => string.Join(Environment.NewLine, items.Select(m => $"{m.Time:HH:mm} [{m.PlatformId}] {m.Author}{(m.Extra != null ? " <" + m.Extra + ">" : "")}{(m.Badges != null ? " {" + string.Join(",", m.Badges) + "}" : "")}: {m.Text}"));
}
