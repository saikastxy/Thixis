# 从控制端接入被控端工作区

Windows 控制端上的 agent 可以用 MCP 列出被控端的任务文件、编辑 UTF-8 文本，以及保存下次接手时需要的检查点。文件保存在被控端，远程桌面断开后仍可访问。每个 MCP 连接由控制端的 `LanDesktopAgent.exe` 发起，通过 SSH 的标准输入和输出与被控端的 Python 程序通信。

编写自己的 MCP 客户端时可参阅[接入协议与 JSONL 示例](CONNECT.md)。

以下示例使用被控端 `192.168.1.20`、控制端 `192.168.1.50`、专用 SSH 普通账号 `lanagent` 和现有桌面用户 `desk01`。请换成实际值。每个工作区分配独立的 SSH 账号和控制端密钥。SSH 固定使用 TCP 22，控制端会检查目标是否在直连私有 IPv4 子网。管理员在被控端本机配置此入口，常规 RDP 部署本身只启用桌面连接。

## 1. 在 Windows 控制端生成专用密钥

以实际运行 agent 的 Windows 用户打开 PowerShell。需要系统的 OpenSSH 客户端及本机 `ssh-agent` 服务。

```powershell
$keyDir = Join-Path $env:USERPROFILE '.ssh\lan-desktop'
New-Item -ItemType Directory -Force $keyDir | Out-Null
$key = Join-Path $keyDir 'lanagent_ed25519'
ssh-keygen -t ed25519 -f $key -C 'lanagent-desk01'
```

为新私钥设置口令。若提示同名密钥已存在，保留旧密钥并为新连接选择另一个文件名。若本机 `ssh-agent` 尚未启用，管理员在控制端运行 `Set-Service ssh-agent -StartupType Manual` 和 `Start-Service ssh-agent`。随后由运行 agent 的用户执行 `ssh-add $key` 并输入口令。MCP 客户端通过批处理模式建立连接，私钥和口令都留在控制端。通过可信渠道将 **`lanagent_ed25519.pub`** 交付给被控端管理员。

## 2A. Linux 被控端

以下命令适用于项目支持的 Debian / Ubuntu 主机，在被控端本机从发布包根目录运行。需要 Python 3.8 或更新版本、OpenSSH Server 和 `acl` 工具。先在防火墙上将到本机 TCP 22 的入站连接限定到控制端的 IP 和选定接口，再安装或启用 OpenSSH。例如，在已启用、默认拒绝入站的 UFW 上运行 `sudo ufw allow in on enp1s0 from 192.168.1.50 to 192.168.1.20 port 22 proto tcp`，并核对现有规则是否另行放宽了 22 的范围。

```bash
sudo apt-get install openssh-server acl
sudo adduser lanagent
sudo install -d -o root -g root -m 0755 /opt/lan-desktop-agent /etc/ssh/lan-desktop-keys
sudo install -o root -g root -m 0644 agent/server.py agent/workspace.py /opt/lan-desktop-agent/
sudo install -o root -g root -m 0644 lanagent_ed25519.pub /etc/ssh/lan-desktop-keys/lanagent
sudo install -d -o root -g root -m 0755 /srv/lan-desktop-work
sudo install -d -o lanagent -g desk01 -m 2750 /srv/lan-desktop-work/desk01
sudo setfacl -m 'd:u::rwx,d:g::r-x,d:m::r-x,d:o::---' /srv/lan-desktop-work/desk01
```

示例中的同名组 `desk01` 由 Linux 桌面账号安装程序创建。该设置使桌面用户能读取新建的任务文件。需要让两端都修改时，只给参与协作的可信用户开放写权限，并在同一文件上分时编辑。脚本和解释器应由管理员维护。选择单独的任务目录，使用普通文件和目录，避免把用户主目录、登录脚本目录或自动执行文件的目录作为工作区。

在 `/etc/ssh/sshd_config` 配置专用入口。以下全局项适用于只为此工作区提供 SSH 的主机，放在首个 `Match` 前。如服务器另有受管 SSH 用途，请将允许的用户、来源及监听地址合并进现有策略。

```text
Port 22
ListenAddress 192.168.1.20
AllowUsers lanagent@192.168.1.50
```

