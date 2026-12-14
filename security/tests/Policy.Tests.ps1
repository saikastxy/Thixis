#Requires -Version 5.1
# Run the actual status check against simulated effective policies.
$ErrorActionPreference = 'Stop'
$rule = [pscustomobject]@{
    Name='LanDesktop-Controller-LocalSubnet-Inbound-1'; Enabled='True';
    Action='Block'; Direction='Inbound'; Profile='Any'
}
$settings = [pscustomobject]@{
    Enabled='True'; AllowLocalFirewallRules='NotConfigured'; DisabledInterfaceAliases=@()
}
$scope = @('LocalSubnet')
$protocol = 'Any'
$hasBypass = $false
function Get-NetFirewallRule($PolicyStore) {
    $rule
    if ($hasBypass) { [pscustomobject]@{ Name='example'; Enabled='True'; Direction='Inbound'; Action='Allow' } }
}
function Get-NetFirewallProfile($PolicyStore) { $settings; $settings; $settings }
function Get-NetFirewallAddressFilter { process { [pscustomobject]@{ RemoteAddress=$scope } } }
function Get-NetFirewallPortFilter { process { [pscustomobject]@{ Protocol=$protocol; LocalPort='Any'; RemotePort='Any' } } }
function Get-NetFirewallSecurityFilter { process { [pscustomobject]@{ OverrideBlockRules=$hasBypass } } }

. (Join-Path (Split-Path $PSScriptRoot) 'ControllerFirewall.ps1') -Action Status 6>$null
function Check-Policy([bool]$Expected) {
    $actual = Test-RuleStatus 6>$null
    if ($Expected -ne $actual) { throw "Expected effective status $Expected, got $actual." }
}
Check-Policy $true
$scope = @('LocalSubnet4','LocalSubnet6')
Check-Policy $true
$scope = @('LocalSubnet4')
Check-Policy $false
$scope = @('LocalSubnet')
$settings.AllowLocalFirewallRules = 'False'
Check-Policy $false
$settings.AllowLocalFirewallRules = 'NotConfigured'
$settings.DisabledInterfaceAliases = @('Ethernet')
Check-Policy $false
$settings.DisabledInterfaceAliases = @()
$hasBypass = $true
Check-Policy $false
$hasBypass = $false
$protocol = 'TCP'
Check-Policy $false
'7 controller firewall checks passed'
