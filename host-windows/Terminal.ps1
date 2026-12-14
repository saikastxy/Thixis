#Requires -Version 5.1
[CmdletBinding()]
param(
    [ValidateSet('Enable','Remove','Disable','List')][string]$Action = 'Enable',
    [string]$LocalAddress,
    [string[]]$ControllerAddress,
    [switch]$PauseOnError
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Server.ps1')
$script:terminalGroup = 'LANDesktop SSH Terminal'
$script:daemon = Join-Path ([Environment]::SystemDirectory) 'OpenSSH\sshd.exe'

$script:ipv4Pattern = '[0-9]{1,3}(?:\.[0-9]{1,3}){3}'
$script:rulePattern = "^LANDesk-(?<generation>Terminal-(?<local>$script:ipv4Pattern)-(?<key>[a-f0-9]{64}|$script:ipv4Pattern))-(Outside|OtherLocal|IPv6|Public|LAN)-TCP$"

function Get-TerminalAddresses([string[]]$Addresses) {
    if (!$Addresses) { throw '请至少填写一个控制端 IPv4 地址。' }
    $numbers = foreach ($value in $Addresses) {
        foreach ($item in $value.Split(',')) {
            $ip = $item.Trim()
            if ($ip -notmatch "^$script:ipv4Pattern$") { throw "请输入完整的 IPv4 地址：$ip" }
            $number = ConvertTo-V4Number $ip
            if ((ConvertFrom-V4Number $number) -cne $ip) { throw "请输入标准点分十进制 IPv4 地址：$ip" }
            $number
        }
    }
    $numbers | Sort-Object -Unique | ForEach-Object { ConvertFrom-V4Number $_ }
}

function Get-TerminalScope($Endpoint, [string[]]$Controller) {
    $ips = @(Get-TerminalAddresses $Controller)
    [uint64]$first = 0
    $outside = foreach ($ip in $ips) {
        $number = ConvertTo-V4Number $ip
        if ($ip -eq $Endpoint.Address -or $number -le $Endpoint.Range.First -or $number -ge $Endpoint.Range.Last) {
            throw "控制端 $ip 必须位于被控端所在的直连私有子网，且与被控端地址不同。"
        }
        if ($first -lt $number) {
            if ($first -eq ($number - 1)) { ConvertFrom-V4Number $first }
            else { "$(ConvertFrom-V4Number $first)-$(ConvertFrom-V4Number ($number - 1))" }
        }
        $first = $number + 1
    }
    [pscustomobject]@{ Address=$Endpoint.Address; Interface=$Endpoint.Interface; Range=$Endpoint.Range
        AllowedRemote=$ips; OutsideRemote=@($outside) + "$(ConvertFrom-V4Number $first)-255.255.255.255" }
}

function Get-TerminalEndpoint([string]$Local, [string[]]$Controller) {
    $available = @(Get-LanEndpoint | Where-Object Address -eq $Local)
    if ($available.Count -ne 1) { throw '本机地址没有对应的活动专用或域局域网接口，请重新选择。' }
    $scope = Get-TerminalScope $available[0] $Controller
    $localIps = @(Get-NetIPAddress -AddressFamily IPv4 | ForEach-Object IPAddress)
    foreach ($ip in $scope.AllowedRemote) {
        $routes = @(Find-NetRoute -RemoteIPAddress $ip | Where-Object { $null -ne $_.NextHop })
        if ($routes.Count -ne 1 -or $routes[0].NextHop -ne '0.0.0.0' -or
            $routes[0].InterfaceAlias -ne $scope.Interface -or $ip -in $localIps) {
            throw "控制端 $ip 必须是所选接口上可直连的另一台电脑。"
        }
    }
    return $scope
}

function Get-TerminalRules {
    Get-NetFirewallRule -PolicyStore PersistentStore | Where-Object {
        $_.Group -eq $script:terminalGroup -and $_.Name -match $script:rulePattern
    }
}

function Get-TerminalGeneration([string]$Local, [string[]]$Addresses) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $hash = $sha.ComputeHash([Text.Encoding]::ASCII.GetBytes(($Addresses -join ','))) }
    finally { $sha.Dispose() }
    "Terminal-$Local-" + [BitConverter]::ToString($hash).Replace('-','').ToLowerInvariant()
}

