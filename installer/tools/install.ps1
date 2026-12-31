# OMDU Revival installer.
# Finds Orcs Must Die! Unchained in your Steam libraries (or asks), backs up every game file it
# changes, patches your own Dashboard files and copies the launcher and hook into the game folder.
# Run it through Install.bat. Undo everything with Uninstall.bat.
param([string]$Game = "", [string]$Join = "")

$ErrorActionPreference = "Stop"
$root  = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$files = Join-Path $root "game-files"

function Say($text, $color = "Gray") { Write-Host $text -ForegroundColor $color }

# ---------------------------------------------------------------- where this folder is
# The server saves every account and match result in its folder. OneDrive can lock files it syncs,
# and Windows Security's "Controlled folder access" blocks programs writing to Desktop and
# Documents, so results can get lost there.
$oneDrives = @($env:OneDrive, $env:OneDriveConsumer, $env:OneDriveCommercial) | Where-Object { $_ }
$inOneDrive = ($root -match '\\OneDrive( - [^\\]+)?\\') -or ($oneDrives | Where-Object { $root.StartsWith($_, [StringComparison]::OrdinalIgnoreCase) })
$cfa = $false
try { $cfa = (Get-MpPreference -ErrorAction Stop).EnableControlledFolderAccess -eq 1 } catch {}
$inProtected = $cfa -and (@([Environment]::GetFolderPath("Desktop"), [Environment]::GetFolderPath("MyDocuments")) |
    Where-Object { $_ -and $root.StartsWith($_, [StringComparison]::OrdinalIgnoreCase) })
if ($inOneDrive -or $inProtected) {
    Say ""
    if ($inOneDrive) { Say "Note: this folder is synced by OneDrive ($root)." Yellow }
    else { Say "Note: this folder is in a place Windows Security's Controlled folder access protects ($root)." Yellow }
    Say "  The server saves your progress and match results here, and Windows may block that." Yellow
    Say "  Best: close this window, move the OMDU-Revival folder somewhere like C:\Games\OMDU-Revival, and run Install.bat from there." Yellow
    $go = Read-Host "Press Enter to install from here anyway, or type q to stop"
    if ($go.Trim().ToLower() -eq "q") { exit 0 }
}

