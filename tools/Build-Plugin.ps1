# Empaquette le plugin Stream Deck (dépôt Streamdeck_rimfire) dans assets\rimfire.streamDeckPlugin, embarqué dans StreamLauncher.exe.
param([string]$Source = (Join-Path $PSScriptRoot '..\..\Streamdeck_rimfire\fr.tomline.rimfire.sdPlugin'))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$src = (Resolve-Path $Source).Path
$out = Join-Path $PSScriptRoot '..\assets\rimfire.streamDeckPlugin'
if (Test-Path $out) { Remove-Item $out }
$zip = [IO.Compression.ZipFile]::Open($out, 'Create')
try {
  Get-ChildItem $src -Recurse -File | ForEach-Object {
    $rel = 'fr.tomline.rimfire.sdPlugin/' + $_.FullName.Substring($src.Length + 1).Replace('\', '/')
    [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $_.FullName, $rel, 'Optimal')
  }
} finally { $zip.Dispose() }
"OK plugin : $out ($((Get-Item $out).Length) octets)"
