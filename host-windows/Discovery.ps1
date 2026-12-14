# Loaded by the local RDS management window after it verifies the managed endpoint.
$script:desktopResponder = $null
$script:discoveryBinding = $null
$script:discoveryRule = 'LANDesktop-Independent-Discovery'
$script:ownsDiscoveryRule = $false

function Stop-DesktopDiscovery {
    if ($script:desktopResponder) {
        $script:desktopResponder.Dispose()
        $script:desktopResponder = $null
    }
    $script:discoveryBinding = $null
    if ($script:ownsDiscoveryRule) {
        Remove-NetFirewallRule -Name $script:discoveryRule -PolicyStore PersistentStore -ErrorAction SilentlyContinue
        $script:ownsDiscoveryRule = $false
    }
}

function Update-DesktopDiscovery($Endpoint) {
    $binding = "$($Endpoint.Interface) / $($Endpoint.Address) / $($Endpoint.Prefix)"
    $online = '    ·    设备发现已开启（请保持此窗口打开）'
    if ($script:desktopResponder -and $script:discoveryBinding -eq $binding) { return $online }
    Stop-DesktopDiscovery
    try {
        $root = Split-Path $PSScriptRoot
        $exe = Join-Path $root 'Host.exe'
        if (!(Test-Path -LiteralPath $exe)) { $exe = Join-Path $root 'dist\Host.exe' }
        [void][Reflection.Assembly]::LoadFrom($exe)
        $script:desktopResponder = [LanDesktop.Direct.IndependentDesktopDiscovery]::Listen($Endpoint.Address)
        # Replace any rule left by an interrupted management window. Scope it to
        # the process that owns the socket, the selected adapter and its IPv4 LAN.
        $old = Get-NetFirewallRule -Name $script:discoveryRule -PolicyStore PersistentStore -ErrorAction SilentlyContinue
        if ($old) {
            if ($old.Group -ne $script:FirewallGroup) { throw '设备发现防火墙规则名称已被占用。' }
            $old | Remove-NetFirewallRule -ErrorAction Stop
        }
        $rule = @{
            Name=$script:discoveryRule; DisplayName='局域网独立桌面设备发现'; Group=$script:FirewallGroup
            Direction='Inbound'; Action='Allow'; Profile=@('Domain','Private')
            InterfaceAlias=$Endpoint.Interface; RemoteAddress=$Endpoint.Range.Cidr
            Program=[Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
            Protocol='UDP'; LocalPort=45833; PolicyStore='PersistentStore'; ErrorAction='Stop'
        }
        New-NetFirewallRule @rule | Out-Null
        $script:ownsDiscoveryRule = $true
        $script:discoveryBinding = $binding
        return $online
    } catch {
        Stop-DesktopDiscovery
        return "    ·    自动发现未启用，可手动连接。$($_.Exception.GetBaseException().Message)"
    }
}