# ---------------------------------------------------------------- find the game
function Find-Game {
    $roots = @()
    foreach ($k in @(
        @{ Path = "HKCU:\Software\Valve\Steam"; Name = "SteamPath" },
        @{ Path = "HKLM:\SOFTWARE\WOW6432Node\Valve\Steam"; Name = "InstallPath" },
        @{ Path = "HKLM:\SOFTWARE\Valve\Steam"; Name = "InstallPath" })) {
        try { $v = (Get-ItemProperty -Path $k.Path -ErrorAction Stop).($k.Name); if ($v) { $roots += ($v -replace '/', '\') } } catch {}
    }
    $roots += "C:\Program Files (x86)\Steam"
    $libs = @()
    foreach ($r in ($roots | Select-Object -Unique)) {
        $libs += $r
        $vdf = Join-Path $r "steamapps\libraryfolders.vdf"
        if (Test-Path $vdf) {
            foreach ($m in [regex]::Matches((Get-Content $vdf -Raw), '"path"\s*"([^"]+)"')) { $libs += ($m.Groups[1].Value -replace '\\\\', '\') }
        }
    }
    foreach ($l in ($libs | Select-Object -Unique)) {
        $g = Join-Path $l "steamapps\common\OrcsMustDieUnchained"
        if (Test-Path (Join-Path $g "Dashboard\Bin\SpitfireDashboard_Data")) { return $g }
    }
    return $null
}

# True once Steam has finished downloading the game (its app manifest says "fully installed").
function Test-SteamDone($g) {
    $mf = Join-Path (Split-Path (Split-Path $g)) "appmanifest_427270.acf"
    if (-not (Test-Path $mf)) { return $true }   # not a Steam library we know: trust the folder
    $m = [regex]::Match((Get-Content $mf -Raw), '"StateFlags"\s*"(\d+)"')
    return (-not $m.Success) -or ([int]$m.Groups[1].Value -eq 4)
}

if (-not $Game) { $Game = Find-Game }
if (-not $Game -or -not (Test-Path (Join-Path $Game "Dashboard\Bin\SpitfireDashboard_Data"))) {
    Say "Orcs Must Die! Unchained was not found in your Steam libraries." Yellow
    Say "It is no longer in the Steam store, but it is still free to add and install with Steam's install link."
    $answer = Read-Host "Press Enter to install it through Steam now (about 6 GB download), or paste the game folder if you have it somewhere else"
    $answer = $answer.Trim('"', ' ')
    if ($answer) { $Game = $answer }
    else {
        Start-Process "steam://install/427270"
        Say "Steam should now show an install window for Orcs Must Die! Unchained. Pick a drive and click Install / Next." Cyan
        Say "Waiting for the download to finish (this window checks every 15 seconds; press Ctrl+C to stop and run Install.bat again later)..."
        while ($true) {
            Start-Sleep -Seconds 15
            $Game = Find-Game
            if ($Game -and (Test-SteamDone $Game)) { break }
        }
        Say "Steam has finished installing the game." Green
    }
}
if (-not (Test-SteamDone $Game)) { throw "Steam is still downloading or updating the game. Let it finish, then run Install.bat again." }
$data = Join-Path $Game "Dashboard\Bin\SpitfireDashboard_Data"
if (-not (Test-Path $data)) { throw "Not the game folder: $Game (no Dashboard\Bin\SpitfireDashboard_Data in it)" }
Say "Game folder: $Game" Cyan

# ---------------------------------------------------------------- how you play
# Host: the OMDU server runs on this PC (alone, or friends connect to you).
# Join: a friend runs the server; this Dashboard connects to their PC (e.g. its Tailscale address).
function Test-Server($addr) {
    try {
        $c = New-Object System.Net.Sockets.TcpClient
        $ok = $c.ConnectAsync($addr, 8302).Wait(3000) -and $c.Connected
        $c.Close(); return $ok
    } catch { return $false }
}
$serverAddr = "127.0.0.1"
$friendsMayJoin = $false
if (-not $Join) {
    Say ""
    Say "How will you play?" Cyan
    Say "  1  On this PC: the OMDU server runs here. Pick this to play alone,"
    Say "     or to be the host your friends join."
    Say "  2  Join a friend: your friend already runs the OMDU server and you connect to their PC"
    $mode = Read-Host "Type 1 or 2 and press Enter (not sure? 1)"
    if ($mode.Trim() -eq "2") {
        $Join = Read-Host "Your friend's address (their Tailscale address, their public IP, or a name like orcs.example.net)"
    }
}
if ($Join) {
    $Join = $Join.Trim()
    if ($Join -notmatch '^(\d{1,3}(\.\d{1,3}){3}|[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)+)$') { throw "That doesn't look like an address (four numbers with dots like 100.64.12.34, or a name like orcs.example.net): $Join" }
    $serverAddr = $Join
    if (Test-Server $serverAddr) { Say "Found your friend's OMDU server at $serverAddr." Green }
    else { Say "Could not reach an OMDU server at $serverAddr right now (it may be off, or not reachable yet). Installing anyway." Yellow }
} else {
    Say ""
    Say "Friends joining you (you can change this later in server\config.json):" Cyan
    Say "  Playing alone? Type n and press Enter."
    $answer = Read-Host "Let friends connect to your server (Tailscale, your home network, or the internet)? (y/n)"
    $friendsMayJoin = $answer.Trim().ToLower().StartsWith("y")
    $publicAddr = ""
    if ($friendsMayJoin) {
        Say "  Only for friends over the internet with ports forwarded on your router (not Tailscale, not your home network)."
        Say "  Don't know it, or not using that? Just press Enter: it can be added later as PublicAddress in server\config.json."
        $publicAddr = (Read-Host "Your public IP or DNS name (or press Enter to skip)").Trim()
        if ($publicAddr -and $publicAddr -notmatch '^(\d{1,3}(\.\d{1,3}){3}|[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)+)$') {
            Say "That doesn't look like an address; skipped (set PublicAddress in server\config.json later)." Yellow
            $publicAddr = ""
        }
    }

    # .NET runtime: only the PC that runs the server needs it.
    $hasDotnet = $false
    try { $hasDotnet = [bool]((& dotnet --list-runtimes 2>$null) -match '^Microsoft\.NETCore\.App 10\.') } catch {}
    if (-not $hasDotnet) {
        Say "The .NET 10 runtime is not installed. The server needs it:" Yellow
        Say "  https://dotnet.microsoft.com/download/dotnet/10.0  (.NET Runtime 10, x64)" Yellow
    }
}

# ---------------------------------------------------------------- backups
$backup = Join-Path $Game "OMDU-Revival-backup"
New-Item -ItemType Directory -Force $backup | Out-Null
function Backup-Once($path) {
    $dest = Join-Path $backup ($path.Substring($Game.Length).TrimStart('\') -replace '\\', '__')
    if ((Test-Path $path) -and -not (Test-Path $dest)) { Copy-Item $path $dest; Say "  backed up $($path.Substring($Game.Length))" }
    return $dest
}

# Rechained swaps SpitfireDashboard.exe for its own launcher; ours needs the original.
$dashExe = Join-Path $Game "Dashboard\Bin\SpitfireDashboard.exe"
if ((Test-Path $dashExe) -and (Get-Item $dashExe).Length -ne 16801792) {
    Say "Note: SpitfireDashboard.exe is not the original Steam file (Project Rechained?). Use Steam's 'Verify integrity of game files' to get it back." Yellow
}

# ---------------------------------------------------------------- Dashboard: Assembly-CSharp.dll
$dll = Join-Path $data "Managed\Assembly-CSharp.dll"
$patch = Get-Content (Join-Path $files "Assembly-CSharp.patch")
$origHash = (($patch | Where-Object { $_ -like 'original-sha256 *' }) -split ' ')[1]
$newHash  = (($patch | Where-Object { $_ -like 'patched-sha256 *' }) -split ' ')[1]
$dllBackup = Backup-Once $dll
$current = (Get-FileHash $dll).Hash
if ($current -eq $newHash) {
    Say "Dashboard code already patched."
} else {
    # Patch your original file: the one in the game folder, or the copy we (or an older version) backed up.
    $base = $null
    foreach ($c in @($dll, $dllBackup, (Join-Path $data "_omdu_original\Assembly-CSharp.dll"))) {
        if ((Test-Path $c) -and (Get-FileHash $c).Hash -eq $origHash) { $base = $c; break }
    }
    if (-not $base) { throw "Assembly-CSharp.dll is not the expected Steam version (hash $current). Verify the game files in Steam and try again." }
    $bytes = [IO.File]::ReadAllBytes($base)
    foreach ($line in $patch) {
        if ($line -notmatch '^(\d+) ([0-9a-f]+)$') { continue }
        $off = [int64]$Matches[1]; $hex = $Matches[2]
        for ($i = 0; $i -lt $hex.Length; $i += 2) { $bytes[$off + $i / 2] = [Convert]::ToByte($hex.Substring($i, 2), 16) }
    }
    $sha = [Security.Cryptography.SHA256]::Create()
    $got = -join ($sha.ComputeHash($bytes) | ForEach-Object { $_.ToString("X2") })
    if ($got -ne $newHash) { throw "Patching gave an unexpected result ($got). Nothing was changed." }
    [IO.File]::WriteAllBytes($dll, $bytes)
    Say "Dashboard code patched." Green
}
# The backup must be the original Steam file (it may have been taken from an already patched game).
if ((Get-FileHash $dllBackup).Hash -ne $origHash) {
    $orig = Join-Path $data "_omdu_original\Assembly-CSharp.dll"
    if ((Test-Path $orig) -and (Get-FileHash $orig).Hash -eq $origHash) { Copy-Item $orig $dllBackup -Force }
    else { Remove-Item $dllBackup; Say "No original Assembly-CSharp.dll to back up; to undo, use Steam's 'Verify integrity of game files'." Yellow }
}

# ---------------------------------------------------------------- Dashboard: DashboardConfig.xml
$cfg = Join-Path $data "Resources\DashboardConfig.xml"
$cfgBackup = Backup-Once $cfg
if ((Get-Content $cfgBackup -Raw) -match '127\.0\.0\.1') {
    $orig = Join-Path $data "_omdu_original\DashboardConfig.xml"
    if (Test-Path $orig) { Copy-Item $orig $cfgBackup -Force } else { Remove-Item $cfgBackup }
}
[xml]$x = Get-Content $cfg -Raw -Encoding UTF8
function Set-Node($name, $value) {
    $n = $x.GameConfig.SelectSingleNode($name)
    if (-not $n) { $n = $x.CreateElement($name); $x.GameConfig.PrependChild($n) | Out-Null }
    $n.InnerText = $value
}
Set-Node "ServerStatusURL" "http://$($serverAddr):8302/"
Set-Node "ServerConfigURL" ""
Set-Node "ServerPort" "2302"
Set-Node "ServerIPAddr" $serverAddr
$x.Save($cfg)
Say "Dashboard pointed at the OMDU server at $serverAddr." Green

# ---------------------------------------------------------------- launcher and hook
foreach ($p in @(
    @{ From = "SpitfireOMDU64.exe"; To = "Binaries\Win64\SpitfireOMDU.exe" },
    @{ From = "SpitfireOMDU32.exe"; To = "Binaries\Win32\SpitfireOMDU.exe" },
    @{ From = "x3daudio1_7.dll";    To = "Binaries\Win64\x3daudio1_7.dll" })) {
    $dest = Join-Path $Game $p.To
    if (-not (Test-Path (Split-Path $dest))) { continue }
    # Not part of the game: nothing to back up, the uninstaller deletes them.
    Copy-Item (Join-Path $files $p.From) $dest -Force
    Say "  installed $($p.To)"
}
Say "Note: Windows Defender may flag x3daudio1_7.dll (it patches the game in memory to host matches)." Yellow
Say "      Don't turn Defender off: README.txt, section 4, shows how to check the file and allow only it." Yellow

# ---------------------------------------------------------------- server settings and play mode
# mode.txt tells Play OMDU.bat whether to start the server here ("host") or not ("join <address>").
$modeFile = Join-Path $root "mode.txt"
if ($Join) {
    Set-Content $modeFile "join $serverAddr" -Encoding ASCII
    Say ""
    Say "Installed. Start the game with 'Play OMDU.bat'. Your friend's server must be running;" Green
    Say "the first time, the Dashboard asks you to choose a name for your account." Green
} else {
    Set-Content $modeFile "host" -Encoding ASCII
    $serverCfg = Join-Path $root "server\config.json"
    $listen = if ($friendsMayJoin) { "0.0.0.0" } else { "127.0.0.1" }
    if (Test-Path $serverCfg) {
        $c = Get-Content $serverCfg -Raw | ConvertFrom-Json
        $c | Add-Member -NotePropertyName ListenAddress -NotePropertyValue $listen -Force
        if ($publicAddr) { $c | Add-Member -NotePropertyName PublicAddress -NotePropertyValue $publicAddr -Force }
        $c | ConvertTo-Json -Depth 20 | Set-Content $serverCfg -Encoding UTF8
    } else {
        $json = '{ "DashboardDataPath": "' + ($data -replace '\\', '\\') + '", "ListenAddress": "' + $listen + '", "PublicAddress": "' + $publicAddr + '" }'
        Set-Content $serverCfg $json -Encoding UTF8
    }
    Say ""
    Say "Installed. Start the game with 'Play OMDU.bat' (it starts the server, then the game through Steam)." Green
    if ($friendsMayJoin) {
        Say "Friends can join your server: give them your address (Tailscale, or your public IP/name) and let" Green
        Say "them pick 'Join a friend' when they run Install.bat. Allow dotnet and SpitfireGame.exe in Windows" Green
        Say "Firewall when asked. Over the internet, forward TCP 2302 and 8302, and UDP 7777-7778 and 7787-7788, to this PC." Green
    }
}
Say "Backups of the original game files are in $backup" Gray
