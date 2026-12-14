# Loaded by Host.ps1 in a local, elevated Windows PowerShell 5.1 session.
$script:Store = 'HKLM:\SOFTWARE\LANDesktop\SessionHost'
$script:TsKey = 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server'
$script:ListenerKey = Join-Path $script:TsKey 'WinStations\RDP-Tcp'
$script:PolicyKey = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services'
$script:FirewallGroup = 'LANDesktop Session Host'

function ConvertTo-V4Number([string]$Address) {
    $bytes = [Net.IPAddress]::Parse($Address).GetAddressBytes()
    if ($bytes.Length -ne 4) { throw '请选择 IPv4 地址。' }
    [Array]::Reverse($bytes)
    return [uint64][BitConverter]::ToUInt32($bytes, 0)
}

function ConvertFrom-V4Number([uint64]$Number) {
    $bytes = [BitConverter]::GetBytes([uint32]$Number)
    [Array]::Reverse($bytes)
    return ([Net.IPAddress]::new($bytes)).ToString()
}

function Get-LanRange([string]$Address, [int]$Prefix) {
    if ($Prefix -lt 1 -or $Prefix -gt 30) { throw '不支持此 IPv4 前缀长度。' }
    $number = ConvertTo-V4Number $Address
    $size = [uint64][Math]::Pow(2, 32 - $Prefix)
    $first = [uint64]([Math]::Floor($number / $size) * $size)
    $last = $first + $size - 1
    if ($number -eq $first -or $number -eq $last) { throw '请选择可分配给主机的接口地址。' }
    if (!(($first -ge 167772160 -and $last -le 184549375) -or
          ($first -ge 2886729728 -and $last -le 2887778303) -or
          ($first -ge 3232235520 -and $last -le 3232301055))) {
        throw '请选择整个网段均属于 RFC 1918 私有地址的接口。'
    }
    [pscustomobject]@{ First = $first; Last = $last; Cidr = "$(ConvertFrom-V4Number $first)/$Prefix" }
}

function Get-LanEndpoint {
    foreach ($profile in @(Get-NetConnectionProfile -ErrorAction Stop)) {
        if ([string]$profile.NetworkCategory -notin 'Private','DomainAuthenticated') { continue }
        $adapter = Get-NetAdapter -InterfaceIndex $profile.InterfaceIndex -ErrorAction SilentlyContinue
        if (!$adapter -or $adapter.Status -ne 'Up' -or [int]$adapter.InterfaceType -notin 6,26,62,69,71,117) { continue }
        foreach ($ip in @(Get-NetIPAddress -InterfaceIndex $profile.InterfaceIndex -AddressFamily IPv4 -AddressState Preferred -ErrorAction SilentlyContinue)) {
            try { $range = Get-LanRange $ip.IPAddress $ip.PrefixLength } catch { continue }
            [pscustomobject]@{
                Address = $ip.IPAddress
                Prefix = [int]$ip.PrefixLength
                Interface = $profile.InterfaceAlias
                Range = $range
                Label = "$($profile.InterfaceAlias)   $($ip.IPAddress)   ·   $($range.Cidr)"
            }
        }
    }
}

function Get-HostRequirementError {
    $os = Get-CimInstance Win32_OperatingSystem
    if ([int]$os.ProductType -eq 1) {
        return '此电脑使用 Windows 客户端系统。要让多人同时使用独立桌面，请在 Windows Server 上部署远程桌面会话主机，或使用项目提供的 Linux 虚拟机方案。'
    }
    if ([int]$os.ProductType -eq 2) { return '请在成员服务器或独立服务器上运行。域控制器无法创建本地桌面账户。' }
    if ([version]$os.Version -lt [version]'10.0.14393') { return '请使用 Windows Server 2016 或更新版本。' }
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { return '请在被控端本机以管理员身份打开此程序。' }
    if (![Environment]::Is64BitProcess) { return '请通过 64 位 Windows PowerShell 启动被控端。' }
    if (!(Get-WindowsFeature -Name RDS-RD-Server).Installed) {
        return '本机尚未安装“远程桌面会话主机”。请用服务器管理器部署 RD Session Host，并按实际许可配置授权服务器。'
    }
    return $null
}

