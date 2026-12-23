#Requires -Version 5.1
[CmdletBinding()]
param([string]$OutputDirectory, [string]$GoExecutable = 'go',
    [switch]$TestFileWindow)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $root 'dist' }
$out = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $compiler) -or
    (Get-ItemPropertyValue -LiteralPath 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full' -Name Release) -lt 528040) {
    throw '构建需要 64 位 Windows 和 .NET Framework 4.8 或更新版本。'
}
New-Item -ItemType Directory -Path $out -Force | Out-Null
$common = @('/nologo', '/optimize+', '/warn:4', '/warnaserror+', '/codepage:65001',
    '/r:System.dll', '/r:System.Core.dll')
$gui = @('/target:winexe', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll',
    "/win32manifest:$(Join-Path $root 'controller\app.manifest')")

function Invoke-Compiler([string[]]$CompilerArguments) {
    & $compiler @CompilerArguments
    if ($LASTEXITCODE -ne 0) { throw "C# build failed ($LASTEXITCODE)." }
}

$client = Join-Path $out 'Controller.exe'
$hostExe = Join-Path $out 'Host.exe'
$agentExe = Join-Path $out 'LanDesktopAgent.exe'
$testDir = Join-Path $out 'checks'
New-Item -ItemType Directory -Path $testDir -Force | Out-Null
$art = Join-Path $root 'direct\ThixisArt.cs'
$edgeArt = Join-Path $root 'direct\DesktopEdgeArt.cs'
$theme = @($art, $edgeArt, (Join-Path $root 'direct\DesktopEdgeStyle.cs'), (Join-Path $root 'direct\ThixisWindow.cs'),
    (Join-Path $root 'direct\Acrylic.cs'), (Join-Path $root 'direct\AcrylicControls.cs'))
$iconMaker = Join-Path $testDir 'ThixisIcon.exe'
$icon = Join-Path $testDir 'Thixis.ico'
Invoke-Compiler ($common + @('/target:exe', '/r:System.Drawing.dll', "/out:$iconMaker", $art, (Join-Path $root 'packaging\ThixisIcon.cs')))
& $iconMaker $icon
if ($LASTEXITCODE -ne 0) { throw 'Thixis icon generation failed.' }
$gui += "/win32icon:$icon"
$jpegLibrary = Join-Path $root 'third-party\libjpeg-turbo\turbojpeg.dll'
if ((Get-FileHash -LiteralPath $jpegLibrary).Hash -ne '3DD7A8A99DD744B4F53D8C8108CCA703ABE25C99CC526FC6BFC49CE681F975FD') {
    throw 'Unexpected libjpeg-turbo binary. Check the upstream x64 release before building.'
}
Copy-Item -LiteralPath $jpegLibrary -Destination (Join-Path $out 'turbojpeg.dll') -Force
Copy-Item -LiteralPath $jpegLibrary -Destination (Join-Path $testDir 'turbojpeg.dll') -Force
$testExe = Join-Path $testDir 'ClientTests.exe'
$connection = Join-Path $root 'controller\Connection.cs'
$bridge = Join-Path $root 'controller\AgentBridge.cs'
$packets = @('/r:System.Web.Extensions.dll', (Join-Path $root 'controller\JsonPacket.cs'))
$desktopPipe = $packets + @((Join-Path $root 'controller\DesktopPipe.cs'))
$agentSources = @($connection, $bridge, (Join-Path $root 'controller\DesktopMcp.cs')) + $desktopPipe
$direct = Join-Path $root 'direct'
$protocol = Join-Path $direct 'DesktopProtocol.cs'
$hostPerformance = @((Join-Path $direct 'HostPerformance.cs'), (Join-Path $direct 'GpuPerformance.cs'), (Join-Path $direct 'GpuAdapter.cs'))
$transfer = Join-Path $direct 'FileTransfer.cs'
$agentTransfer = Join-Path $direct 'AgentFileTransfer.cs'
$transferWindow = Join-Path $direct 'FileTransferWindow.cs'
$overwriteDialog = Join-Path $direct 'AgentOverwriteDialog.cs'
$controlCode = Join-Path $direct 'ControlCode.cs'
$discovery = Join-Path $direct 'LanDiscovery.cs'
$networkIdentity = Join-Path $direct 'TrustedNetwork.cs'
$deviceIdentity = Join-Path $direct 'DesktopDeviceIdentity.cs'
$desktopSources = $theme + @('/r:System.Numerics.dll', $connection, $protocol, $controlCode, $discovery, $networkIdentity, $transfer, $agentTransfer, $transferWindow,
    $overwriteDialog, (Join-Path $direct 'DesktopAttachment.cs'), (Join-Path $direct 'ClipboardWindow.cs'), (Join-Path $direct 'TerminalPairingDialog.cs'))
