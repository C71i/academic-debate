param([string]$OutputDir = 'publish\AcademicDebate.WinUI-win-x64')
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$outputPath = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot $OutputDir))
$assetsFile = Join-Path $PSScriptRoot 'obj\project.assets.json'
if (-not (Test-Path -LiteralPath $assetsFile)) {
    $nugetConfig = Join-Path $PSScriptRoot 'NuGet.Config'
    dotnet restore AcademicDebate.WinUI.csproj --configfile $nugetConfig -p:Platform=x64
    if ($LASTEXITCODE -ne 0) {
        throw "WinUI restore failed with exit code $LASTEXITCODE."
    }
}

dotnet publish AcademicDebate.WinUI.csproj -c Release -r win-x64 --self-contained true --no-restore -p:Platform=x64 -o $outputPath
if ($LASTEXITCODE -ne 0) {
    throw "WinUI publish failed with exit code $LASTEXITCODE."
}

$exePath = Join-Path $outputPath 'AcademicDebate.WinUI.exe'
if (-not (Test-Path -LiteralPath $exePath)) {
    throw "Publish completed without the expected EXE: $exePath"
}

foreach ($xamlPage in @('App.xbf', 'MainWindow.xbf')) {
    if (-not (Test-Path -LiteralPath (Join-Path $outputPath $xamlPage))) {
        throw "Publish completed without required WinUI page file: $xamlPage"
    }
}

$projectRoot = Split-Path $PSScriptRoot -Parent
$buildTools = Join-Path $projectRoot '.nuget\microsoft.windows.sdk.buildtools\10.0.22621.756\bin\10.0.22621.0\x64'
$makePri = Join-Path $buildTools 'makepri.exe'
if (-not (Test-Path -LiteralPath $makePri)) {
    throw "Windows SDK MakePri tool was not found: $makePri"
}

$priInput = Join-Path $PSScriptRoot ("obj\publish-pri-input-" + [Guid]::NewGuid().ToString('N'))
$priConfig = Join-Path $priInput 'priconfig.xml'
New-Item -ItemType Directory -Path $priInput -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $outputPath 'App.xbf'), (Join-Path $outputPath 'MainWindow.xbf') -Destination $priInput -Force
Get-ChildItem -LiteralPath $outputPath -Filter 'Microsoft.UI*.pri' -File | Copy-Item -Destination $priInput -Force
& $makePri createconfig /cf $priConfig /dq en-US *> $null
if ($LASTEXITCODE -ne 0) {
    throw "MakePri failed to create its configuration with exit code $LASTEXITCODE."
}

$appPri = Join-Path $priInput 'resources.pri'
& $makePri new /pr $priInput /cf $priConfig /in AcademicDebate.WinUI /of $appPri /o *> $null
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $appPri)) {
    throw "MakePri failed to create the application resource index with exit code $LASTEXITCODE."
}

Get-ChildItem -LiteralPath $priInput -Filter 'resources*.pri' -File | Copy-Item -Destination $outputPath -Force
if (-not (Test-Path -LiteralPath (Join-Path $outputPath 'resources.pri'))) {
    throw 'Publish completed without the application resource index resources.pri.'
}

$keepCultures = @('zh-CN', 'en-us')
$removedCultures = 0
foreach ($directory in Get-ChildItem -LiteralPath $outputPath -Directory) {
    try {
        [System.Globalization.CultureInfo]::GetCultureInfo($directory.Name) | Out-Null
        if ($keepCultures -notcontains $directory.Name) {
            Remove-Item -LiteralPath $directory.FullName -Recurse -Force
            $removedCultures++
        }
    }
    catch [System.Globalization.CultureNotFoundException] { }
}

Write-Host "Removed $removedCultures non-Chinese language resource folders."
Get-ChildItem -LiteralPath $outputPath -Filter 'resources.language-*.pri' -File |
    Where-Object { $_.Name -ne 'resources.language-zh-hans.pri' } |
    Remove-Item -Force
Get-ChildItem -LiteralPath $outputPath -Recurse -File | Where-Object { $_.Extension -in @('.pdb', '.xml') } | Remove-Item -Force
Write-Host "Published application: $exePath"
