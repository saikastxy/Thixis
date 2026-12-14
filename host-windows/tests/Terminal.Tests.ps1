#Requires -Version 5.1
# No live firewall, optional feature, network connection, or service is used here.
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path $PSScriptRoot) 'Terminal.ps1')
function Check([bool]$Condition, [string]$Message) { if (!$Condition) { throw $Message } }
function Reject([scriptblock]$Operation, [string]$Message) {
    $rejected = $false
    try { & $Operation | Out-Null } catch { $rejected = $true }
    Check $rejected $Message
}

# Exercise the actual effective-rule verification against these in-memory cmdlets.
# Filters return the same record with the subset of properties each verifier reads.
function Get-NetFirewallRule($PolicyStore, $Name) {
    $script:rules | Where-Object {
        (!$Name -or $_.Name -like $Name) -and !($PolicyStore -eq 'ActiveStore' -and $hidePermit -and $_.Action -eq 'Allow')
    }
}
function Get-NetFirewallPortFilter { process { $_ } }
function Get-NetFirewallAddressFilter { process { $_ } }
function Get-NetFirewallInterfaceFilter { process { $_ } }
function Get-NetFirewallApplicationFilter { process { $_ } }
function Get-NetFirewallServiceFilter { process { $_ } }
function Get-NetFirewallInterfaceTypeFilter { process { $_ } }
function New-NetFirewallRule($Name,$DisplayName,$Group,$Description,$PolicyStore,$Program,$Direction,$Protocol,$LocalPort,
        $Action,$LocalAddress,$RemoteAddress,$Profile,$Enabled,$InterfaceAlias='Any') {
    Check (!@($script:rules | Where-Object Name -eq $Name).Count) "Duplicate rule $Name"
    if ($failCreate -and $Action -eq 'Allow') { throw 'Simulated rule creation failure' }
    $script:rules += [pscustomobject]@{ Name=$Name; Group=$Group; Description=$Description; Program=$Program; Enabled=$Enabled
        Direction=$Direction; Protocol=$Protocol; LocalPort=$LocalPort; Action=$Action; LocalAddress=$LocalAddress
        RemoteAddress=$RemoteAddress; Profile=($Profile -join ', '); InterfaceAlias=$InterfaceAlias
        RemotePort='Any'; Service='Any'; InterfaceType='Any' }
    Check-Transition
}
function Remove-NetFirewallRule {
    process {
        $ruleName = $_.Name
        $script:rules = @($script:rules | Where-Object Name -ne $ruleName)
        Check-Transition
    }
}

$localIp = '192.168.42.142'
$a = '192.168.42.133'
$b = '192.168.42.134'
$c = '192.168.42.136'
$endpoint = [pscustomobject]@{ Address=$localIp; Interface='Ethernet'; Range=(Get-LanRange $localIp 24) }
$rules = @()
$trace = @()
$indirect = $null
$installedService = $null
$failFingerprint = $false
$failCreate = $false
$hidePermit = $false

function Get-LanEndpoint { $script:endpoint }
function Find-NetRoute($RemoteIPAddress) {
    $hop = if ($RemoteIPAddress -eq $indirect) { '192.168.42.1' } else { '0.0.0.0' }
    [pscustomobject]@{ NextHop=$hop; InterfaceAlias='Ethernet' }
}
function Get-NetIPAddress($AddressFamily) { [pscustomobject]@{ IPAddress=$localIp } }
function Get-TerminalService { $script:installedService }
function Assert-DefaultSshConfig {}
function Assert-Firewall($ProtectedPort) { Check ($ProtectedPort -eq 22) 'SSH port must be protected' }
function Install-TerminalService {
    $script:trace += 'install'
    $script:installedService = [pscustomobject]@{ State='Stopped'; StartMode='Manual'; StartName='LocalSystem'
        PathName=$script:daemon; ProcessId=123 }
}
function Start-Service($Name) {
    Check ($Name -eq 'sshd') 'Only start sshd'
    $script:trace += 'start'; $script:installedService.State='Running'
}
function Stop-Service($Name) {
    Check ($Name -eq 'sshd') 'Only stop sshd'
    $script:trace += 'stop'; $script:installedService.State='Stopped'
}
function Get-NetTCPConnection($State) {
    if ($script:installedService.State -eq 'Running') {
        [pscustomobject]@{ LocalPort=22; LocalAddress='0.0.0.0'; OwningProcess=123 }
    }
}
function Get-TerminalFingerprint { if ($script:failFingerprint) { throw 'Missing host key' }; 'SHA256:test' }