$projectShared = @((Join-Path $direct 'ProjectProtocol.cs'), (Join-Path $direct 'ProjectWindow.cs'))
$projectHost = @('/r:System.IO.Compression.dll', '/r:System.Net.Http.dll', (Join-Path $direct 'ProjectArchive.cs'),
    (Join-Path $direct 'TagentModel.cs'), (Join-Path $direct 'TagentHarness.cs'), (Join-Path $direct 'TagentWindow.cs'),
    (Join-Path $direct 'ProjectFiles.cs'), (Join-Path $direct 'ProjectSession.cs'),
    (Join-Path $direct 'ProjectServer.cs'), (Join-Path $direct 'ProjectSharing.cs'), (Join-Path $direct 'HostProjectWindow.cs'))
$projectClient = @((Join-Path $direct 'SessionInfo.cs'), (Join-Path $direct 'ProjectClient.cs'), (Join-Path $direct 'ControllerProjectWindow.cs'))
$viewerSources = $desktopPipe + $projectShared + $projectClient + @((Join-Path $direct 'DesktopAgentActions.cs'), (Join-Path $direct 'DesktopViewer.cs'), (Join-Path $direct 'DesktopReconnect.cs'), (Join-Path $direct 'ViewerSurface.cs'),
    (Join-Path $direct 'PerformanceWindow.cs'),
    (Join-Path $direct 'GlassLens.cs'), (Join-Path $direct 'GlassToolbar.cs'),
    (Join-Path $direct 'SshTerminal.cs'), (Join-Path $direct 'SshAgentSession.cs'),
    (Join-Path $direct 'AgentWorkspace.cs'), (Join-Path $direct 'TerminalLauncher.cs'), (Join-Path $direct 'DesktopJpegDecoder.cs'))
$hostSources = $packets + $projectShared + $projectHost + $hostPerformance + @('/r:System.ServiceProcess.dll', $deviceIdentity, (Join-Path $direct 'DesktopHost.cs'), (Join-Path $direct 'HostShare.cs'),
    (Join-Path $direct 'HostDesktop.cs'), (Join-Path $direct 'DesktopEdgeOverlay.cs'), (Join-Path $direct 'DesktopJpegBands.cs'),
    (Join-Path $direct 'HostTerminalSetup.cs'), (Join-Path $direct 'HostTerminalWindow.cs'),
    (Join-Path $direct 'SharedTerminalHost.cs'))
Invoke-Compiler ($common + $gui + @("/out:$client", (Join-Path $root 'controller\Controller.cs')) + $desktopSources + $viewerSources)
Invoke-Compiler ($common + $gui + @('/platform:x64', '/r:System.Security.dll', "/out:$hostExe", (Join-Path $root 'packaging\HostLauncher.cs')) + $desktopSources + $hostSources)
Invoke-Compiler ($common + @('/platform:x64', '/target:exe', "/out:$agentExe") + $agentSources)
Invoke-Compiler ($common + @('/target:exe', "/out:$testExe", $connection,
    (Join-Path $root 'controller\tests\ClientTests.cs')))
& $testExe
if ($LASTEXITCODE -ne 0) { throw 'Controller checks failed.' }
$protocolTests = Join-Path $testDir 'ProtocolTests.exe'
Invoke-Compiler ($common + @('/target:exe', '/main:ProtocolTests', '/r:System.Drawing.dll', "/out:$protocolTests", $protocol,
    (Join-Path $direct 'tests\ProtocolTests.cs')))
