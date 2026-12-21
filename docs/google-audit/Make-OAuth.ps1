Add-Type -AssemblyName System.Drawing
$d = $PSScriptRoot
$a = [Drawing.Image]::FromFile((Join-Path $d 'oauth-1.jpg')); $b = [Drawing.Image]::FromFile((Join-Path $d 'oauth-2.jpg'))
$bmp = New-Object Drawing.Bitmap(1160, 900); $g = [Drawing.Graphics]::FromImage($bmp)
$g.Clear([Drawing.Color]::White); $g.TextRenderingHint = 'ClearTypeGridFit'
$f = New-Object Drawing.Font('Segoe UI', 14, [Drawing.FontStyle]::Bold)
$g.DrawString('Stream Launcher - OAuth flow (scope youtube.force-ssl)', (New-Object Drawing.Font('Segoe UI', 18, [Drawing.FontStyle]::Bold)), [Drawing.Brushes]::Black, 20, 10)
$g.DrawString('1. Account chooser (app name and logo verified)', $f, [Drawing.Brushes]::Black, 20, 55)
$g.DrawString('2. Consent screen with privacy policy and terms links', $f, [Drawing.Brushes]::Black, 600, 55)
$g.DrawImage($a, 20, 90, 544, 773); $g.DrawImage($b, 600, 90, 544, 773)
$g.Dispose(); $bmp.Save((Join-Path $d 'oauth-flow.png'), [Drawing.Imaging.ImageFormat]::Png)
'OK'
