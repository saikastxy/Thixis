# 让 agent 使用被控端的终端

具备本机命令行工具的 agent 可以从 Windows 控制端运行系统自带的 `ssh.exe`。命令以被控端授权的登录账号运行，标准输出、错误输出和退出码会返回给调用方。桌面控制码用于桌面共享，SSH 使用自己的主机密钥和登录凭据。

## 让每台控制电脑连接同一台被控端

1. 在被控端的 Host 中选定网络，打开**远程终端 → 配置 SSH 终端（系统服务 / agent）**，添加每台控制电脑的直连局域网 IPv4。安装缺失的 OpenSSH Server 需要本机管理员权限和 Windows 可选功能安装源。已有受管 SSH 服务的电脑可沿用管理员提供的账号、访问规则和主机指纹。
2. 每台控制电脑在新版 `Controller.exe` 主窗口选择设备或手动输入被控端 IP，点击**已有 SSH 服务**。填写分配给自己的被控端本地账号，例如 `desk01`。在系统 SSH 窗口首次连接时，将显示的 ED25519 SHA256 指纹与被控端显示或管理员提供的指纹逐字比对，确认一致后接受并完成登录。账号密码只在系统 SSH 的登录提示里输入。
3. 在远端运行 `hostname` 和 `whoami`，核对电脑与账号。需要 PowerShell 时可在 Windows 远端终端输入 `powershell -NoLogo`。用 `exit` 退出当前命令解释器。

## 为 agent 授权一把公钥

如果这个普通账号已经接受控制端用户的 SSH 公钥，并且 agent 运行在同一个 Windows 用户下，可以直接跳到下节。下面的例子使用被控端的**标准本地用户**。项目的工作区账号使用 `ForceCommand`，应为终端选择另一个允许普通 SSH 登录的账号。

1. 在每台控制电脑上，以实际运行该 agent 的用户打开 PowerShell，分别生成一把密钥，按提示设置口令。每台机器保管自己的私钥。已存在同名密钥时，使用分配给该被控端的已有密钥，或另选文件名。

   ```powershell
   $dir = Join-Path $env:USERPROFILE '.ssh'
   New-Item -ItemType Directory -Path $dir -Force | Out-Null
   $key = Join-Path $dir 'lan_terminal_ed25519'
   ssh-keygen -t ed25519 -f $key -C "lan-terminal-$env:COMPUTERNAME"
   ssh-keygen -lf "$key.pub"
   ```

2. 将该电脑的 `lan_terminal_ed25519.pub` 交给被控端管理员，例如通过桌面共享的**文件传输**，保存到该电脑对应的被控端标准用户的“下载”目录。以该用户打开普通 PowerShell，核对以下命令显示的指纹与控制端上一步的输出一致。

   ```powershell
   $pub = Join-Path $env:USERPROFILE 'Downloads\lan_terminal_ed25519.pub'
   ssh-keygen -lf $pub
   ```

3. 在同一个被控端 PowerShell 中将公钥加入该用户的授权文件。下面的命令保留已有条目。管理员组账号使用 Windows OpenSSH 的另一套公钥文件和权限，受管账号请交由其管理员按现行策略配置。[Windows OpenSSH 密钥管理](https://learn.microsoft.com/zh-cn/windows-server/administration/openssh/openssh_keymanagement)

   ```powershell
   $dir = Join-Path $env:USERPROFILE '.ssh'
   New-Item -ItemType Directory -Path $dir -Force | Out-Null
   $auth = Join-Path $dir 'authorized_keys'
   $line = [IO.File]::ReadAllText($pub).Trim()
   if ($line -notmatch '\Assh-ed25519 [A-Za-z0-9+/=]+(?: [^\r\n]*)?\z') { throw '请选择刚核对过的单行 ED25519 公钥。' }
   if (!(Test-Path -LiteralPath $auth) -or @(Get-Content -LiteralPath $auth) -cnotcontains $line) {
       [IO.File]::AppendAllText($auth, [Environment]::NewLine + $line + [Environment]::NewLine)
   }
   ```

4. 在控制端启动 Windows 的 OpenSSH Authentication Agent 服务。如果该服务已运行，直接执行下一步。服务被禁用时，控制端管理员可以在管理员 PowerShell 中运行以下两行。

   ```powershell
   Set-Service ssh-agent -StartupType Manual
   Start-Service ssh-agent
   ```

5. 回到控制端运行 agent 的普通 Windows 用户，在 PowerShell 中加载刚生成的密钥并输入口令。

   ```powershell
   ssh-add "$env:USERPROFILE\.ssh\lan_terminal_ed25519"
   ssh-add -l
   ```

## 验证 agent 能运行命令

每台电脑分别在**已有 SSH 服务**打开的对话框点**复制验证命令**，由本机 agent 执行。如果已完成密钥授权，每台电脑也可直接用系统 OpenSSH。以下例子在控制端 PowerShell 中运行，请替换两项示例值。第一次在这台电脑连接时先核对并接受被控端的主机指纹。

```powershell
$targetIp = '192.168.1.20'
$login = 'desk01'
$key = Join-Path $env:USERPROFILE '.ssh\lan_terminal_ed25519'
$options = @('-F','none','-p','22','-a','-x','-o','ClearAllForwardings=yes',
    '-o','HostKeyAlgorithms=ssh-ed25519','-o','IdentitiesOnly=yes','-i',$key,'-l',$login)
ssh.exe @options -o StrictHostKeyChecking=ask $targetIp hostname
```

核验后，agent 在同一控制端用户下执行以下命令。不同控制端应得到同一主机名，各自的账号应与分配相符。PowerShell 的 `$LASTEXITCODE` 提供上一条命令的退出码。

```powershell
$batch = @('-T','-o','StrictHostKeyChecking=yes','-o','BatchMode=yes','-o','PreferredAuthentications=publickey')
ssh.exe @options @batch $targetIp whoami
ssh.exe @options @batch $targetIp hostname
```

若出现 `Permission denied (publickey)`，请核对远端账号、公钥保存位置以及控制端 `ssh-add -l` 的输出。若报告主机密钥变化，从被控端重新核对主机身份和指纹，再更新控制端该地址的主机密钥记录。

关闭桌面窗口与退出 SSH 是两个独立操作。结束交互终端可输入 `exit`。撤销一台控制电脑时，在 Host 设置中移除它的地址，从相应账号的 `authorized_keys` 中移除它的公钥，并按需结束该账号已有的 SSH 会话。在另一台保留授权的电脑执行 `hostname` 可核对其访问仍然正常。
