param(
    [string]$Version = "0.10.14",
    [string]$OutputDir = "..\publish\installer"
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$env:DOTNET_CLI_HOME = Join-Path $PSScriptRoot ".dotnet-cli"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
$env:APPDATA = Join-Path $PSScriptRoot ".nuget-user"
New-Item -ItemType Directory -Path $env:DOTNET_CLI_HOME, $env:APPDATA -Force | Out-Null

& ..\winui-prototype\publish.ps1
if ($LASTEXITCODE -ne 0) { throw "Application publish failed with exit code $LASTEXITCODE." }
Set-Location $PSScriptRoot

$payloadSource = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\winui-prototype\publish\AcademicDebate.WinUI-win-x64"))
$payloadZip = Join-Path $PSScriptRoot "Payload.zip"
if (Test-Path -LiteralPath $payloadZip) { Remove-Item -LiteralPath $payloadZip -Force }
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $payloadSource,
    $payloadZip,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false)

$outputPath = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot $OutputDir))
if (Test-Path -LiteralPath $outputPath) { Remove-Item -LiteralPath $outputPath -Recurse -Force }

dotnet restore AcademicDebate.Setup.csproj -r win-x64 --configfile NuGet.Config
if ($LASTEXITCODE -ne 0) { throw "Installer restore failed with exit code $LASTEXITCODE." }

dotnet publish AcademicDebate.Setup.csproj -c Release -r win-x64 --self-contained true --no-restore `
    -p:PublishSingleFile=false -p:DebugType=None -p:DebugSymbols=false -o $outputPath
if ($LASTEXITCODE -ne 0) { throw "Installer build failed with exit code $LASTEXITCODE." }

$builtExe = Join-Path $outputPath "AcademicDebate.Setup.exe"
$finalExe = Join-Path $outputPath "论室-$Version-安装程序.exe"
if (-not (Test-Path -LiteralPath $builtExe)) { throw "Installer executable was not produced." }
Move-Item -LiteralPath $builtExe -Destination $finalExe
Get-ChildItem -LiteralPath $outputPath -Recurse -File | Where-Object { $_.Extension -in @(".pdb", ".xml") } | Remove-Item -Force

$finalZip = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\publish\论室-$Version-安装程序.zip"))
if (Test-Path -LiteralPath $finalZip) { Remove-Item -LiteralPath $finalZip -Force }
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $outputPath,
    $finalZip,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $true)

Write-Host "Created installer: $finalExe"
Write-Host "Created installer package: $finalZip"