function Assert-Firewall([int]$ProtectedPort = 3389) {
    if ((Get-Service MpsSvc).Status -ne 'Running') { throw 'Windows Defender 防火墙服务必须正在运行。' }
    $profiles = @(Get-NetFirewallProfile -PolicyStore ActiveStore)
    if ($profiles.Count -lt 3 -or @($profiles | Where-Object { [string]$_.Enabled -ne 'True' }).Count) {
        throw '请在所有网络配置文件上启用 Windows Defender 防火墙。'
    }
    foreach ($profile in $profiles) {
        if ([string]$profile.AllowLocalFirewallRules -eq 'False' -or [string]$profile.AllowInboundRules -eq 'False') {
            throw '网络策略禁止合并本地防火墙规则或忽略入站允许规则，请由管理员调整策略。'
        }
        if (@($profile.DisabledInterfaceAliases | Where-Object { $_ -and $_ -ne 'NotConfigured' }).Count) {
            throw '存在被防火墙排除的网络接口，请由管理员先检查接口保护范围。'
        }
    }
    # An authenticated IPsec allow-bypass rule can override explicit block rules.
    $allows = @(Get-NetFirewallRule -PolicyStore ActiveStore -ErrorAction Stop | Where-Object {
        [string]$_.Direction -eq 'Inbound' -and [string]$_.Enabled -eq 'True' -and [string]$_.Action -eq 'Allow'
    })
    if ($allows.Count) {
        $bypasses = @($allows | Get-NetFirewallSecurityFilter -ErrorAction Stop | Where-Object { [string]$_.OverrideBlockRules -eq 'True' })
        foreach ($bypass in $bypasses) {
            $port = $bypass | Get-NetFirewallRule -ErrorAction Stop | Get-NetFirewallPortFilter -ErrorAction Stop
            if (!$port) { throw '无法核对 IPsec 越过阻止规则的端口范围。' }
            if ([string]$port.Protocol -notin 'TCP','UDP','Any','6','17','256') { continue }
            foreach ($token in $port.LocalPort) {
                if ($token -match '^(\d+)(?:-(\d+))?$') {
                    $first = [int]$Matches[1]
                    $last = if ($Matches[2]) { [int]$Matches[2] } else { $first }
                    if ($first -gt $ProtectedPort -or $last -lt $ProtectedPort) { continue }
                }
                throw "存在可能越过 $ProtectedPort 阻止规则的 IPsec 入站策略。请由管理员核对并移除此冲突后再启用。"
            }
        }
    }
}

function Get-RulePlan($Endpoint, [string[]]$Protocols = @('TCP','UDP')) {
    $range = $Endpoint.Range
    $number = ConvertTo-V4Number $Endpoint.Address
    if ($Endpoint.AllowedRemote) {
        $outsideLan = $Endpoint.OutsideRemote
        $insideLan = $Endpoint.AllowedRemote
    } else {
        $outsideLan = @("0.0.0.0-$(ConvertFrom-V4Number ($range.First - 1))", "$(ConvertFrom-V4Number ($range.Last + 1))-255.255.255.255")
        $insideLan = @($range.Cidr)
    }
    $otherLocal = @("0.0.0.0-$(ConvertFrom-V4Number ($number - 1))", "$(ConvertFrom-V4Number ($number + 1))-255.255.255.255")
    foreach ($proto in $Protocols) {
        # Separate IPv6 and IPv4 filters so the families never get combined by WFP.
        [pscustomobject]@{ Tag="Outside-$proto"; Proto=$proto; Action='Block'; Local=@('Any'); Remote=$outsideLan; Iface='Any'; Profile='Any' }
        [pscustomobject]@{ Tag="OtherLocal-$proto"; Proto=$proto; Action='Block'; Local=$otherLocal; Remote=@('Any'); Iface='Any'; Profile='Any' }
        [pscustomobject]@{ Tag="IPv6-$proto"; Proto=$proto; Action='Block'; Local=@('Any'); Remote=@('::/1','8000::/1'); Iface='Any'; Profile='Any' }
        [pscustomobject]@{ Tag="Public-$proto"; Proto=$proto; Action='Block'; Local=@('Any'); Remote=@('Any'); Iface='Any'; Profile='Public' }
        [pscustomobject]@{ Tag="LAN-$proto"; Proto=$proto; Action='Allow'; Local=@($Endpoint.Address); Remote=$insideLan; Iface=$Endpoint.Interface; Profile='Domain, Private' }
    }
}