& $protocolTests
if ($LASTEXITCODE -ne 0) { throw 'Direct desktop protocol checks failed.' }
$edgeTests = Join-Path $testDir 'DesktopEdgeArtTests.exe'
Invoke-Compiler ($common + @('/target:exe', '/r:System.Drawing.dll', "/out:$edgeTests", $edgeArt,
    (Join-Path $direct 'tests\DesktopEdgeArtTests.cs')))
& $edgeTests
if ($LASTEXITCODE -ne 0) { throw 'Desktop edge rendering checks failed.' }
$fileTests = Join-Path $testDir 'FileTransferTests.exe'
Invoke-Compiler ($common + @('/target:exe', '/main:FileTransferTests', '/r:System.Drawing.dll',
    "/out:$fileTests", $protocol, $transfer, $agentTransfer, (Join-Path $direct 'tests\ProtocolTests.cs'),
    (Join-Path $direct 'tests\FileTransferTests.cs')))
& $fileTests
if ($LASTEXITCODE -ne 0) { throw 'File transfer checks failed.' }
$codeTests = Join-Path $testDir 'ControlCodeTests.exe'
Invoke-Compiler ($common + @('/target:exe', '/main:ControlCodeTests', '/r:System.Numerics.dll', '/r:System.Drawing.dll',
    "/out:$codeTests", $protocol, $controlCode, (Join-Path $direct 'tests\ProtocolTests.cs'), (Join-Path $direct 'tests\ControlCodeTests.cs')))
& $codeTests
if ($LASTEXITCODE -ne 0) { throw 'Control code authentication checks failed.' }
$identityTests = Join-Path $testDir 'DeviceIdentityTests.exe'
Invoke-Compiler ($common + @('/target:exe', '/main:DeviceIdentityTests', '/define:THIXIS_CHECKS',
    '/r:System.Drawing.dll', '/r:System.Numerics.dll', "/out:$identityTests", $protocol, $controlCode, $deviceIdentity,
    (Join-Path $direct 'tests\ProtocolTests.cs'), (Join-Path $direct 'tests\DeviceIdentityTests.cs')))
& $identityTests
if ($LASTEXITCODE -ne 0) { throw 'Desktop device identity checks failed.' }
$networkTests = Join-Path $testDir 'TrustedNetworkTests.exe'
Invoke-Compiler ($common + @('/target:exe', "/out:$networkTests", $connection, $networkIdentity,
    (Join-Path $direct 'tests\TrustedNetworkTests.cs')))
& $networkTests
if ($LASTEXITCODE -ne 0) { throw 'Trusted network checks failed.' }
$discoveryTests = Join-Path $testDir 'DiscoveryTests.exe'
Invoke-Compiler ($common + @('/target:exe', '/main:DiscoveryTests', "/out:$discoveryTests", $connection, $discovery,
    (Join-Path $direct 'tests\DiscoveryTests.cs')))
& $discoveryTests
if ($LASTEXITCODE -ne 0) { throw 'LAN discovery checks failed.' }
$performanceTests = Join-Path $testDir 'HostPerformanceTests.exe'
Invoke-Compiler ($common + @('/platform:x64', '/target:exe', '/r:System.Drawing.dll', "/out:$performanceTests",
    $protocol, (Join-Path $direct 'tests\HostPerformanceTests.cs')) + $hostPerformance)
& $performanceTests
if ($LASTEXITCODE -ne 0) { throw 'Host performance checks failed.' }
$shareTests = Join-Path $testDir 'HostShareTests.exe'
Invoke-Compiler ($common + @('/target:exe', '/main:HostShareTests', '/define:THIXIS_CHECKS', '/r:System.Numerics.dll', '/r:System.Drawing.dll',
    "/out:$shareTests", $deviceIdentity, $protocol, $controlCode, $transfer, $agentTransfer, (Join-Path $direct 'HostShare.cs'), (Join-Path $direct 'tests\HostShareTests.cs')) + $hostPerformance)
