# Builds and runs the TwitchLite tests out of sight. Uses its own folder and a made-up login, never the real one.
# .\run.ps1             all tests      .\run.ps1 picker     one of: loginonly, picker, font, ontop, ontopstart (after ontop), ontopwindows, vodlist, replay, replayreal, vodfind, vod, vodend, vodlong, switch, live, livefull, livemouse, liverec, sound, quickclose
# -Built skips the build, and -Work uses another copy of the test folder, so groups can run side by side.
param([string[]]$Mode = @('loginonly', 'picker', 'font', 'ontop', 'ontopstart', 'ontopwindows', 'vodlist', 'replay', 'replayreal', 'vodfind', 'vod', 'vodend', 'vodlong', 'switch', 'live', 'livefull', 'livemouse', 'liverec', 'sound', 'quickclose'), [switch]$Built, [string]$Work = (Join-Path $env:TEMP 'twitchlite-tests'))
$ErrorActionPreference = 'Stop'
$engine = "$env:LOCALAPPDATA\TwitchLite\engine1"
if (-not (Test-Path "$engine\mpv")) { throw "Player files not found in $engine. Start TwitchLite once first." }
if (-not (Test-Path "$work\engine\mpv")) { robocopy $engine "$work\engine" /E /NFL /NDL /NJH /NJS /NP | Out-Null; if ($LASTEXITCODE -ge 8) { throw 'Copying the player files failed' } }
if (-not $Built) { dotnet build "$PSScriptRoot\check.csproj" -c Release -o $work -v q -nologo; if ($LASTEXITCODE) { throw 'Build failed' } }
if ($Mode -contains 'switch' -or $Mode -match '^live' -or $Mode -contains 'vod' -or $Mode -contains 'sound' -or $Mode -contains 'quickclose') {
    # The switching test needs two channels that are live right now.
    $live = @(); foreach ($c in 'gaules', 'eslcs', 'lirik', 'esl_dota2', 'bobross', 'caedrel', 'monstercat') {
        if ((& "$engine\sl\bin\streamlink.exe" --no-config "twitch.tv/$c" | Out-String) -match 'Available streams') { $live += $c }; if ($live.Count -eq 2) { break } }
    if ($live.Count -lt 2) { throw 'Found no two live channels. Add some to the list in run.ps1.' }
    $env:TL_LIVE = $live -join ','; "Live channels used: $env:TL_LIVE"
}
if ($Mode -match '^(vod(find|end|long)?|replayreal|sound)$') {
    # A finished video of 3 to 26 hours, and one longer than 27 hours, found with the same public id the stream fetcher uses.
    $cid = Select-String -Path "$engine\sl\pkgs\streamlink\plugins\twitch.py" -Pattern 'kimne78[a-z0-9]+' | Select-Object -First 1 | ForEach-Object { $_.Matches[0].Value }; $n = $null; $x = $null
    foreach ($c in 'esl_dota2', 'gaules', 'caedrel', 'xqc', 'lirik') {
        $q = @{ query = "{user(login:`"$c`"){videos(first:5,type:ARCHIVE,sort:TIME){edges{node{id lengthSeconds status}}}}}" } | ConvertTo-Json
        $r = Invoke-RestMethod 'https://gql.twitch.tv/gql' -Method Post -Headers @{ 'Client-ID' = $cid } -Body $q -TimeoutSec 15
        foreach ($e in $r.data.user.videos.edges.node) { if ($e.status -ne 'RECORDED') { continue }; if ($e.lengthSeconds -gt 101000) { if (-not $x) { $x = $e.id } } elseif ($e.lengthSeconds -gt 10800 -and $e.lengthSeconds -lt 90000 -and -not $n) { $n = $e.id } }
        if ($n -and $x) { break } }
    if (-not $n -or -not $x) { throw 'Found no suitable videos. Add channels to the list in run.ps1.' }
    $env:TL_VODS = "$n,$x"; "Videos used: $env:TL_VODS"
}
if ($Mode -contains 'liverec') {
    # A live stream of 2 to 24 hours that is being recorded, and one that is not.
    $cid = Select-String -Path "$engine\sl\pkgs\streamlink\plugins\twitch.py" -Pattern 'kimne78[a-z0-9]+' | Select-Object -First 1 | ForEach-Object { $_.Matches[0].Value }
    $r = $null; for ($i = 0; $i -lt 4 -and -not $r.data.streams; $i++) { $r = Invoke-RestMethod 'https://gql.twitch.tv/gql' -Method Post -Headers @{ 'Client-ID' = $cid } -Body '{"query":"{streams(first:30){edges{node{broadcaster{login} archiveVideo{id lengthSeconds createdAt}}}}}"}' -TimeoutSec 15 }; $all = $r.data.streams.edges.node | Where-Object { $_.broadcaster }
    $env:TL_REC = ($all | Where-Object { $_.archiveVideo.createdAt -and ($h = ([datetime]::UtcNow - ([datetime]$_.archiveVideo.createdAt).ToUniversalTime()).TotalHours) -gt 2 -and $h -lt 24 } | Select-Object -First 1).broadcaster.login
    $env:TL_NOREC = ($all | Where-Object { -not $_.archiveVideo } | Select-Object -First 1).broadcaster.login; "Recorded: $env:TL_REC, not recorded: $env:TL_NOREC"; if (-not $env:TL_REC -or -not $env:TL_NOREC) { throw 'Found no suitable live streams.' }
}
function Get-Left { @(Get-Process mpv, streamlink -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$work\*" }) }
$bad = 0; foreach ($m in $Mode) { "== $m"
    # quickclose: the app closes a moment after a channel is picked, and nothing may be left running.
    if ($m -eq 'quickclose') { foreach ($ms in 0, 1, 2, 3, 4, 5, 6, 8, 10, 12, 14, 17, 20, 25, 30, 40, 60, 300, 1500) { python "$PSScriptRoot\hid.py" "$work\check.exe" "quickclose$ms" | Out-Null } } else { python "$PSScriptRoot\hid.py" "$work\check.exe" $m; if ($LASTEXITCODE) { $bad++ } }
    if (Get-Left) { Start-Sleep 3 }; $left = Get-Left; if ($left) { "FAIL left running after ${m}: $($left.Id)"; $bad++; $left | Stop-Process -Force } else { 'ok   nothing left running' } }
if ($bad) { "$bad test group(s) FAILED"; exit 1 } else { 'All test groups passed'; exit 0 }
