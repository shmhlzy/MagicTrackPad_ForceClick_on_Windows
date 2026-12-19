param([switch]$Tests, [string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$outDir = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path $PSScriptRoot 'release' }
$objDir = Join-Path $PSScriptRoot 'obj'
$null = New-Item -ItemType Directory -Force -Path $outDir,$objDir
$iconFile = Join-Path $objDir 'trackpad.ico'
& (Join-Path $PSScriptRoot 'make-icon.ps1') -Path $iconFile
$sources = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src') -Filter '*.cs')
$transitionSources = @('PeekBackdrop.cs','PeekWindowMask.cs','PeekWindowMirror.cs','PeekWindowTransition.cs','PeekWindowTransitionSurface.cs')
# Keep the old external-transition sources available to their regression harness.
$appSources = @($sources | Where-Object { $_.Name -notin $transitionSources } | ForEach-Object FullName)
$argsBase = @('/nologo','/codepage:65001','/platform:x64','/optimize+','/warn:4','/r:System.Windows.Forms.dll','/r:System.Drawing.dll','/r:System.Core.dll','/r:System.Xml.dll','/r:Microsoft.CSharp.dll','/r:System.IO.Compression.dll')
foreach ($lib in @('WindowsBase','PresentationCore','PresentationFramework','UIAutomationClient','UIAutomationTypes')) { $argsBase += ('/r:' + (Join-Path $framework "WPF\$lib.dll")) }
$sdkRoots = @()
if ($env:WindowsSdkDir) { $sdkRoots += $env:WindowsSdkDir }
if (${env:ProgramFiles(x86)}) { $sdkRoots += (Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10') }
$winmd = foreach ($sdk in ($sdkRoots | Select-Object -Unique)) {
    $union = Join-Path $sdk 'UnionMetadata'
    $versions = Get-ChildItem -LiteralPath $union -Directory -ErrorAction SilentlyContinue |
        Where-Object Name -Match '^\d+\.\d+\.\d+\.\d+$' | Sort-Object { [version]$_.Name } -Descending
    foreach ($version in $versions) {
        $file = Join-Path $version.FullName 'Windows.winmd'
        if (Test-Path -LiteralPath $file -PathType Leaf) { $file; break }
    }
}
$windowsMetadata = $winmd | Select-Object -First 1
if (!$windowsMetadata) { throw 'Windows SDK UnionMetadata/Windows.winmd is required to compile the PDF preview.' }
$argsBase += @('/r:System.Xaml.dll','/r:System.Runtime.dll','/r:System.Runtime.WindowsRuntime.dll','/r:System.Data.dll',
    ('/r:' + $windowsMetadata), ('/resource:' + (Join-Path $PSScriptRoot 'THIRD-PARTY-NOTICES.txt') + ',PowerToys.LICENSE.txt'))
$cadRuntime = @(& (Join-Path $PSScriptRoot 'restore-cad-runtime.ps1') -ObjectDirectory $objDir)
$argsBase += @($cadRuntime | ForEach-Object { '/r:' + $_ })
$exe = Join-Path $outDir 'TrackpadForceClick.exe'
& $compiler @argsBase '/target:winexe' "/win32icon:$iconFile" ('/win32manifest:' + (Join-Path $PSScriptRoot 'src\app.manifest')) "/out:$exe" @appSources
if ($LASTEXITCODE -ne 0) { throw 'Application build failed.' }
Copy-Item -LiteralPath $cadRuntime -Destination $outDir -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'CAD-DEPENDENCIES.txt') -Destination $outDir -Force
if ($Tests) {
    $checksExe = Join-Path $objDir 'TrackpadForceClick.Checks.exe'
    $checkSources = @((Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'tests') -Filter '*.cs').FullName)
    $allSources = @($sources.FullName)
    & $compiler @argsBase '/target:exe' '/main:TrackpadForceClick.Checks' ('/win32manifest:' + (Join-Path $PSScriptRoot 'src\app.manifest')) "/out:$checksExe" @allSources @checkSources
    if ($LASTEXITCODE -ne 0) { throw 'Checks build failed.' }
    Copy-Item -LiteralPath $cadRuntime -Destination $objDir -Force
    & $checksExe --sync-preview
    if ($LASTEXITCODE) { throw "Preview sync checks failed." }
    & $checksExe
    if ($LASTEXITCODE -ne 0) { throw 'Checks failed.' }
}
Write-Output $exe
