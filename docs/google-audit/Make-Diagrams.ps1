Add-Type -AssemblyName System.Drawing
$out = $PSScriptRoot
$fT = New-Object Drawing.Font('Segoe UI', 22, [Drawing.FontStyle]::Bold)
$fB = New-Object Drawing.Font('Segoe UI', 13, [Drawing.FontStyle]::Bold)
$fN = New-Object Drawing.Font('Segoe UI', 11)
$fS = New-Object Drawing.Font('Segoe UI', 10, [Drawing.FontStyle]::Italic)
$ink = [Drawing.Brushes]::Black
$line = New-Object Drawing.Pen([Drawing.Color]::FromArgb(60, 60, 80), 2)
$arrow = New-Object Drawing.Pen([Drawing.Color]::FromArgb(103, 58, 183), 3)
$arrow.CustomEndCap = New-Object Drawing.Drawing2D.AdjustableArrowCap(6, 7)
$sf = New-Object Drawing.StringFormat; $sf.Alignment = 'Center'; $sf.LineAlignment = 'Center'

function Box($g, $x, $y, $w, $h, $title, $text, $color) {
    $br = New-Object Drawing.SolidBrush($color)
    $g.FillRectangle($br, $x, $y, $w, $h); $g.DrawRectangle($line, $x, $y, $w, $h)
    $g.DrawString($title, $fB, $ink, ([Drawing.RectangleF]::new($x, $y + 6, $w, 28)), $sf)
    $g.DrawString($text, $fN, $ink, ([Drawing.RectangleF]::new(($x + 8), ($y + 36), ($w - 16), ($h - 42))), $sf)
}
function Arrow($g, $x1, $y1, $x2, $y2, $label) {
    $g.DrawLine($arrow, $x1, $y1, $x2, $y2)
    if ($label) { $g.DrawString($label, $fS, $ink, ([Drawing.RectangleF]::new((($x1 + $x2) / 2 - 90), (($y1 + $y2) / 2 - 22), 180, 20)), $sf) }
}
function NewImg($w, $h, $title) {
    $bmp = New-Object Drawing.Bitmap($w, $h)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.TextRenderingHint = 'ClearTypeGridFit'
    $g.Clear([Drawing.Color]::White)
    $g.DrawString($title, $fT, $ink, 20, 14)
    return @($bmp, $g)
}

# ---- architecture
$bmp, $g = NewImg 1400 760 'Stream Launcher - Architecture (YouTube Data API v3)'
$blue = [Drawing.Color]::FromArgb(225, 238, 255); $green = [Drawing.Color]::FromArgb(224, 245, 228); $grey = [Drawing.Color]::FromArgb(240, 240, 240); $red = [Drawing.Color]::FromArgb(255, 232, 232)
$g.DrawRectangle((New-Object Drawing.Pen([Drawing.Color]::Gray, 2) -Property @{DashStyle = 'Dash'}), 20, 80, 760, 640)
$g.DrawString("User's Windows PC", $fB, $ink, 30, 86)
Box $g 50 130 330 130 'Stream Launcher (desktop app)' "Free, no ads.`nTitle/tags editor, unified chat,`nmoderation. Runs only on the PC." $blue
Box $g 430 130 320 130 'Local storage (encrypted)' "OAuth tokens: Windows DPAPI.`nTitles, tags, history: local files`n(%LOCALAPPDATA%\StreamLauncher)." $grey
Box $g 50 340 330 120 'Chat window (memory only)' "Live chat messages are displayed`nand never written to disk." $grey
Box $g 430 340 320 120 'User actions' "Edit title/tags, send, delete,`ntime out, ban, add/remove moderator`n(only when the user clicks)." $grey
Box $g 850 130 500 150 'Google OAuth 2.0 (accounts.google.com)' "Browser consent screen (verified app).`nScope: youtube.force-ssl.`nUser can revoke at myaccount.google.com/permissions." $green
Box $g 850 340 500 170 'YouTube Data API v3 (HTTPS / TLS)' "channels.list, liveBroadcasts.list/update,`nvideos.list/update,`nliveChat/messages list/insert/delete,`nliveChat/bans insert, liveChat/moderators." $green
Box $g 850 580 500 110 'Publisher (TomLine prod&co)' "Receives NO Google user data.`nNo Google data on any server, no analytics.`nOnly hosts the installer + privacy policy page." $red
Arrow $g 380 190 430 190 'tokens'
Arrow $g 215 260 215 340 ''
Arrow $g 380 400 430 400 ''
Arrow $g 750 170 850 170 '1. user authorizes'
Arrow $g 850 230 750 230 '2. tokens'
Arrow $g 750 400 850 400 'API calls (HTTPS)'
Arrow $g 850 450 750 450 'JSON responses'
$g.DrawString('No arrow leaves the PC towards the publisher.', $fS, $ink, 860, 545)
$g.Dispose(); $bmp.Save((Join-Path $out 'architecture.png'), [Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()

# ---- user flow
$bmp, $g = NewImg 1500 900 'Stream Launcher - User flows'
$y = 90
$flows = @(
    @('Flow 1: connect the YouTube account', @('Open Stream Launcher', "Click Connect`n(YouTube)", "Google consent screen`nin the browser", "User accepts scope`nyoutube.force-ssl", "Tokens stored`nencrypted on PC", "Status: connected")),
    @('Flow 2: edit the live title / tags / category', @('Open "Live info" window', 'Type title, game, tags', 'Click Apply', "liveBroadcasts / videos`nupdate (API)", 'Result shown in app', 'Saved in local history')),
    @('Flow 3: read and moderate the live chat', @('Open unified chat', 'App polls liveChat/messages (every 10 s min.)', 'Messages shown in window only', 'User types a message / right-click a viewer', 'API: insert, delete, ban, moderator', 'Disconnect = tokens erased'))
)
foreach ($f in $flows) {
    $g.DrawString($f[0], $fB, $ink, 20, $y)
    $x = 20
    for ($i = 0; $i -lt $f[1].Count; $i++) {
        Box $g $x ($y + 40) 205 110 ('Step ' + ($i + 1)) $f[1][$i] $blue
        if ($i -lt $f[1].Count - 1) { Arrow $g ($x + 205) ($y + 95) ($x + 240) ($y + 95) '' }
        $x += 240
    }
    $y += 260
}
$g.DrawString('Data stays on the user PC. Chat messages are never stored. Nothing is sent to the publisher.', $fS, $ink, 20, 860)
$g.Dispose(); $bmp.Save((Join-Path $out 'user-flows.png'), [Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
Write-Output 'OK'