在配置末尾为此账号添加以下块。若使用不同目录，在 `ForceCommand` 中同步修改绝对路径。

```text
Match User lanagent
    AuthenticationMethods publickey
    PubkeyAuthentication yes
    PasswordAuthentication no
    AuthorizedKeysFile /etc/ssh/lan-desktop-keys/lanagent
    DisableForwarding yes
    PermitTTY no
    PermitUserRC no
    ForceCommand /usr/bin/python3 -I -B -u /opt/lan-desktop-agent/server.py --workspace /srv/lan-desktop-work/desk01
```

用 `sudo sshd -t` 验证语法，再用 `sudo sshd -T -C user=lanagent,host=controller,addr=192.168.1.50` 核对生效的强制命令、公钥路径和转发限制。运行 `sudo systemctl reload-or-restart ssh.service`。若系统使用 `ssh.socket` 激活监听，在变更监听地址后也要运行 `sudo systemctl daemon-reload` 和 `sudo systemctl restart ssh.socket`，并用 `ss -ltn 'sport = :22'` 核对地址。

在被控端本机生成供控制端使用的主机公钥记录，将生成的 `known_hosts` 通过可信渠道交付。这里读取的是 SSH 主机公钥。

```bash
awk '{print "192.168.1.20", $1, $2}' /etc/ssh/ssh_host_ed25519_key.pub > known_hosts
ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub
```

## 2B. Windows Server 被控端

以本机管理员打开 64 位 PowerShell，从发布包根目录操作。安装受支持的 Windows OpenSSH Server 和面向所有用户的 Python 3.8+。以下假定 `sshd.exe` 位于 `%WINDIR%\System32\OpenSSH`，解释器位于 **`C:\Python312\python.exe`**。以实际存在、仅管理员可修改的解释器绝对路径替换它。示例使用 Windows OpenSSH 默认命令解释器 `cmd.exe` 及无空格路径。通过 `Get-ItemProperty HKLM:\SOFTWARE\OpenSSH -Name DefaultShell -ErrorAction SilentlyContinue` 可检查该主机的覆盖设置。若管理员设置了其他 shell，需按它的引用规则调整强制命令并验证标准输入输出。

先在防火墙限定来源。在支持 OpenSSH 可选功能的服务器上可用 `Add-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0` 安装。对专用 SSH 入口，在启动服务前禁用安装器创建的宽范围 22 放行规则，并在对应的专用或域网络接口添加精确规则。核对有效策略中其他 TCP 22 放行规则。

```powershell
$wideRule = Get-NetFirewallRule -Name OpenSSH-Server-In-TCP -ErrorAction SilentlyContinue
if ($wideRule) { $wideRule | Disable-NetFirewallRule }
New-NetFirewallRule -Name LanDesktop-Agent-SSH -DisplayName 'LanDesktop Agent SSH' `
    -Direction Inbound -Action Allow -Profile Private,Domain -InterfaceAlias 'Ethernet' `
    -Protocol TCP -LocalPort 22 -LocalAddress 192.168.1.20 -RemoteAddress 192.168.1.50
```

创建专用非管理员本地账号。以下使用新目录，分别给服务程序、公钥和任务目录授权。示例给桌面账号 `desk01` 授予工作区的读取权限；需要双方编辑时可将该目录上的 `RX` 改为 `M`。已有文件和目录的权限应由管理员逐项确认。

```powershell
$acct = New-LocalUser -Name lanagent -Password (Read-Host '专用账号密码' -AsSecureString)
$agentSid = '*' + $acct.SID.Value
$deskSid = '*' + (Get-LocalUser desk01).SID.Value
$base = 'C:\ProgramData\LanDesktopAgent'
New-Item -ItemType Directory $base -ErrorAction Stop | Out-Null
icacls $base /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' "${agentSid}:(OI)(CI)RX" "${deskSid}:RX"
Copy-Item agent\server.py,agent\workspace.py,lanagent_ed25519.pub -Destination $base
$auth = Join-Path $base 'lanagent_ed25519.pub'
icacls $auth /setowner '*S-1-5-32-544'
$work = Join-Path $base 'desk01-work'
New-Item -ItemType Directory $work -ErrorAction Stop | Out-Null
icacls $work /grant:r "${agentSid}:(OI)(CI)M" "${deskSid}:(OI)(CI)RX"
```

