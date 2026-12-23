#Requires -Version 5.1
[CmdletBinding()]
param(
    [ValidateRange(1, 10000)][int]$Frames = 90,
    [switch]$SlowLink,
    [switch]$LoopbackTls,
    [ValidateSet('EncodeOnly','Fit','Native')][string]$View = 'EncodeOnly',
    [ValidateRange(0,3)][int]$Pressure = 0,
    [string]$SourceDirectory = (Split-Path -Parent $PSScriptRoot)
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$out = Join-Path $root 'dist\checks\benchmark'
New-Item -ItemType Directory -Path $out -Force | Out-Null
$dll = Join-Path $root 'third-party\libjpeg-turbo\turbojpeg.dll'
if ((Get-FileHash -LiteralPath $dll).Hash -ne '3DD7A8A99DD744B4F53D8C8108CCA703ABE25C99CC526FC6BFC49CE681F975FD') {
    throw 'Unexpected libjpeg-turbo binary.'
}
Copy-Item -LiteralPath $dll -Destination $out -Force
$exe = Join-Path $out 'DesktopBenchmark.exe'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$sources = @('HostDesktop.cs', 'DesktopProtocol.cs', 'DesktopJpegDecoder.cs') |
    ForEach-Object { Join-Path $SourceDirectory $_ }
$bands = Join-Path $SourceDirectory 'DesktopJpegBands.cs'
if (Test-Path -LiteralPath $bands) { $sources += $bands }
if ($View -ne 'EncodeOnly') { $sources += @('/define:MEASURE_CAPTURE', (Join-Path $PSScriptRoot 'OffscreenPage.cs')) }
if ($SlowLink) { $Pressure = 1 }
& $compiler /nologo /optimize+ /warnaserror+ /codepage:65001 /platform:x64 /target:exe "/out:$exe" `
    /r:System.Drawing.dll /r:System.Windows.Forms.dll @sources (Join-Path $PSScriptRoot 'DesktopBenchmark.cs')
if ($LASTEXITCODE -ne 0) { throw 'Desktop benchmark build failed.' }
& $exe $Frames $SlowLink.IsPresent $LoopbackTls.IsPresent $View $Pressure
if ($LASTEXITCODE -ne 0) { throw 'Desktop benchmark failed.' }