# Windows can display CIDR as an interval or a subnet mask. Compare address sets
# numerically so that all representations of our exact firewall scope are accepted.
function ConvertTo-ScopeKey([string[]]$Entries) {
    if (!$Entries) { throw '防火墙地址范围为空。' }
    $intervals = foreach ($entry in $Entries) {
        if ($entry -eq 'Any') { return 'Any' }
        $parts = $entry -split '[-/]',2
        $startIp = [Net.IPAddress]::Parse($parts[0])
        $endIp = $startIp
        $low = $startIp.GetAddressBytes()
        $high = $low.Clone()
        if ($entry.Contains('-')) {
            $endIp = [Net.IPAddress]::Parse($parts[1])
            $high = $endIp.GetAddressBytes()
        } elseif ($entry.Contains('/')) {
            if ($parts[1].Contains('.')) {
                $mask = [Net.IPAddress]::Parse($parts[1]).GetAddressBytes()
                $bits = ($mask | ForEach-Object { [Convert]::ToString($_,2).PadLeft(8,'0') }) -join ''
                if ($bits -notmatch '^1*0*$') { throw '防火墙子网掩码无效。' }
                $prefix = $bits.TrimEnd('0').Length
            } else { $prefix = [int]$parts[1] }
            for ($i = 0; $i -lt $low.Length; $i++) {
                $count = [Math]::Max(0,[Math]::Min(8,$prefix - $i * 8))
                $maskByte = (255 -shl (8 - $count)) -band 255
                $low[$i] = $low[$i] -band $maskByte
                $high[$i] = $high[$i] -bor (255 - $maskByte)
            }
        }
        # The leading zero keeps a hex BigInteger positive.
        $first = [bigint]::Parse('0' + [BitConverter]::ToString($low).Replace('-',''),[Globalization.NumberStyles]::HexNumber)
        $last = [bigint]::Parse('0' + [BitConverter]::ToString($high).Replace('-',''),[Globalization.NumberStyles]::HexNumber)
        [pscustomobject]@{ Bytes=$low.Length; First=$first; Last=$last }
    }
    $merged = @()
    foreach ($span in @($intervals | Sort-Object Bytes,First)) {
        if ($merged.Count -and $merged[-1].Bytes -eq $span.Bytes -and $span.First -le ($merged[-1].Last + 1)) {
            if ($span.Last -gt $merged[-1].Last) { $merged[-1].Last = $span.Last }
        } else { $merged += $span }
    }
    return (($merged | ForEach-Object { "$($_.Bytes)=$($_.First)-$($_.Last)" }) -join ',')
}

function Assert-Rules($Endpoint, [string]$Generation, [int]$LocalPort = 3389,
                      [string[]]$Protocols = @('TCP','UDP'), [string]$ExpectedProgram = 'Any') {
    $active = @(Get-NetFirewallRule -PolicyStore ActiveStore -Name "LANDesk-$Generation-*" -ErrorAction SilentlyContinue)
    foreach ($spec in Get-RulePlan $Endpoint $Protocols) {
        $hit = @($active | Where-Object Name -eq "LANDesk-$Generation-$($spec.Tag)")
        if ($hit.Count -ne 1) { throw "活动防火墙策略缺少规则 $($spec.Tag)。请检查域策略是否允许合并本地规则。" }
        $rule = $hit[0]
        $port = $rule | Get-NetFirewallPortFilter
        $address = $rule | Get-NetFirewallAddressFilter
        $iface = $rule | Get-NetFirewallInterfaceFilter
        $program = $rule | Get-NetFirewallApplicationFilter
        $service = $rule | Get-NetFirewallServiceFilter
        $link = $rule | Get-NetFirewallInterfaceTypeFilter
        if ([string]$rule.Enabled -ne 'True' -or [string]$rule.Action -ne $spec.Action -or
            [string]$rule.Direction -ne 'Inbound' -or [string]$rule.Profile -ne $spec.Profile -or
            [string]$port.Protocol -ne $spec.Proto -or [string]$port.LocalPort -ne [string]$LocalPort -or [string]$port.RemotePort -ne 'Any' -or
            [string]$iface.InterfaceAlias -ne $spec.Iface -or [Environment]::ExpandEnvironmentVariables([string]$program.Program) -ne $ExpectedProgram -or
            [string]$service.Service -ne 'Any' -or [string]$link.InterfaceType -ne 'Any' -or
            (ConvertTo-ScopeKey $address.LocalAddress) -ne (ConvertTo-ScopeKey $spec.Local) -or
            (ConvertTo-ScopeKey $address.RemoteAddress) -ne (ConvertTo-ScopeKey $spec.Remote)) {
            throw "规则 $($spec.Tag) 的实际范围与所选局域网不一致。"
        }
    }
}

