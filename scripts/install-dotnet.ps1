$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$script = Join-Path $env:TEMP 'dotnet-install.ps1'
Invoke-WebRequest -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $script -UseBasicParsing
& $script -Channel 10.0 -InstallDir (Join-Path $env:LOCALAPPDATA 'dotnet') -NoPath
if ($LASTEXITCODE -ne 0) { Write-Host 'DOTNET-INSTALL-FAILED'; exit 1 }
Write-Host 'DOTNET-INSTALL-OK'
& (Join-Path $env:LOCALAPPDATA 'dotnet\dotnet.exe') --version
