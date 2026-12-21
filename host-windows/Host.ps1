#requires -Version 5.1
param([switch]$ThixisFrame)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[Windows.Forms.Application]::EnableVisualStyles()
if ($ThixisFrame) {
    $hostAssembly = [Reflection.Assembly]::LoadFrom((Join-Path (Split-Path $PSScriptRoot) 'Host.exe'))
    $hostFormType = $hostAssembly.GetType('LanDesktop.Direct.ThixisWindow', $true)
}

function New-ThixisHostWindow {
    if ($ThixisFrame) { return [Activator]::CreateInstance($hostFormType) }
    return [Windows.Forms.Form]::new()
}
. (Join-Path $PSScriptRoot 'Server.ps1')
. (Join-Path $PSScriptRoot 'Discovery.ps1')

function Show-Message([string]$Text, [string]$Icon='Information') {
    [void][Windows.Forms.MessageBox]::Show($Text, 'Thixis · 被控端', 'OK', $Icon)
}

try {
    $problem = Get-HostRequirementError
    if ($problem) { Show-Message $problem; return }
} catch { Show-Message $_.Exception.Message 'Error'; return }

function New-TextLabel([string]$Caption) {
    $label = [Windows.Forms.Label]::new()
    $label.Text = $Caption
    $label.AutoSize = $true
    $label.Margin = [Windows.Forms.Padding]::new(0,10,0,4)
    $label
}

function New-Action([string]$Caption) {
    $button = [Windows.Forms.Button]::new()
    $button.Text = $Caption
    $button.AutoSize = $true
    $button.Padding = [Windows.Forms.Padding]::new(7,2,7,2)
    $button.FlatStyle = 'Flat'
    $button.Cursor = [Windows.Forms.Cursors]::Hand
    $button.FlatAppearance.BorderColor = [Drawing.Color]::LightGray
    $button.BackColor = [Drawing.Color]::WhiteSmoke
    $button.ForeColor = $window.ForeColor
    if ($Caption -in @('应用并启用','进入注册表','添加账户')) {
        $button.FlatAppearance.BorderSize = 0
        $button.BackColor = [Drawing.Color]::FromArgb(0,126,122)
        $button.ForeColor = [Drawing.Color]::White
    }
    $button
}

function New-AccountWindow([string]$Caption) {
    $box = New-ThixisHostWindow
    $box.Text = "Thixis · $Caption"
    $box.BackColor = $window.BackColor
    $box.ForeColor = $window.ForeColor
    $box.Icon = $window.Icon
    $box.Font = $window.Font
    $box.StartPosition = 'CenterParent'
    $box.FormBorderStyle = 'FixedDialog'
    $box.MinimizeBox = $false
    $box.MaximizeBox = $false
    $box.AutoSize = $true
    $box.AutoSizeMode = 'GrowAndShrink'
    $fields = [Windows.Forms.FlowLayoutPanel]::new()
    $fields.Dock = 'Fill'
    $fields.Padding = [Windows.Forms.Padding]::new(18)
    $fields.FlowDirection = 'TopDown'
    $fields.WrapContents = $false
    $fields.AutoSize = $true
    $fields.AutoSizeMode = 'GrowAndShrink'
    $box.Controls.Add($fields)
    return $box
}

function Confirm-RegistrationAccess {
    $box = New-AccountWindow '共享账户注册 · 管理员验证'
    $fields = $box.Controls[0]
    $fields.Controls.Add((New-TextLabel '请输入账户注册管理员密码'))
    $adminField = [Windows.Forms.TextBox]::new()
    $adminField.Width = 340
    $adminField.MaxLength = 256
    $adminField.UseSystemPasswordChar = $true
    $fields.Controls.Add($adminField)
    $unlock = New-Action '进入注册表'
    $fields.Controls.Add($unlock)
    $feedback = New-TextLabel ''
    $feedback.ForeColor = [Drawing.Color]::Black
    $fields.Controls.Add($feedback)
    $box.AcceptButton = $unlock
    $unlock.Add_Click({
        $unlock.Enabled = $false
        try {
            if (Test-DesktopRegistrationPassword $adminField.Text) { $box.DialogResult = 'OK' }
            else { $feedback.Text = '管理员密码不正确，请重新输入。' }
        } catch { $feedback.Text = $_.Exception.Message }
        finally { $adminField.Clear(); $unlock.Enabled = $true; [void]$adminField.Focus() }
    })
    try { return ($box.ShowDialog($window) -eq 'OK') }
    finally { $adminField.Clear(); $box.Dispose() }
}

