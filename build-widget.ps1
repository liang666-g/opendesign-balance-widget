param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'bin'),
    [string]$HeaderIcon
)

$ErrorActionPreference = 'Stop'
$framework = if ([Environment]::Is64BitOperatingSystem) { 'Framework64' } else { 'Framework' }
$compiler = Join-Path $env:WINDIR "Microsoft.NET\$framework\v4.0.30319\csc.exe"
$source = Join-Path $PSScriptRoot 'OpenDesignWidget.cs'
$worker = Join-Path $PSScriptRoot 'OpenDesignWidget-data.mjs'
$background = Join-Path $PSScriptRoot 'OpenDesignWidget-background.jpg'
$icon = Join-Path $PSScriptRoot 'OpenDesignWidget.ico'
$manifest = Join-Path $PSScriptRoot 'OpenDesignWidget.manifest'
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$target = Join-Path (Resolve-Path -LiteralPath $OutputDirectory).Path 'OpenDesignWidget.exe'

$compilerOptions = @('/nologo', '/target:winexe', '/optimize+', '/codepage:65001', '/reference:System.Web.Extensions.dll',
    "/win32icon:$icon", "/win32manifest:$manifest", "/resource:$worker,OpenDesignWidget.Data",
    "/resource:$background,OpenDesignWidget.Background", "/out:$target")
if ($HeaderIcon) {
    $headerFile = Get-Item -LiteralPath $HeaderIcon
    Add-Type -AssemblyName System.Drawing
    $headerImage = [System.Drawing.Image]::FromFile($headerFile.FullName)
    $headerImage.Dispose()
    $compilerOptions += "/resource:$($headerFile.FullName),OpenDesignWidget.Emblem"
}

& $compiler @compilerOptions $source
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)." }
Write-Output $target
