# 让 agent 使用被控端的终端

## 使用 Thixis 内置终端

1. 两端用同一份新版发布包。在 Windows 控制端注册 [`LanDesktopAgent.exe --desktop`](../GUIDE.md#通过-mcp-操作已配对的桌面)。已注册时更新程序路径并重启 MCP 服务。
2. **已用控制码连接桌面时**，点控制端浮动工具里的**终端 → 供 Agent 使用**。Controller 主窗口连接同一 IP 时也会优先沿用桌面认证。Thixis 用已认证的加密连接传递临时凭据，只接受当前控制机地址。无需额外配对，也可以同时点**连接终端**使用交互窗口。一次性桌面邀请不授予这项权限。
3. **独立使用时**，在被控端点**远程终端 → 开启终端**（Mac 选 **1**）。在 Controller 点**远程终端**，输入被控端地址。若已有同地址的控制码桌面，勾选**连接独立终端**。点**供 Agent 使用**，在被控端确认控制机地址，点**允许此连接**（Mac 输入 `y` 并回车）。只有连接旧版终端时才勾选**使用旧版配对码**。
4. 保持**多设备协作**中的终端标签打开。让 Agent 调用 `desktop_sessions`，用主机名和地址核对 `mode=terminal` 且 `terminal_type=thixis` 的会话。将该会话的 ID 传给 [`terminal_run` 和 `terminal_output`](CONNECT.md#使用已授权终端)。无需向 Agent 提供控制码或终端凭据。

独立连接首次没有预置主机密钥，请仅在可信直连局域网内使用，并允许内置终端通过 TCP 45834 通信。每个新窗口有自己的临时 SSH 密钥。被控端首次允许后，同一 Agent 标签的后续任务复用临时密钥并核对已记住的主机指纹。若被控端重启终端，需重新连接并获得允许。

通过**添加终端**和**添加项目**接入其他设备。用 [`terminal_run_many`](CONNECT.md#在一个-mcp-客户端协调多台设备) 向多个终端分别发送命令。新版支持最多 4 条控制码桌面连接同时各自授权终端，断开其中一条只撤销它关联的授权。同一地址有多个桌面窗口时，从目标窗口的浮动工具发起授权。每个内置终端服务最多同时接受 8 条连接，交互窗口和运行中的命令共享额度。每个 Agent 终端会话最多同时运行 4 个任务。

命令以开启终端的用户身份运行。Windows 使用非交互 PowerShell，macOS 使用用户的 Shell。每次调用都从用户主目录开始，需要指定工作目录时请在同一条命令中指定。授权期间，控制端同一 Windows 用户和登录会话的 Agent 都能调用该终端。选中标签点**关闭当前连接**可撤销这条授权。借用桌面认证的终端随桌面断开，独立终端在被控端点**结束终端**可一次撤销本次共享的所有授权。

## 使用已有的系统 SSH

完成下方主机指纹和公钥配置后，在 Controller 点「已有 SSH 服务」，填写被控端的登录账号，点击「供 Agent 使用」。验证成功后，选择 `terminal_type=ssh` 的终端会话。关闭窗口或点击「停止 Agent 使用」可撤销。撤销时会关闭控制端 SSH 进程，远端自行脱离会话的任务可能继续运行。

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
