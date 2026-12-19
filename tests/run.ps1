$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$framework = if ([Environment]::Is64BitOperatingSystem) { 'Framework64' } else { 'Framework' }
$compiler = Join-Path $env:WINDIR "Microsoft.NET\$framework\v4.0.30319\csc.exe"
Push-Location -LiteralPath $root
try {
    New-Item -ItemType Directory -Path .\test-output -Force | Out-Null
    foreach ($name in 'ClientTests', 'WidgetSmoke') {
        $exe = ".\test-output\$name.exe"
        & $compiler /nologo /target:exe "/main:$name" /codepage:65001 /reference:System.Web.Extensions.dll /reference:System.Security.dll /reference:System.Net.Http.dll /reference:System.Numerics.dll /win32icon:OpenDesignWidget.ico /win32manifest:OpenDesignWidget.manifest /resource:OpenDesignWidget-background.jpg,OpenDesignWidget.Background "/out:$exe" OpenDesignWidget.cs OpenDesignClient.cs "tests\$name.cs"
        if ($LASTEXITCODE -ne 0) { throw "$name build failed" }
        & $exe
        if ($LASTEXITCODE -ne 0) { throw "$name failed" }
    }
} finally {
    Pop-Location
}