function Get-TerminalDefinitions($Rules) {
    foreach ($group in @($Rules | Group-Object { $_.Name -replace '-(Outside|OtherLocal|IPv6|Public|LAN)-TCP$','' })) {
        $rule = $group.Group[0]
        if ($rule.Name -notmatch $script:rulePattern) { throw '无法识别现有 SSH 规则名称。' }
        $localIp = $Matches.local
        $key = $Matches.key
        $generation = $Matches.generation
        if ($key.Contains('.')) {
            $ips = @(Get-TerminalAddresses $key)
        } else {
            $ips = @(Get-TerminalAddresses $rule.Description)
            if ((Get-TerminalGeneration $localIp $ips) -ne $generation) {
                throw 'SSH 防火墙规则记录的控制端列表与规则名不符，请在被控端检查规则。'
            }
        }
        [pscustomobject]@{ Local=$localIp; Generation=$generation; Addresses=$ips; Rules=$group.Group }
    }
}

function Get-TerminalList([string]$Local) {
    $localIp = @(Get-TerminalAddresses $Local)
    if ($localIp.Count -ne 1) { throw '请指定一个被控端 IPv4 地址。' }
    $sets = @(Get-TerminalDefinitions @(Get-TerminalRules) | Where-Object Local -eq $Local)
    if (!$sets.Count) { return }
    if ($sets.Count -ne 1 -or $sets[0].Rules.Count -ne 5) {
        throw '上次更新尚未完成，请在被控端重新应用原操作后刷新控制端列表。'
    }
    $state = $sets[0]
    $permit = @($state.Rules | Where-Object Name -like '*-LAN-TCP')
    $iface = $permit | Get-NetFirewallInterfaceFilter
    # The NIC need not be online to inspect saved rules. Assert-Rules compares the
    # permit and all four deny filters in ActiveStore with the recorded peer set.
    $saved = [pscustomobject]@{ Address=$Local; Interface=[string]$iface.InterfaceAlias
        Range=[pscustomobject]@{ First=0; Last=[uint32]::MaxValue } }
    $scope = Get-TerminalScope $saved $state.Addresses
    Assert-Rules $scope $state.Generation 22 @('TCP') $script:daemon
    $state.Addresses
}

function Install-TerminalRules($Scope, [string]$Generation, $Existing) {
    foreach ($spec in Get-RulePlan $Scope @('TCP')) {
        $name = "LANDesk-$Generation-$($spec.Tag)"
        if (@($Existing | Where-Object Name -eq $name).Count) { continue }
        $params = @{
            Name=$name; DisplayName=$name; Description=($Scope.AllowedRemote -join ','); Group=$script:terminalGroup; PolicyStore='PersistentStore'
            Program=$script:daemon; Direction='Inbound'; Protocol='TCP'; LocalPort=22; Action=$spec.Action
            LocalAddress=$spec.Local; RemoteAddress=$spec.Remote; Profile=($spec.Profile -split ', '); Enabled='True'
        }
        if ($spec.Iface -ne 'Any') { $params.InterfaceAlias = $spec.Iface }
        New-NetFirewallRule @params | Out-Null
    }
    Assert-Rules $Scope $Generation 22 @('TCP') $script:daemon
}

function Get-TerminalService { Get-CimInstance Win32_Service -Filter "Name='sshd'" }

function Assert-StandardSshd($Service) {
    $path = [Environment]::ExpandEnvironmentVariables(([string]$Service.PathName).Trim('"'))
    if ($path -ne $script:daemon -or $Service.StartMode -ne 'Manual' -or
        $Service.StartName -notin 'LocalSystem','NT AUTHORITY\SYSTEM') {
        throw '检测到已有 SSH 服务策略或自定义安装。请由原管理员管理该服务，控制端可直接使用现有的 SSH 登录方式。'
    }
}

function Assert-DefaultSshConfig {
    $config = Join-Path $env:ProgramData 'ssh\sshd_config'
    if (Test-Path -LiteralPath $config) {
        $template = Join-Path (Split-Path $script:daemon) 'sshd_config_default'
        if (!(Test-Path -LiteralPath $template) -or
            (Get-FileHash -LiteralPath $config).Hash -ne (Get-FileHash -LiteralPath $template).Hash) {
            throw '已有自定义 sshd_config。请由维护此配置的管理员启用和检查 SSH 登录。'
        }
    }
}

