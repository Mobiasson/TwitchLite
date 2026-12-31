# Builds TwitchLite into .\build\TwitchLite.exe. Needs the .NET 9 SDK (or newer).
# The player files (mpv + streamlink) are packed from the copy TwitchLite unpacked on this PC.
$ErrorActionPreference = 'Stop'
$engine = "$env:LOCALAPPDATA\TwitchLite\engine1"
if (-not (Test-Path "$engine\mpv") -or -not (Test-Path "$engine\sl")) { throw "Player files not found in $engine. Start TwitchLite once first." }
$zip = Join-Path $env:TEMP 'twitchlite-engine.zip'
if (Test-Path $zip) { Remove-Item $zip }
& "$env:WINDIR\System32\tar.exe" -a -c -f $zip --exclude __pycache__ -C $engine mpv sl
if ($LASTEXITCODE) { throw 'Packing the player files failed' }
& dotnet publish "$PSScriptRoot\src\TwitchLite.csproj" -c Release "-p:EnginePack=$zip" -o "$PSScriptRoot\build" -v q -nologo
if ($LASTEXITCODE) { throw 'Build failed' }
Remove-Item $zip
"Built: $PSScriptRoot\build\TwitchLite.exe"
