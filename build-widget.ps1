param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'bin'),
    [string]$HeaderIcon
)

$ErrorActionPreference = 'Stop'
$framework = if ([Environment]::Is64BitOperatingSystem) { 'Framework64' } else { 'Framework' }
$compiler = Join-Path $env:WINDIR "Microsoft.NET\$framework\v4.0.30319\csc.exe"
$source = Join-Path $PSScriptRoot 'OpenDesignWidget.cs'
$client = Join-Path $PSScriptRoot 'OpenDesignClient.cs'
$background = Join-Path $PSScriptRoot 'OpenDesignWidget-background.jpg'
$icon = Join-Path $PSScriptRoot 'OpenDesignWidget.ico'
$manifest = Join-Path $PSScriptRoot 'OpenDesignWidget.manifest'
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$target = Join-Path (Resolve-Path -LiteralPath $OutputDirectory).Path 'OpenDesignWidget.exe'

$compilerOptions = @('/nologo', '/target:winexe', '/optimize+', '/codepage:65001', '/reference:System.Web.Extensions.dll',
    '/reference:System.Net.Http.dll', '/reference:System.Security.dll', '/reference:System.Numerics.dll',
    "/win32icon:$icon", "/win32manifest:$manifest",
    "/resource:$background,OpenDesignWidget.Background", "/out:$target")
if ($HeaderIcon) {
    $headerFile = Get-Item -LiteralPath $HeaderIcon
    Add-Type -AssemblyName System.Drawing
    $headerImage = [System.Drawing.Image]::FromFile($headerFile.FullName)
    $headerImage.Dispose()
    $compilerOptions += "/resource:$($headerFile.FullName),OpenDesignWidget.Emblem"
}

& $compiler @compilerOptions $source $client
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)." }
Write-Output $target