# A pre-existing broad Windows allow can coexist with our rules. Verify the block
# during each change, including between removal of individual old-generation rules.
$keep = @()
$deny = @()
function Includes-IP($Rule, [string]$Address) {
    $ranges = @($Rule.RemoteAddress)
    return (ConvertTo-ScopeKey ($ranges + $Address)) -eq (ConvertTo-ScopeKey $ranges)
}
function Check-Transition {
    if (!$script:keep.Count -and !$script:deny.Count) { return }
    $allows = @($script:rules | Where-Object Name -like '*-LAN-TCP')
    $blocks = @($script:rules | Where-Object Name -like '*-Outside-TCP')
    foreach ($ip in $script:keep) {
        Check (@($allows | Where-Object { Includes-IP $_ $ip }).Count -gt 0) "Lost permit for retained controller $ip"
        Check (!@($blocks | Where-Object { Includes-IP $_ $ip }).Count) "Blocked retained controller $ip"
    }
    foreach ($ip in $script:deny) {
        Check (@($blocks | Where-Object { Includes-IP $_ $ip }).Count -gt 0) "Unexpected access for $ip during update"
    }
}
function Check-Policy([string[]]$Permitted) {
    $allows = @($script:rules | Where-Object Name -like '*-LAN-TCP')
    $blocks = @($script:rules | Where-Object Name -like '*-Outside-TCP')
    Check ($allows.Count -eq 1 -and $blocks.Count -eq 1 -and $script:rules.Count -eq 5) 'One complete firewall rule set'
    $allow = $allows[0]; $block = $blocks[0]
    Check ($allow.Action -eq 'Allow' -and $allow.LocalAddress -eq $localIp -and $allow.InterfaceAlias -eq 'Ethernet' -and
        $allow.Profile -eq 'Domain, Private') 'Exact inbound scope'
    Check ($block.Action -eq 'Block' -and $block.Profile -eq 'Any') 'Outside sources blocked on all profiles'
    foreach ($rule in $script:rules) {
        Check ($rule.Program -eq $script:daemon -and $rule.Protocol -eq 'TCP' -and $rule.LocalPort -eq 22) 'SSH rules only'
    }
    Check ((ConvertTo-ScopeKey $allow.RemoteAddress) -eq (ConvertTo-ScopeKey $Permitted)) 'Exact permitted IPv4 set'
    $covered = @($block.RemoteAddress) + $Permitted
    Check ((ConvertTo-ScopeKey $covered) -eq (ConvertTo-ScopeKey '0.0.0.0/0')) 'Complement must block all other IPv4s'
    foreach ($ip in $Permitted) { Check (!(Includes-IP $block $ip)) "Permitted address $ip was blocked" }
    $listed = @(Get-TerminalList $localIp)
    Check (($listed -join ',') -eq ($Permitted -join ',')) 'UI list matches the effective permit set'
}

foreach ($invalid in @($localIp,'192.168.42.0','192.168.42.255','192.168.3.20','192.168.42.020','::1','invalid')) {
    Reject { Enable-Terminal $localIp @($a,$invalid) } "Accepted invalid controller $invalid"
}
$indirect = $b
Reject { Enable-Terminal $localIp @($a,$b) } 'Do not apply a batch containing an indirect route'
$indirect = $null
Check (!$rules.Count -and !$trace.Count) 'Validation precedes host mutations'
$hidePermit = $true
Reject { Enable-Terminal $localIp $a } 'Reject ineffective permit'
Check ($null -eq $installedService) 'No install/start before effective firewall rules'
$hidePermit = $false
$output = Enable-Terminal $localIp $a
Check (($output -join ' ') -like '*SHA256:test*') 'Report verification fingerprint'
Check (($trace -join '/') -eq 'install/start') 'Install and start missing service'
Check-Policy @($a)

