# OMDU Revival uninstaller: puts back every game file the installer (or the launcher) changed.
# Your progress (server\player.json) is kept. Steam's "Verify integrity of game files" also works.
param([string]$Game = "")

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
function Say($text, $color = "Gray") { Write-Host $text -ForegroundColor $color }

if (-not $Game) {
    $cfg = Join-Path $root "server\config.json"
    if (Test-Path $cfg) {
        $data = (Get-Content $cfg -Raw | ConvertFrom-Json).DashboardDataPath
        if ($data) { $Game = (Resolve-Path (Join-Path $data "..\..\..")).Path }
    }
}
if (-not $Game -or -not (Test-Path (Join-Path $Game "OMDU-Revival-backup"))) {
    $Game = (Read-Host "Paste the game folder (the one that contains Binaries and Dashboard)").Trim('"', ' ')
}
$backup = Join-Path $Game "OMDU-Revival-backup"
if (-not (Test-Path $backup)) { throw "No OMDU Revival backup found in $Game" }

# Files we added that were not there before.
foreach ($f in @("Binaries\Win64\SpitfireOMDU.exe", "Binaries\Win32\SpitfireOMDU.exe", "Binaries\Win64\x3daudio1_7.dll")) {
    $p = Join-Path $Game $f
    if (Test-Path $p) { Remove-Item $p; Say "  removed $f" }
}
# Everything we backed up goes back.
foreach ($b in Get-ChildItem $backup -File) {
    $dest = Join-Path $Game ($b.Name -replace '__', '\')
    Copy-Item $b.FullName $dest -Force
    Say "  restored $($b.Name -replace '__', '\')"
}
# The launcher unpacks SpitfireGame.upk once and keeps the original as .omdu-packed.
Get-ChildItem (Join-Path $Game "SpitfireGame") -Recurse -Filter "*.omdu-packed" -ErrorAction SilentlyContinue | ForEach-Object {
    $orig = $_.FullName -replace '\.omdu-packed$', ''
    Move-Item $_.FullName $orig -Force
    Say "  restored $($orig.Substring($Game.Length))"
}
Remove-Item $backup -Recurse -Force
# Play OMDU.bat asks for Install.bat again next time.
$modeFile = Join-Path $root "mode.txt"
if (Test-Path $modeFile) { Remove-Item $modeFile }
Say "The game files are back to the originals." Green