& $shareTests --tcp
if ($LASTEXITCODE -ne 0) { throw 'Host share checks failed.' }
$terminalTests = Join-Path $testDir 'SharedTerminalHostTests.exe'
Invoke-Compiler ($common + @('/target:exe', '/main:SharedTerminalHostTests', "/out:$terminalTests",
    (Join-Path $direct 'SharedTerminalHost.cs'), (Join-Path $direct 'tests\SharedTerminalHostTests.cs')))
& $terminalTests
if ($LASTEXITCODE -ne 0) { throw 'Shared terminal listener checks failed.' }
$viewerTests = Join-Path $testDir 'ViewerTests.exe'
Invoke-Compiler ($common + @('/target:exe', '/main:ViewerTests', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll',
    '/r:System.Numerics.dll', "/out:$viewerTests", $connection, $protocol, $controlCode, $discovery, $networkIdentity, $transfer, $agentTransfer, $transferWindow,
    $overwriteDialog, (Join-Path $direct 'DesktopAttachment.cs'), (Join-Path $direct 'ClipboardWindow.cs'),
    (Join-Path $direct 'TerminalPairingDialog.cs'), (Join-Path $direct 'tests\ViewerTests.cs')) + $theme + $viewerSources)
& $viewerTests
if ($LASTEXITCODE -ne 0) { throw 'Direct desktop viewer checks failed.' }
$desktopMcpTests = Join-Path $testDir 'DesktopMcpTests.exe'
$mcpClient = Join-Path $direct 'tests\McpTestClient.cs'
$mcpAgent = Join-Path $testDir 'McpTestAgent.exe'
$mcpChecks = $common + @('/platform:x64', '/target:exe', '/define:THIXIS_CHECKS')
$reconnectTests = Join-Path $testDir 'DesktopReconnectTests.exe'
Invoke-Compiler ($mcpChecks + @('/main:DesktopReconnectTests', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll',
    "/out:$reconnectTests", $deviceIdentity, (Join-Path $direct 'tests\DesktopReconnectTests.cs')) + $desktopSources + $viewerSources)
& $reconnectTests
if ($LASTEXITCODE -ne 0) { throw 'Desktop reconnect checks failed.' }
Invoke-Compiler ($mcpChecks + @("/out:$mcpAgent") + $agentSources)
Invoke-Compiler ($mcpChecks + @('/main:DesktopMcpTests',
    '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll', "/out:$desktopMcpTests",
    $mcpClient, (Join-Path $direct 'tests\ProtocolTests.cs'), (Join-Path $direct 'tests\DesktopMcpTests.cs')) + $desktopSources + $viewerSources)
& $desktopMcpTests $mcpAgent
if ($LASTEXITCODE -ne 0) { throw 'Paired desktop MCP checks failed.' }
$projectTests = Join-Path $testDir 'ProjectTests.exe'
Invoke-Compiler ($mcpChecks + @('/main:ProjectTests',
    '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll', '/r:System.Numerics.dll', "/out:$projectTests",
    $protocol, $controlCode, $deviceIdentity, $transfer, $agentTransfer, $mcpClient, (Join-Path $direct 'HostShare.cs'),
    (Join-Path $direct 'tests\HostShareTests.cs'), (Join-Path $direct 'tests\ProtocolTests.cs'),
    (Join-Path $direct 'tests\TagentModelTests.cs'), (Join-Path $direct 'tests\TagentTests.cs'),
    (Join-Path $direct 'tests\TagentWindowTests.cs'),
    (Join-Path $direct 'tests\ProjectTests.cs')) +
    $theme + $desktopPipe + $projectShared + $projectClient + $projectHost + $hostPerformance)
& $projectTests $mcpAgent
if ($LASTEXITCODE -ne 0) { throw 'Project sandbox checks failed.' }
$qualityTests = Join-Path $testDir 'CaptureQualityTests.exe'
Invoke-Compiler ($common + @('/platform:x64', '/target:exe', '/main:CaptureQualityTests', '/r:System.Drawing.dll',
    '/r:System.Windows.Forms.dll', "/out:$qualityTests", $protocol, (Join-Path $direct 'HostDesktop.cs'),
    (Join-Path $direct 'DesktopJpegBands.cs'), (Join-Path $direct 'DesktopJpegDecoder.cs'),
    (Join-Path $direct 'tests\OffscreenPage.cs'),
    (Join-Path $direct 'tests\CaptureQualityTests.cs')))