function Show-AccountDialog {
    if (!(Confirm-RegistrationAccess)) { return }
    $accounts = @(Get-RegisteredDesktopAccount)
    $box = New-AccountWindow '共享账户注册表'
    $fields = $box.Controls[0]
    $fields.Controls.Add((New-TextLabel '已注册的共享账户'))
    $accountList = [Windows.Forms.ListBox]::new()
    $accountList.Width = 360
    $accountList.Height = 86
    $accountList.Sorted = $true
    foreach ($account in $accounts) {
        $entry = if ($account.Enabled) { $account.Name } else { "$($account.Name)（已禁用）" }
        [void]$accountList.Items.Add($entry)
    }
    $fields.Controls.Add($accountList)
    $fields.Controls.Add((New-TextLabel '新账户名（每位使用者一个账户）'))
    $nameField = [Windows.Forms.TextBox]::new()
    $nameField.Width = 360
    $nameField.MaxLength = 20
    $fields.Controls.Add($nameField)
    $fields.Controls.Add((New-TextLabel '密码（至少 12 个字符）'))
    $passField = [Windows.Forms.TextBox]::new()
    $passField.Width = 360
    $passField.UseSystemPasswordChar = $true
    $fields.Controls.Add($passField)
    $fields.Controls.Add((New-TextLabel '确认密码'))
    $repeatField = [Windows.Forms.TextBox]::new()
    $repeatField.Width = 360
    $repeatField.UseSystemPasswordChar = $true
    $fields.Controls.Add($repeatField)
    $save = New-Action '添加账户'
    $fields.Controls.Add($save)
    $result = New-TextLabel ''
    $fields.Controls.Add($result)
    $box.AcceptButton = $save
    $save.Add_Click({
        $secret = $null
        try {
            if (![string]::Equals($passField.Text, $repeatField.Text, [StringComparison]::Ordinal)) { throw '两次输入的密码不一致。' }
            if (!$passField.Text) { throw '请输入密码。' }
            $save.Enabled = $false
            $secret = ConvertTo-SecureString -String $passField.Text -AsPlainText -Force
            $name = $nameField.Text.Trim()
            $login = New-DesktopAccount $name $secret
            [void]$accountList.Items.Add($name)
            $accountList.SelectedItem = $name
            $result.Text = "已添加。控制端登录名及地址：" + [Environment]::NewLine + $login
            $nameField.Clear()
            $passField.Clear()
            $repeatField.Clear()
            [void]$nameField.Focus()
        } catch { Show-Message $_.Exception.Message 'Error' }
        finally { if ($secret) { $secret.Dispose() }; $save.Enabled = $true }
    })
    try { [void]$box.ShowDialog($window) }
    finally { $passField.Clear(); $repeatField.Clear(); $box.Dispose() }
}

