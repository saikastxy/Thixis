#requires -Version 5.1
# Pure network and policy-plan tests. No registry, firewall or RDS changes.
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path $PSScriptRoot) 'Server.ps1')
$script:count = 0
function Check([bool]$Pass, [string]$Message) {
    if (!$Pass) { throw $Message }
    $script:count++
}
foreach ($item in @(
    @('10.128.7.89',8,'10.0.0.0/8'),
    @('172.31.255.254',12,'172.16.0.0/12'),
    @('192.168.255.254',16,'192.168.0.0/16'),
    @('192.168.20.101',30,'192.168.20.100/30')
)) {
    $result = Get-LanRange $item[0] $item[1]
    Check ($result.Cidr -eq $item[2]) "Subnet for $($item[0])"
}
foreach ($item in @(@('172.15.1.2',24),@('10.1.1.1',7),@('192.168.1.1',15),@('192.168.1.1',31),@('192.168.1.1',32),@('192.168.1.0',24),@('192.168.1.255',24))) {
    $denied = $false
    try { [void](Get-LanRange $item[0] $item[1]) } catch { $denied = $true }
    Check $denied "Unexpected subnet accepted: $item"
}
$a = ConvertTo-ScopeKey @('192.168.50.0/255.255.255.0')
$b = ConvertTo-ScopeKey @('192.168.50.0-192.168.50.255')
$c = ConvertTo-ScopeKey @('192.168.50.128/25','192.168.50.0/25')
Check ($a -eq $b -and $b -eq $c) 'CIDR, interval, dotted mask, and merged intervals must match'
Check ((ConvertTo-ScopeKey @('::/1','8000::/1')) -eq (ConvertTo-ScopeKey @('::/0'))) 'All IPv6 must be blocked'
$endpoint = [pscustomobject]@{ Address='192.168.50.10'; Range=(Get-LanRange '192.168.50.10' 24); Interface='Ethernet' }
$plan = @(Get-RulePlan $endpoint)
Check ($plan.Count -eq 10) 'Rule count'
foreach ($proto in 'TCP','UDP') {
    $outside = $plan | Where-Object Tag -eq "Outside-$proto"
    $other = $plan | Where-Object Tag -eq "OtherLocal-$proto"
    $v6 = $plan | Where-Object Tag -eq "IPv6-$proto"
    $public = $plan | Where-Object Tag -eq "Public-$proto"
    $allow = $plan | Where-Object Tag -eq "LAN-$proto"
    Check ($outside.Action -eq 'Block' -and ($outside.Remote -join ',') -eq '0.0.0.0-192.168.49.255,192.168.51.0-255.255.255.255') 'Block outside source subnet'
    Check ($other.Action -eq 'Block' -and ($other.Local -join ',') -eq '0.0.0.0-192.168.50.9,192.168.50.11-255.255.255.255') 'Block other host addresses'
    Check ($v6.Action -eq 'Block' -and (ConvertTo-ScopeKey $v6.Remote) -eq (ConvertTo-ScopeKey @('::/0'))) 'Block IPv6'
    Check ($public.Action -eq 'Block' -and $public.Profile -eq 'Public') 'Block public profile'
    Check ($allow.Action -eq 'Allow' -and $allow.Profile -eq 'Domain, Private' -and $allow.Local -eq $endpoint.Address -and $allow.Remote -eq $endpoint.Range.Cidr -and $allow.Iface -eq $endpoint.Interface) 'Allow chosen LAN'
}
"$script:count Windows host checks passed"