function Install-TerminalService {
    $name = 'OpenSSH.Server~~~~0.0.1.0'
    $capability = Get-WindowsCapability -Online -Name $name
    if ($capability.State -ne 'NotPresent') {
        throw '系统未提供可直接安装的 OpenSSH Server 功能，或安装正在等待重启。请在 Windows 可选功能中检查后重试。'
    }
    $defaultRuleName = 'OpenSSH-Server-In-TCP'
    $existingDefault = @(Get-NetFirewallRule -PolicyStore PersistentStore | Where-Object Name -eq $defaultRuleName)
    Write-Host '正在安装 Windows 可选功能 OpenSSH Server…'
    try { $result = Add-WindowsCapability -Online -Name $name }
    finally {
        # A newly installed feature can create an unrestricted TCP 22 exception.
        # Disable only the package's new rule, keeping administrator-owned rules as found.
        if (!$existingDefault.Count) {
            Get-NetFirewallRule -PolicyStore PersistentStore | Where-Object Name -eq $defaultRuleName | Disable-NetFirewallRule | Out-Null
        }
    }
    if ($result.RestartNeeded) { throw 'Windows 请求重新启动。请在方便时重启，再按原地址重新启用。' }
}

function Get-TerminalFingerprint {
    $keyFile = Join-Path $env:ProgramData 'ssh\ssh_host_ed25519_key.pub'
    $key = ((Get-Content -LiteralPath $keyFile -Raw).Trim() -split '\s+')
    if ($key.Count -lt 2 -or $key[0] -ne 'ssh-ed25519') { throw '无法核对本机的 ED25519 SSH 主机公钥。' }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return 'SHA256:' + [Convert]::ToBase64String($sha.ComputeHash([Convert]::FromBase64String($key[1]))).TrimEnd('=') }
    finally { $sha.Dispose() }
}

function Update-Terminal([string]$Local, [string[]]$Controller, [bool]$Removing) {
    $requested = @(Get-TerminalAddresses $Controller)
    $previous = @(Get-TerminalRules)
    $sets = @(Get-TerminalDefinitions $previous)
    if (@($sets | Where-Object Local -ne $Local).Count) {
        throw '已有其他被控端接口的终端配置。更换本机接口前请先撤销旧配置。'
    }
    $members = @()
    if ($sets.Count) {
        # Overlapping generations can survive a crash. Until cleanup completes
        # their common members are the conservative baseline for the next edit.
        $members = @($sets[0].Addresses)
        foreach ($set in $sets) {
            $members = @($members | Where-Object { $_ -in $set.Addresses })
        }
    }
    if ($Removing) {
        if (!$sets.Count) { Write-Output '此电脑没有由本工具创建的终端配置。'; return }
        $members = @($members | Where-Object { $_ -notin $requested })
        if (!$members.Count) { Disable-Terminal; return }
    } else {
        $members = @($members) + $requested
    }
    $scope = Get-TerminalEndpoint $Local $members
    $generation = Get-TerminalGeneration $Local $scope.AllowedRemote
    $service = Get-TerminalService
    if ($service) {
        Assert-StandardSshd $service
        if ($service.State -ne 'Stopped' -and
            !($service.State -eq 'Running' -and @($previous | Where-Object Name -like '*-LAN-TCP').Count)) {
            throw '本机已有正在运行或切换状态的 SSH 服务。请使用其现有登录方式，并由原管理员核对防火墙范围。'
        }
    }
    Assert-DefaultSshConfig
    if ((!$service -or $service.State -eq 'Stopped') -and
        @(Get-NetTCPConnection -State Listen | Where-Object LocalPort -eq 22).Count) {
        throw 'TCP 22 已被其他监听器使用。请由其管理员核对现有配置。'
    }
    Assert-Firewall 22
    # Retain old denies while installing the new full set. Clients present in
    # both keep access throughout, even if a broader third-party allow exists.
    Install-TerminalRules $scope $generation $previous
    if (!$service -and !$Removing) {
        Install-TerminalService
        $service = Get-TerminalService
        if (!$service) { throw '安装结束后未找到 sshd 服务。请在 Windows 可选功能中检查安装状态。' }
        Assert-StandardSshd $service
    }
    Assert-DefaultSshConfig
    $current = Get-TerminalEndpoint $Local $members
    if ($current.Interface -ne $scope.Interface) { throw '所选网卡已变化，请停用旧配置后重新选择。' }
    Assert-Firewall 22
    Assert-Rules $scope $generation 22 @('TCP') $script:daemon
    $obsolete = @($previous | Where-Object { $_.Name -notlike "LANDesk-$generation-*" })
    if ($Removing -and (!$service -or $service.State -eq 'Stopped')) {
        if ($obsolete.Count) { $obsolete | Remove-NetFirewallRule }
        Write-Output ("已更新允许的控制端：" + ($scope.AllowedRemote -join '，') + '。SSH 服务尚未启动。')
        return
    }
    $starting = $service.State -ne 'Running'
    try {
        if ($starting) { Start-Service -Name sshd }
        for ($attempt = 0; $attempt -lt 12; $attempt++) {
            $running = Get-TerminalService
            $listeners = @(Get-NetTCPConnection -State Listen | Where-Object {
                $_.LocalPort -eq 22 -and $_.OwningProcess -eq $running.ProcessId -and $_.LocalAddress -in @('0.0.0.0', $Local)
            })
            if ($running.State -eq 'Running' -and $listeners.Count) {
                $fingerprint = Get-TerminalFingerprint
                if ($obsolete.Count) { $obsolete | Remove-NetFirewallRule }
                $sources = $scope.AllowedRemote -join '，'
                Write-Output "SSH 终端已就绪：$sources → ${Local}:22"
                Write-Output "ED25519 主机指纹：$fingerprint"
                Write-Output '使用分配给你的 SSH 登录账号。关闭桌面共享后，SSH 服务仍可用；在被控端停用终端可关闭监听。'
                return
            }
            Start-Sleep -Milliseconds 250
        }
        throw '尚未检测到 sshd 在所选地址监听 TCP 22。请检查 OpenSSH 服务日志。'
    } catch {
        if ($starting -and (Get-TerminalService).State -eq 'Running') { Stop-Service -Name sshd }
        throw
    }
}

