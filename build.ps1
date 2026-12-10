#requires -version 7
$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot

Write-Host 'Publishing GUI (framework-dependent)...'
dotnet publish "$root\src\M3u8dl.Gui\M3u8dl.Gui.csproj" -c Release -o "$root\dist"
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit code $LASTEXITCODE); is m3u8dl-gui.exe still running?" }

Write-Host "Done: $root\dist\m3u8dl-gui.exe"
