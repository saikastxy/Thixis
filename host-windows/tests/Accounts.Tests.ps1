#requires -Version 5.1
# Verify the registration flow using an in-memory local account store.
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path $PSScriptRoot) 'Server.ps1')

function Check([bool]$Pass, [string]$Message) {
    if (!$Pass) { throw $Message }
}

$accounts = @{}
$members = @{}
$accounts['existing'] = [pscustomobject]@{ Name='existing'; Description='Unrelated account'; Enabled=$true; SID='1' }
$accounts['older'] = [pscustomobject]@{ Name='older'; Description='LANDesktop dedicated RDP session'; Enabled=$false; SID='2' }

function Get-ManagedEndpoint { [pscustomobject]@{ Address='192.168.1.20' } }
function Get-LocalUser($Name) {
    if ($Name) { return $accounts[$Name] }
    $accounts.Values
}
function Get-LocalGroup($SID) { return $SID }
function New-LocalUser($Name, $Password, $Description) {
    if ($Password -isnot [Security.SecureString]) { throw 'Expected a secure password' }
    $user = [pscustomobject]@{ Name=$Name; Description=$Description; Enabled=$true; SID=$Name }
    $accounts.Add($Name, $user)
    return $user
}
function Add-LocalGroupMember($Group, $Member) {
    if ($Group -ne 'S-1-5-32-555') { throw 'Unexpected group' }
    if ($Member.Name -eq 'fail') { throw 'Simulated group error' }
    $members.Add($Member.Name, $Group)
}
function Remove-LocalUser($SID) { $accounts.Remove($SID) }

Check (!(Test-DesktopRegistrationPassword '')) 'Empty administrator password accepted'
Check (!(Test-DesktopRegistrationPassword 'unrelated-password')) 'Incorrect administrator password accepted'
$password = ConvertTo-SecureString 'Example-only-18' -AsPlainText -Force
try {
    $login = New-DesktopAccount 'alice' $password
    Check ($login.Contains("$env:COMPUTERNAME\alice")) 'Unexpected account login'
    Check ($members['alice'] -eq 'S-1-5-32-555') 'RDP group missing'
    $registered = @(Get-RegisteredDesktopAccount)
    Check (($registered.Name -join ',') -ceq 'alice,older') 'Registration list includes unrelated accounts or omits earlier registrations'
    Check (!$registered[1].Enabled) 'Disabled state lost'
    foreach ($invalid in 'alice','existing','name with spaces','fail') {
        $denied = $false
        try { [void](New-DesktopAccount $invalid $password) } catch { $denied = $true }
        Check $denied "Registration should fail for $invalid"
    }
    Check (!$accounts.ContainsKey('fail')) 'Partial account left after group failure'
    Check ($accounts['existing'].Description -ceq 'Unrelated account') 'Unrelated account modified'
} finally { $password.Dispose() }

# Exercise cancellation via the actual menu handler without opening a GUI.
$ui = Join-Path (Split-Path $PSScriptRoot) 'Host.ps1'
$parseErrors = $null
$tree = [Management.Automation.Language.Parser]::ParseFile($ui, [ref]$null, [ref]$parseErrors)
Check (!$parseErrors) 'Could not parse the host UI'
$registryDialog = $tree.Find({
    param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Show-AccountDialog'
}, $true)
. ([scriptblock]::Create($registryDialog.Extent.Text))
function Confirm-RegistrationAccess { return $false }
function Get-RegisteredDesktopAccount { throw 'Account list opened without verification' }
function New-AccountWindow { throw 'Registration window opened without verification' }
Show-AccountDialog
'Windows account registration checks passed'