function Get-Listener { Get-CimInstance -Namespace root/cimv2/terminalservices -ClassName Win32_TSGeneralSetting -Filter "TerminalName='RDP-tcp'" }

function Assert-NoPolicyConflict {
    $policy = Get-ItemProperty $script:PolicyKey -ErrorAction SilentlyContinue
    if (($null -ne $policy.fDenyTSConnections -and $policy.fDenyTSConnections -ne 0) -or
        ($null -ne $policy.UserAuthentication -and $policy.UserAuthentication -ne 1) -or
        ($null -ne $policy.fSingleSessionPerUser -and $policy.fSingleSessionPerUser -ne 1)) {
        throw '组策略与启用 RDP、要求网络级别身份验证或单用户单会话冲突，请由管理员先调整策略。'
    }
    if ((Get-ItemProperty $script:ListenerKey).PortNumber -ne 3389) { throw '本工具管理 TCP/UDP 3389。本机监听端口已自定义。' }
}

function Assert-RdpReady {
    Assert-NoPolicyConflict
    $ts = Get-ItemProperty $script:TsKey
    $listener = Get-Listener
    if ($ts.fDenyTSConnections -ne 0 -or $ts.fSingleSessionPerUser -ne 1 -or
        !$listener -or $listener.UserAuthenticationRequired -ne 1 -or
        (Get-Service TermService).Status -ne 'Running' -or
        !@(Get-NetTCPConnection -LocalPort 3389 -State Listen -ErrorAction SilentlyContinue).Count) {
        throw '远程桌面服务、TCP 3389 监听、NLA 或单用户单会话设置尚未就绪。'
    }
}

function Get-ManagedEndpoint {
    $saved = (Get-ItemProperty $script:Store -ErrorAction SilentlyContinue).Binding
    if (!$saved) { throw '尚未设置局域网入口。请选择接口并点击“应用并启用”。' }
    if ($saved -notmatch '^([0-9.]+)/(\d+),([0-9a-f]{32})$') { throw '被控端配置无效，请重新应用。' }
    $addr, $prefix, $generation = $Matches[1], [int]$Matches[2], $Matches[3]
    $candidate = @(Get-LanEndpoint | Where-Object { $_.Address -eq $addr -and $_.Prefix -eq $prefix })
    if ($candidate.Count -ne 1) { throw '保存的局域网入口已变化，请检查接口和地址后重新应用。' }
    Assert-Firewall
    Assert-Rules $candidate[0] $generation
    Assert-RdpReady
    return $candidate[0]
}

function Enable-LanHost($Endpoint) {
    if (!$Endpoint) { throw '请选择局域网接口。' }
    $available = @(Get-LanEndpoint | Where-Object { $_.Address -eq $Endpoint.Address -and $_.Prefix -eq $Endpoint.Prefix -and $_.Interface -eq $Endpoint.Interface })
    if ($available.Count -ne 1) { throw '接口状态已变化，请刷新后重试。' }
    $Endpoint = $available[0]
    Assert-NoPolicyConflict
    Assert-Firewall
    $generation = [Guid]::NewGuid().ToString('N')
    foreach ($spec in Get-RulePlan $Endpoint) {
        $name = "LANDesk-$generation-$($spec.Tag)"
        $params = @{
            Name=$name; DisplayName=$name; Group=$script:FirewallGroup; PolicyStore='PersistentStore'
            Direction='Inbound'; LocalPort=3389; Protocol=$spec.Proto; Action=$spec.Action
            LocalAddress=$spec.Local; RemoteAddress=$spec.Remote; Profile=($spec.Profile -split ', ')
            Enabled='True'; ErrorAction='Stop'
        }
        if ($spec.Iface -ne 'Any') { $params.InterfaceAlias = $spec.Iface }
        New-NetFirewallRule @params | Out-Null
    }
    # Verify effective rules before enabling the listener. Old guards remain
    # active until their complete replacement is installed (including on failure).
    Assert-Rules $Endpoint $generation
    $listener = Get-Listener
    if (!$listener) { throw '未找到 RDP-Tcp 监听器，请检查会话主机角色。' }
    if ($listener.UserAuthenticationRequired -ne 1) {
        $nla = Invoke-CimMethod -InputObject $listener -MethodName SetUserAuthenticationRequired -Arguments @{UserAuthenticationRequired=[uint32]1}
        if ($nla.ReturnValue -ne 0) { throw "启用 NLA 失败，错误码 $($nla.ReturnValue)。" }
    }
    New-ItemProperty -Path $script:TsKey -Name fSingleSessionPerUser -Value 1 -PropertyType DWord -Force | Out-Null
    $ts = Get-CimInstance -Namespace root/cimv2/terminalservices -ClassName Win32_TerminalServiceSetting
    if ($ts.AllowTSConnections -ne 1) {
        $result = Invoke-CimMethod -InputObject $ts -MethodName SetAllowTSConnections -Arguments @{AllowTSConnections=[uint32]1; ModifyFirewallException=[uint32]0}
        if ($result.ReturnValue -ne 0) { throw "启用远程桌面失败，错误码 $($result.ReturnValue)。" }
    }
    Assert-RdpReady
    New-Item $script:Store -Force | Out-Null
    New-ItemProperty $script:Store -Name Binding -PropertyType String -Value "$($Endpoint.Address)/$($Endpoint.Prefix),$generation" -Force | Out-Null
    @(Get-NetFirewallRule -PolicyStore PersistentStore -Group $script:FirewallGroup) |
        Where-Object { $_.Name -match '^LANDesk-[0-9a-f]{32}-(Outside|OtherLocal|IPv6|Public|LAN)-(TCP|UDP)$' -and $_.Name -notlike "LANDesk-$generation-*" } |
        Remove-NetFirewallRule
}

