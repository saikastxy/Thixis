#Requires -Version 5.1
[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path (Split-Path $PSScriptRoot) 'dist'),
    [string]$GoExecutable = 'go'
)

$ErrorActionPreference = 'Stop'
$go = (Get-Command $GoExecutable -CommandType Application -ErrorAction Stop).Source
$out = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
New-Item -ItemType Directory -Path $out -Force | Out-Null
$stage = Join-Path $out ('.lanterminal-' + [guid]::NewGuid().ToString('N'))
$buildFiles = @('LanTerminal.exe', 'LanTerminal-amd64', 'LanTerminal-arm64',
    'LanTerminal-macOS.zip', 'LanTerminal-LICENSES.txt')
New-Item -ItemType Directory -Path $stage | Out-Null

function Invoke-Go([string[]]$GoArguments) {
    & $go @GoArguments
    if ($LASTEXITCODE -ne 0) { throw "Go build step failed ($LASTEXITCODE): $($GoArguments[0])" }
}

$priorOS = $env:GOOS
$priorArch = $env:GOARCH
$priorCgo = $env:CGO_ENABLED
Push-Location -LiteralPath $PSScriptRoot
try {
    $env:GOOS = 'windows'
    $env:GOARCH = 'amd64'
    $env:CGO_ENABLED = '0'
    Invoke-Go @('test', '-mod=readonly', '-count=1', '.')
    $modules = New-Object 'Collections.Generic.HashSet[string]'
    $template = '{{with .Module}}{{if not .Main}}{{.Path}}|{{.Version}}|{{.Dir}}{{end}}{{end}}'
    foreach ($target in @(
        @{ OS = 'windows'; Arch = 'amd64'; File = 'LanTerminal.exe' },
        @{ OS = 'darwin'; Arch = 'amd64'; File = 'LanTerminal-amd64' },
        @{ OS = 'darwin'; Arch = 'arm64'; File = 'LanTerminal-arm64' }
    )) {
        $env:GOOS = $target.OS
        $env:GOARCH = $target.Arch
        Invoke-Go @('build', '-mod=readonly', '-trimpath', '-buildvcs=false', '-ldflags=-s -w',
            '-o', (Join-Path $stage $target.File), '.')
        foreach ($line in (Invoke-Go @('list', '-mod=readonly', '-deps', '-f', $template, '.'))) {
            if ($line) { [void]$modules.Add($line) }
        }
    }

    $goRoot = (Invoke-Go @('env','GOROOT')).Trim()
    $goVersion = (Invoke-Go @('env','GOVERSION')).Trim()
    $components = @("Go|$goVersion|$goRoot") + @($modules | Sort-Object)
    $notice = New-Object Text.StringBuilder
    foreach ($component in $components) {
        $name, $version, $directory = $component.Split('|')
        [void]$notice.AppendLine("$name $version")
        foreach ($document in @('LICENSE','PATENTS')) {
            $source = Join-Path $directory $document
            if ($document -eq 'PATENTS' -and !(Test-Path -LiteralPath $source)) { continue }
            [void]$notice.AppendLine($document)
            [void]$notice.AppendLine([IO.File]::ReadAllText($source))
        }
        [void]$notice.AppendLine()
    }
    [IO.File]::WriteAllText((Join-Path $stage 'LanTerminal-LICENSES.txt'), $notice.ToString())

    # Build the Finder archive on Windows with Unix creator/mode metadata.
    $env:GOOS = 'windows'
    $env:GOARCH = 'amd64'
    Invoke-Go @('run', '-mod=readonly', './packaging', $stage, (Join-Path $PSScriptRoot 'LanTerminal.command'))
    foreach ($file in @('LanTerminal.exe', 'LanTerminal-LICENSES.txt', 'LanTerminal-macOS.zip')) {
        $source = Join-Path $stage $file
        $dest = Join-Path $out $file
        if (Test-Path -LiteralPath $dest) {
            [IO.File]::Replace($source, $dest, [NullString]::Value)
        } else {
            [IO.File]::Move($source, $dest)
        }
    }
} finally {
    $env:GOOS = $priorOS
    $env:GOARCH = $priorArch
    $env:CGO_ENABLED = $priorCgo
    Pop-Location
    foreach ($file in $buildFiles) {
        $path = Join-Path $stage $file
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
    }
    [IO.Directory]::Delete($stage)
}