function Enable-Terminal([string]$Local, [string[]]$Controller) {
    Update-Terminal $Local $Controller $false
}

function Remove-Terminal([string]$Local, [string[]]$Controller) {
    Update-Terminal $Local $Controller $true
}

function Disable-Terminal {
    $rules = @(Get-TerminalRules)
    if (!$rules.Count) { Write-Output '此电脑没有由本工具创建的终端配置。'; return }
    $service = Get-TerminalService
    if ($service -and $service.State -ne 'Stopped') {
        Assert-StandardSshd $service
        Assert-DefaultSshConfig
        if (!@($rules | Where-Object Name -like '*-LAN-TCP').Count) {
            throw '请由管理员先停止 sshd 服务，再清理未完成的本工具配置。'
        }
        Stop-Service -Name sshd
        if ((Get-TerminalService).State -ne 'Stopped') { throw 'sshd 仍在运行，已保留终端防火墙规则。' }
    }
    $rules | Remove-NetFirewallRule
    Write-Output '已移除本工具的 SSH 入站规则。已有 SSH 登录会话请在各自的终端中退出。'
}

if ($MyInvocation.InvocationName -eq '.') { return }
$mutex = $null
$ownsMutex = $false
try {
    if ($Action -eq 'List') {
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        Get-TerminalList $LocalAddress
        return
    }
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (![Environment]::Is64BitProcess -or !$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw '请在被控端本机以管理员身份运行 64 位 Windows PowerShell。'
    }
    $mutex = [Threading.Mutex]::new($false, 'Global\LANDesktop-SSH-Terminal-Configuration')
    try { $ownsMutex = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $ownsMutex = $true }
    if (!$ownsMutex) { throw '另一位管理员正在配置 SSH 终端，请稍候重试。' }
    switch ($Action) {
        'Enable' { Enable-Terminal $LocalAddress $ControllerAddress }
        'Remove' { Remove-Terminal $LocalAddress $ControllerAddress }
        'Disable' { Disable-Terminal }
    }
} catch {
    Write-Error -ErrorRecord $_ -ErrorAction Continue
    if ($PauseOnError) { [void](Read-Host '按 Enter 返回') }
    exit 1
} finally {
    if ($ownsMutex) { $mutex.ReleaseMutex() }
    if ($mutex) { $mutex.Dispose() }
}