function Test-DesktopRegistrationPassword([string]$Candidate) {
    if ([string]::IsNullOrEmpty($Candidate)) { return $false }
    $salt = [Convert]::FromBase64String('oaFCZK/tghOFrA88dKfsCg==')
    $expected = [Convert]::FromBase64String('bHPyatGULSb3Ff6+ZL8zVD5CPGFq1rcXP6/Q60mTUgo=')
    $kdf = [Security.Cryptography.Rfc2898DeriveBytes]::new($Candidate, $salt, 100000, [Security.Cryptography.HashAlgorithmName]::SHA256)
    try {
        $actual = $kdf.GetBytes($expected.Length)
        $difference = 0
        for ($i = 0; $i -lt $expected.Length; $i++) {
            $difference = $difference -bor ($actual[$i] -bxor $expected[$i])
        }
        return $difference -eq 0
    } finally { $kdf.Dispose() }
}

$script:DesktopAccountDescription = 'LANDesktop dedicated RDP session'

function Get-RegisteredDesktopAccount {
    Get-LocalUser -ErrorAction Stop | Where-Object Description -eq $script:DesktopAccountDescription | Sort-Object Name
}

function New-DesktopAccount([string]$Name, [Security.SecureString]$Password) {
    $endpoint = Get-ManagedEndpoint
    if ($Name -notmatch '^[A-Za-z0-9][A-Za-z0-9_-]{0,19}$') { throw '账户名需为 1 至 20 位字母、数字、下划线或连字符，首位需为字母或数字。' }
    if ($Password.Length -lt 12) { throw '请设置至少 12 个字符、符合服务器密码策略的密码。' }
    if (Get-LocalUser -Name $Name -ErrorAction SilentlyContinue) { throw '该账户已存在，请为新控制端使用不同的账户名。' }
    $group = Get-LocalGroup -SID 'S-1-5-32-555'
    $user = New-LocalUser -Name $Name -Password $Password -Description $script:DesktopAccountDescription -ErrorAction Stop
    try {
        Add-LocalGroupMember -Group $group -Member $user -ErrorAction Stop
    } catch {
        Remove-LocalUser -SID $user.SID -ErrorAction Stop
        throw
    }
    return "$env:COMPUTERNAME\$Name   ·   $($endpoint.Address):3389"
}

function Get-CertificateInfo {
    $hash = [string](Get-Listener).SSLCertificateSHA1Hash
    if (!$hash) { return '尚未读到监听器证书，请在服务器管理器中检查证书绑定。' }
    $hash = $hash.Replace(' ','').ToUpperInvariant()
    $text = "SHA-1   $hash"
    $cert = Get-Item -LiteralPath "Cert:\LocalMachine\My\$hash","Cert:\LocalMachine\Remote Desktop\$hash" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cert) {
        $digest = [Security.Cryptography.SHA256]::Create()
        try { $text += [Environment]::NewLine + 'SHA-256   ' + [BitConverter]::ToString($digest.ComputeHash($cert.RawData)).Replace('-','') }
        finally { $digest.Dispose() }
    }
    return $text
}