在 `%ProgramData%\ssh\sshd_config` 中使用下方配置。首次部署若文件不存在，从 OpenSSH 安装目录复制 `sshd_config_default` 并将副本命名为 `sshd_config`。全局项放在首个 `Match` 前，专用账号的块放在文件末尾。已有管理用途的服务器应保留其他管理员批准的登录策略。

```text
Port 22
ListenAddress 192.168.1.20
AllowUsers lanagent@192.168.1.50

Match User lanagent
    AuthenticationMethods publickey
    PubkeyAuthentication yes
    PasswordAuthentication no
    AuthorizedKeysFile C:/ProgramData/LanDesktopAgent/lanagent_ed25519.pub
    DisableForwarding yes
    PermitTTY no
    ForceCommand C:/Python312/python.exe -I -B -u C:/ProgramData/LanDesktopAgent/server.py --workspace C:/ProgramData/LanDesktopAgent/desk01-work
```

管理员在被控端运行以下命令，仅在配置检查通过后应用。若服务器刚安装，可先创建 `%ProgramData%\ssh` 目录。`ssh-keygen -A` 会生成缺少的主机密钥，已有密钥会保留。

```powershell
$openSsh = Join-Path $env:WINDIR 'System32\OpenSSH'
& "$openSsh\ssh-keygen.exe" -A
& "$openSsh\sshd.exe" -t
if ($LASTEXITCODE -ne 0) { throw '请先修正 sshd_config。' }
& "$openSsh\sshd.exe" -T -C 'user=lanagent,host=controller,addr=192.168.1.50'
Set-Service sshd -StartupType Automatic
Restart-Service sshd
Get-NetTCPConnection -State Listen -LocalPort 22
$hostPub = Join-Path $env:ProgramData 'ssh\ssh_host_ed25519_key.pub'
$parts = (Get-Content -LiteralPath $hostPub -Raw).Trim() -split '\s+'
"192.168.1.20 $($parts[0]) $($parts[1])" | Set-Content -Encoding ascii known_hosts
& "$openSsh\ssh-keygen.exe" -lf $hostPub
```

通过可信渠道将生成的 `known_hosts` 交付给控制端。SSH 的 `ForceCommand` 将该账号的会话固定到工作区程序，包括请求 shell、其他程序或 SFTP 的会话。端口转发和伪终端由该账号的 SSH 策略禁用。

### 可选的多项目清单

单工作区的 `--workspace` 配置仍然可用。若希望在同一 SSH 入口下选择项目，在被控端更新 `server.py` 和 `workspace.py`，在上述专用账号的 `ForceCommand` 里用项目清单替换 `--workspace` 及原目录。下面两行分别适用于 Linux 和 Windows，按所在平台选用一行，并将示例路径改为实际已分配的目录。

```text
ForceCommand /usr/bin/python3 -I -B -u /opt/lan-desktop-agent/server.py --project app /srv/projects/app --read-only-project docs /srv/projects/docs
ForceCommand C:/Python312/python.exe -I -B -u C:/ProgramData/LanDesktopAgent/server.py --project app D:/Projects/app --read-only-project docs D:/Projects/docs
```

`--project` 允许读写，`--read-only-project` 只允许读取。每项依次提供项目名和现有绝对目录，最多 32 项。使用不重复的名称和互不包含的实际目录。项目文件应当与服务程序、密钥及 SSH 配置分开。按项目设置操作系统权限，保留专用账号的强制命令和禁用转发等限制。检查配置后重载服务，变更权限时结束旧连接。

SSH 客户端沿用原配置。调用 `project_list({})` 取得清单，用 `project_select({"project_id":"app"})` 锁定项目，再调用 `project_context({})` 获取权限、根目录首页、说明文档片段和共享检查点。后续使用下表中的六个工具，切换项目需重建连接。多台电脑访问同一目录时，共享文件版本和检查点，请确保协作账号有读取交接记录及获取写锁所需的权限。

## 3. 在控制端注册 MCP

把收到的 `known_hosts` 放到第一步的 `$keyDir`。运行 `ssh-keygen -lf (Join-Path $keyDir 'known_hosts')`，与管理员从被控端本机提供的指纹核对。此文件仅保存预先核实的目标记录，只有受信任的控制端用户可修改。固定 IP 或主机密钥变更后，重新从被控端交付记录。