$keep = @($a); $deny = @('192.168.42.132','192.168.42.135','192.168.42.137','10.0.0.1')
$trace = @()
$failCreate = $true
Reject { Enable-Terminal $localIp @($c,$b) } 'Interrupted permit expansion'
Check-Transition
$failCreate = $false
Enable-Terminal $localIp @($c,$b) | Out-Null
Check-Policy @($a,$b,$c)
# Native powershell.exe -File supplies the dialog's comma-separated addresses as one argument.
Enable-Terminal $localIp "$b, $a,$b" | Out-Null
Check-Policy @($a,$b,$c)
$keep = @($a,$c)
$failCreate = $true
Reject { Remove-Terminal $localIp $b } 'Interrupted single-controller revocation'
Reject { Get-TerminalList $localIp } 'Do not report partial generations as an applied list'
Check-Transition
$failCreate = $false
Remove-Terminal $localIp $b | Out-Null
Check-Policy @($a,$c)
Check (!$trace.Count) 'No SSH restart on add/revoke'

$keep = @($a)
Remove-Terminal $localIp $c | Out-Null
Check-Policy @($a)
$keep = @(); $deny = @()
Remove-Terminal $localIp $a | Out-Null
Check (!$rules.Count -and $installedService.State -eq 'Stopped') 'Last removal stops the managed service'

# Recreate the previous release's five rules, with no new-format metadata.
$legacy = [pscustomobject]@{ Address=$localIp; Interface='Ethernet'; Range=[pscustomobject]@{
    First=(ConvertTo-V4Number $a); Last=(ConvertTo-V4Number $a); Cidr=$a } }
foreach ($s in Get-RulePlan $legacy @('TCP')) {
    $legacyRule = @{
        Name="LANDesk-Terminal-$localIp-$a-$($s.Tag)"; Group=$script:terminalGroup; Program=$script:daemon
        Direction='Inbound'; Enabled='True'; Protocol='TCP'; LocalPort=22; Action=$s.Action
        LocalAddress=$s.Local; RemoteAddress=$s.Remote; Profile=($s.Profile -split ', '); InterfaceAlias=$s.Iface
    }
    New-NetFirewallRule @legacyRule
}
$installedService.State = 'Running'; $trace = @()
Check-Policy @($a)
$keep = @($a); $deny = @('192.168.42.132','192.168.42.135')
Enable-Terminal $localIp $b | Out-Null
Check-Policy @($a,$b)
Check (!$trace.Count) 'Legacy migration preserves the running listener'

$keep = @(); $deny = @()
$installedService.State = 'Stopped'
Remove-Terminal $localIp $b | Out-Null
Check-Policy @($a)
Check (!$trace.Count -and $installedService.State -eq 'Stopped') 'Revoking one source leaves a stopped service stopped'
$failFingerprint = $true
Reject { Enable-Terminal $localIp $a } 'Do not report success with an unverifiable host key'
Check ($installedService.State -eq 'Stopped') 'Failed verification restores stopped service'
$failFingerprint = $false
$installedService.State = 'Running'
Disable-Terminal | Out-Null
Check (!$rules.Count -and $installedService.State -eq 'Stopped') 'Disable stops managed listener'
$installedService.State = 'Running'; $trace = @()
Reject { Enable-Terminal $localIp $a } 'Reject independently running SSH'
Disable-Terminal | Out-Null
Check (!$trace.Count -and !$rules.Count -and $installedService.State -eq 'Running') 'Preserve independently managed SSH'
'Windows SSH multi-controller terminal checks passed'
