<#
.SYNOPSIS
    Publishes Decluttr (Release, self-contained, win-x64) and builds the Inno Setup installer.

.DESCRIPTION
    Output:
      artifacts\publish\                         the published app
      artifacts\installer\Decluttr-Setup-<version>-x64.exe

    The version comes from Directory.Build.props, so there's one place to change it.

.PARAMETER PublishOnly
    Publish the app but don't build the installer.
#>
[CmdletBinding()]
param(
    [switch] $PublishOnly
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$publish = Join-Path $root 'artifacts\publish'
$installerOut = Join-Path $root 'artifacts\installer'

[xml] $props = Get-Content (Join-Path $root 'Directory.Build.props')
$version = ($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
if (-not $version) { throw 'No <Version> in Directory.Build.props.' }

$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
$dotnet = if ($dotnet) { $dotnet.Source } else { Join-Path $env:ProgramFiles 'dotnet\dotnet.exe' }

Write-Host "Publishing Decluttr $version..."
if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
& $dotnet publish (Join-Path $root 'src\Decluttr.App\Decluttr.App.csproj') `
    -c Release -p:Platform=x64 -r win-x64 --self-contained true -o $publish
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)." }
if (-not (Test-Path (Join-Path $publish 'Decluttr.exe'))) { throw 'Decluttr.exe is missing from the publish output.' }

if ($PublishOnly) { return }

$iscc = @(
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 is not installed. Run: winget install JRSoftware.InnoSetup' }

Write-Host "Building the installer with $iscc..."
& $iscc "/DAppVersion=$version" "/DPublishDir=$publish" "/O$installerOut" (Join-Path $root 'installer\Decluttr.iss')
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed ($LASTEXITCODE)." }

Get-ChildItem $installerOut -Filter "Decluttr-Setup-$version-x64.exe" | ForEach-Object {
    Write-Host ("Built {0} ({1:N1} MB)" -f $_.FullName, ($_.Length / 1MB))
}