& $qualityTests
if ($LASTEXITCODE -ne 0) { throw 'Desktop capture quality checks failed.' }
$windowTests = Join-Path $testDir 'FileWindowTests.exe'
Invoke-Compiler ($common + @('/platform:x64', '/target:exe', '/main:FileWindowTests', '/define:THIXIS_CHECKS', '/r:System.Security.dll',
    '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll', "/out:$windowTests",
    (Join-Path $direct 'tests\ProtocolTests.cs'), (Join-Path $direct 'tests\FileWindowTests.cs')) + $desktopSources + $hostSources)
if ($TestFileWindow) {
    & $windowTests
} else {
    & $windowTests --navigation
}
if ($LASTEXITCODE -ne 0) { throw 'File window checks failed.' }
$agentTests = Join-Path $testDir 'AgentTests.exe'
Invoke-Compiler ($common + @('/platform:x64', '/target:exe', '/main:AgentTests', "/out:$agentTests",
    (Join-Path $root 'controller\tests\AgentTests.cs')) + $agentSources)
& $agentTests
if ($LASTEXITCODE -ne 0) { throw 'Agent bridge checks failed.' }
& (Join-Path $root 'host-windows\tests\Network.Tests.ps1')
& (Join-Path $root 'host-windows\tests\Accounts.Tests.ps1')
& (Join-Path $root 'host-windows\tests\Terminal.Tests.ps1')
& (Join-Path $root 'security\tests\Policy.Tests.ps1')
& (Join-Path $root 'terminal\build.ps1') -OutputDirectory $out -GoExecutable $GoExecutable

$deliveryFiles = @('README.md', 'CHANGELOG.md', 'GUIDE.md', 'LICENSE', 'security/ControllerFirewall.ps1',
    'assets/concepts/thixis.svg', 'assets/concepts/shared-desktop.svg', 'assets/concepts/shared-project.svg',
    'assets/concepts/agent-harness.svg', 'assets/concepts/tagent-collaboration.png',
    'assets/ui/controller-light.png', 'assets/ui/host-dark.png', 'assets/ui/tagent-active.png', 'assets/ui/tagent-gguf.png',
    'assets/ui/tagent-online.png',
    'agent/server.py', 'agent/workspace.py', 'agent/README.md', 'agent/CONNECT.md', 'agent/TERMINAL.md',
    'agent/HOST-CODEX.md', 'third-party/libjpeg-turbo/UPSTREAM.md',
    'third-party/libjpeg-turbo/LICENSE.md', 'third-party/libjpeg-turbo/README.ijg')
foreach ($folder in @('host-windows', 'host-linux')) {
    $files = @(Get-ChildItem -LiteralPath (Join-Path $root $folder) -File |
        Where-Object { $_.Extension -in @('.md','.ps1','.psm1','.py','.sh','.nft','.ini') })
    foreach ($file in $files) { $deliveryFiles += "$folder/$($file.Name)" }
}
foreach ($path in $deliveryFiles) {
    $target = Join-Path $out $path
    New-Item -ItemType Directory -Path (Split-Path $target) -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $root $path) -Destination $target -Force
}

# Make the archive from this build's explicit file list, excluding earlier build output.
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = Join-Path $out 'Thixis.zip'
$tempZip = Join-Path $out ([Guid]::NewGuid().ToString('N') + '.zip')
$zip = [IO.Compression.ZipFile]::Open($tempZip, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($path in @('Controller.exe','Host.exe','LanDesktopAgent.exe','LanTerminal.exe','turbojpeg.dll',
        'LanTerminal-macOS.zip','LanTerminal-LICENSES.txt') + $deliveryFiles) {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $zip, (Join-Path $out $path), "Thixis/$path") | Out-Null
    }
} finally { $zip.Dispose() }
if (Test-Path -LiteralPath $archive) {
    [IO.File]::Replace($tempZip, $archive, [NullString]::Value)
} else {
    [IO.File]::Move($tempZip, $archive)
}
Write-Output "Built $archive"