function Update-SessionList {
    # quser runs against this server only, using the operating system's language.
    # On Windows PowerShell, native stderr is an error record even for normal
    # "no users" output. Keep it inside this panel instead of interrupting setup.
    $ErrorActionPreference = 'Continue'
    $lines = @(& "$env:WINDIR\System32\quser.exe" 2>&1)
    $exitCode = $LASTEXITCODE
    $message = ($lines | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
    if ($exitCode -eq 0) { $sessions.Text = $message }
    elseif (!$message -or $message -match 'No User exists|没有.*用户|不存在.*用户|没有.*会话') { $sessions.Text = '暂无会话。' }
    else { $sessions.Text = "会话查询返回 $exitCode。" + [Environment]::NewLine + $message }
}

function Update-HostView {
    $current = $lanList.SelectedItem
    $lanList.Items.Clear()
    foreach ($nic in @(Get-LanEndpoint)) {
        [void]$lanList.Items.Add($nic)
        if ($current -and $nic.Address -eq $current.Address) { $lanList.SelectedItem = $nic }
    }
    if ($lanList.Items.Count -gt 0 -and $lanList.SelectedIndex -lt 0) { $lanList.SelectedIndex = 0 }
    $apply.Enabled = $lanList.SelectedIndex -ge 0
    try {
        $endpoint = Get-ManagedEndpoint
        $status.Text = "已就绪    $($endpoint.Address):3389    ·    $($endpoint.Range.Cidr)"
        $status.Text += (Update-DesktopDiscovery $endpoint)
        $status.ForeColor = [Drawing.Color]::DimGray
    } catch {
        Stop-DesktopDiscovery
        $status.Text = $_.Exception.Message
        $status.ForeColor = [Drawing.Color]::Black
    }
    $certText.Text = Get-CertificateInfo
    Update-SessionList
}

$lock = [Threading.Mutex]::new($false, 'Global\LANDesktop-SessionHost-Configuration')
$ownsLock = $false
try {
    try { $ownsLock = $lock.WaitOne(0) } catch [Threading.AbandonedMutexException] { $ownsLock = $true }
    if (!$ownsLock) { Show-Message '另一位管理员已打开被控端管理窗口。'; return }
    $window = New-ThixisHostWindow
    $window.Text = "Thixis · 被控端   |   $env:COMPUTERNAME"
    $window.BackColor = [Drawing.Color]::White
    $window.ForeColor = [Drawing.Color]::FromArgb(35,35,35)
    $launcher = Join-Path (Split-Path $PSScriptRoot) 'Host.exe'
    if (Test-Path -LiteralPath $launcher) { $window.Icon = [Drawing.Icon]::ExtractAssociatedIcon($launcher) }
    $window.StartPosition = 'CenterScreen'
    $window.Font = [Drawing.Font]::new('Microsoft YaHei UI', 10)
    $window.ClientSize = [Drawing.Size]::new(770,570)
    $window.MinimumSize = [Drawing.Size]::new(660,510)
    $panel = [Windows.Forms.TableLayoutPanel]::new()
    $panel.Dock = 'Fill'
    $panel.Padding = [Windows.Forms.Padding]::new(20,12,20,16)
    $panel.ColumnCount = 1
    $panel.ColumnStyles.Add([Windows.Forms.ColumnStyle]::new('Percent',100)) | Out-Null
    $panel.RowCount = 9
    for ($i = 0; $i -lt 8; $i++) { [void]$panel.RowStyles.Add([Windows.Forms.RowStyle]::new('AutoSize')) }
    [void]$panel.RowStyles.Add([Windows.Forms.RowStyle]::new('Percent',100))
    $window.Controls.Add($panel)
    $panel.Controls.Add((New-TextLabel '局域网入口'),0,0)
    $lanList = [Windows.Forms.ComboBox]::new()
    $lanList.DropDownStyle = 'DropDownList'
    $lanList.DisplayMember = 'Label'
    $lanList.Dock = 'Top'
    $panel.Controls.Add($lanList,0,1)
    $commands = [Windows.Forms.FlowLayoutPanel]::new()
    $commands.AutoSize = $true
    $commands.Dock = 'Top'
    $apply = New-Action '应用并启用'
    $create = New-Action '共享账户注册表'
    $refresh = New-Action '刷新状态'
    $commands.Controls.AddRange(@($apply,$create,$refresh))
    $panel.Controls.Add($commands,0,2)
    $status = New-TextLabel '正在读取本机配置…'
    $status.Dock = 'Fill'
    $panel.Controls.Add($status,0,3)
    $panel.Controls.Add((New-TextLabel 'RDP 监听器证书指纹'),0,4)
    $certText = [Windows.Forms.TextBox]::new()
    $certText.Multiline = $true
    $certText.ReadOnly = $true
    $certText.Dock = 'Top'
    $certText.Height = 64
    $panel.Controls.Add($certText,0,5)
    $panel.Controls.Add((New-TextLabel '本机会话'),0,6)
    $panel.Controls.Add((New-TextLabel '同一账户断线后可重连。不同账户使用各自的桌面和用户目录。'),0,7)
    $sessions = [Windows.Forms.TextBox]::new()
    $sessions.Multiline = $true
    $sessions.ReadOnly = $true
    $sessions.Dock = 'Fill'
    $sessions.WordWrap = $false
    $sessions.ScrollBars = 'Both'
    $sessions.Font = [Drawing.Font]::new('Consolas',10)
    $panel.Controls.Add($sessions,0,8)
    $apply.Add_Click({
        $selected = $lanList.SelectedItem
        if (!$selected) { return }
        $description = "将启用 RDP、网络级别身份验证和单用户单会话。防火墙将 3389 端口限制为 $($selected.Range.Cidr) → $($selected.Address)，并允许该局域网通过 UDP 45833 发现本机。其他入口上的远程连接可能中断。请从本机控制台执行。是否继续？"
        if ([Windows.Forms.MessageBox]::Show($window,$description,'应用局域网设置','YesNo','Question','Button2') -ne 'Yes') { return }
        try { $window.UseWaitCursor = $true; Stop-DesktopDiscovery; Enable-LanHost $selected }
        catch { Show-Message $_.Exception.Message 'Error' }
        finally { $window.UseWaitCursor = $false }
        try { Update-HostView } catch { Show-Message $_.Exception.Message 'Error' }
    })
    $create.Add_Click({ try { Show-AccountDialog; Update-HostView } catch { Show-Message $_.Exception.Message 'Error' } })
    $refresh.Add_Click({ try { Update-HostView } catch { Show-Message $_.Exception.Message 'Error' } })
    $window.Add_Shown({ try { Update-HostView } catch { Show-Message $_.Exception.Message 'Error' } })
    [void]$window.ShowDialog()
} finally {
    Stop-DesktopDiscovery
    if ($window) { $window.Dispose() }
    if ($ownsLock) { $lock.ReleaseMutex() }
    $lock.Dispose()
}