Codex 用户可在自己的 `~/.codex/config.toml` 中添加下列配置，然后重新打开使用该 MCP 服务的会话。将示例中的程序、私钥及主机公钥文件全部换为实际绝对路径。其他支持 stdio MCP 的客户端使用相同的 `command` 和 `args`。[Codex MCP 配置](https://developers.openai.com/codex/mcp/)

```toml
[mcp_servers.lan_desktop]
command = 'C:\Tools\LanDesktop\LanDesktopAgent.exe'
args = [
  "--host", "192.168.1.20",
  "--user", "lanagent",
  "--identity", 'C:\Users\Alice\.ssh\lan-desktop\lanagent_ed25519',
  "--known-hosts", 'C:\Users\Alice\.ssh\lan-desktop\known_hosts'
]
```

## 4. 在两端验证任务续接

| MCP 工具 | 使用方法 |
| --- | --- |
| `workspace_info` | 获取被控端操作系统、Python 版本、工作区名称和内容大小限制。 |
| `list_files` | 可选 `path`，使用 `after` 传入上页的 `next_after` 继续列举，每页最多 100 项。 |
| `read_text` | 传入相对 `path`，读取 UTF-8 文本及其 `version`，单文件上限 256 KiB。 |
| `write_text` | 传入 `path`、`text`、`expected_version`。创建时显式传 `null`，更新时传上次读取的版本。父目录须已存在。 |
| `load_checkpoint` | 读取当前工作区的交接文本及版本。首次使用时两者为空。 |
| `save_checkpoint` | 传入 `text` 和 `expected_version` 保存交接内容，最多 16 KiB。首次创建传 `null`，后续更新传上次读到的版本。 |

1. 在控制端让 agent 调用 `workspace_info`、`list_files`。用 `write_text` 创建 `handoff.txt`，内容填入当前任务。通过现有远程桌面在上述任务目录中打开它，确认文件和中文内容可读。
2. 调用 `load_checkpoint` 后，用对应的版本调用 `save_checkpoint`，写出已完成的工作、待读取的文件和下一步。首次保存可传入 `{"text":"已建 handoff.txt。下一步核对第三段。","expected_version":null}`。
3. 关闭控制端 agent 连接，重新启动同一 MCP 配置。调用 `load_checkpoint` 恢复交接信息，再用 `read_text` 读取最新文件版本并继续修改。多个控制端并发写同一文件或检查点时，持有旧版本的写入会返回冲突。重新读取并合并改动后再提交。写入后若连接中断而未收到结果，也先重读确认。

工作区路径以 `/` 分隔，仅使用普通、非隐藏的相对文件名。在桌面上预先建立所需子目录。每个工作区共享一个检查点，独立任务可分别分配工作区。

版本检查协调通过此接口提交的修改。桌面编辑器直接写磁盘，双方编辑同一文件时应分时保存。Linux 更新已有文件时会保留属主、属组、权限位和 POSIX ACL。如果 SSH 账号无权保留这些属性，更新会被拒绝。需要 agent 持续编辑的资料，可由 agent 在此目录创建，或由管理员为它分配合适的属主和权限。

## 撤销与排查

- **撤销连接。** 管理员移除相应账号的授权公钥，然后结束该账号仍在运行的 SSH 会话或工作区服务进程。移除公钥会阻止后续同密钥认证。控制端可用 `ssh-add -d $key` 卸载密钥，然后移除该 MCP 配置。要恢复连接，重新交付并授权一把专用公钥。
- **认证失败。** 在控制端核对 `ssh-add -l`、身份文件路径和主机记录，在被控端核对账号、公钥内容与权限、`sshd` 生效配置以及允许的来源 IP。Windows 登录名示例为小写本地账户名。
- **连接成功但初始化失败。** 在被控端检查解释器路径、两个脚本是否齐全、工作目录的属主及 ACL，以及启动 shell 是否向标准输出写了欢迎语。MCP 标准输出每行承载一条 JSON 消息。Linux 可查 `journalctl -u ssh.service`，Windows 可查事件查看器中的 OpenSSH/Operational。
