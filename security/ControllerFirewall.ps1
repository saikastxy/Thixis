#Requires -Version 5.1
[CmdletBinding()]
param([ValidateSet('Status','Enable','Disable')][string]$Action = 'Status')

$ErrorActionPreference = 'Stop'
$ruleName = 'LanDesktop-Controller-LocalSubnet-Inbound-1'
$ruleTitle = 'Thixis · 阻止邻居主动连接此控制端'

function Get-OwnedRule([string]$Store) {
    # A missing rule is normal. Access errors from the policy store must still surface.
    Get-NetFirewallRule -PolicyStore $Store |
        Where-Object { $_.Name -eq $ruleName }
}

function Test-RuleStatus {
    $profiles = @(Get-NetFirewallProfile -PolicyStore ActiveStore)
    $unavailable = @($profiles | Where-Object {
        [string]$_.Enabled -ne 'True' -or [string]$_.AllowLocalFirewallRules -eq 'False' -or
        @($_.DisabledInterfaceAliases | Where-Object { $_ -and $_ -ne 'NotConfigured' }).Count -gt 0
    })
    $effective = @(Get-OwnedRule ActiveStore)
    if ($effective.Count -eq 0) {
        Write-Host '当前有效策略中没有这条控制端入站阻止规则。'
        return $false
    }
    $remote = @($effective | Get-NetFirewallAddressFilter |
        ForEach-Object { $_.RemoteAddress })
    $allEnabled = @($effective | Where-Object {
        $_.Enabled -eq 'True' -and $_.Direction -eq 'Inbound' -and
        $_.Action -eq 'Block' -and $_.Profile -eq 'Any'
    }).Count -eq 1
    $bothFamilies = $remote -contains 'LocalSubnet' -or
        ($remote -contains 'LocalSubnet4' -and $remote -contains 'LocalSubnet6')
    $port = $effective | Get-NetFirewallPortFilter
    if ($profiles.Count -lt 3 -or $unavailable.Count -gt 0 -or !$allEnabled -or !$bothFamilies -or
        !$port -or [string]$port.Protocol -notin 'Any','256' -or
        [string]$port.LocalPort -ne 'Any' -or [string]$port.RemotePort -ne 'Any') {
        Write-Host '规则或防火墙配置未完全生效。请核查 Windows Defender 防火墙及域策略。'
        return $false
    }
    $allowed = @(Get-NetFirewallRule -PolicyStore ActiveStore | Where-Object {
        $_.Enabled -eq 'True' -and $_.Direction -eq 'Inbound' -and $_.Action -eq 'Allow'
    })
    if ($allowed.Count -and @($allowed | Get-NetFirewallSecurityFilter |
        Where-Object { $_.OverrideBlockRules -eq 'True' }).Count) {
        Write-Host '发现可越过阻止规则的 IPsec 例外，请由管理员核查有效策略。'
        return $false
    }
    Write-Host '有效防火墙策略已加载本工具的局域网入站阻止规则。'
    return $true
}

try {
    if ($Action -ne 'Status') {
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        try {
            $principal = New-Object Security.Principal.WindowsPrincipal($identity)
            if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
                throw '请在此控制端电脑的管理员 PowerShell 中运行。'
            }
        } finally { $identity.Dispose() }
    }
    if ($Action -eq 'Disable') {
        $rule = @(Get-OwnedRule PersistentStore)
        if ($rule.Count -gt 0) {
            Remove-NetFirewallRule -PolicyStore PersistentStore -Name $ruleName
        }
        Write-Output '已移除此工具在本机持久策略中创建的规则。'
    } else {
        if ($Action -eq 'Enable' -and !(Get-OwnedRule PersistentStore)) {
            New-NetFirewallRule -Name $ruleName -DisplayName $ruleTitle -PolicyStore PersistentStore `
                -Enabled True -Profile Any -Direction Inbound -Action Block -RemoteAddress LocalSubnet `
                -Protocol Any | Out-Null
        }
        $effective = Test-RuleStatus
        if ($Action -eq 'Enable' -and !$effective) { exit 1 }
    }
} catch {
    Write-Error -ErrorRecord $_ -ErrorAction Continue
    exit 1
}
