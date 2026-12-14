# 给被控端本地 Codex 的协作说明

你运行在大家要一起工作的 Windows 电脑上。请协助机主接入已获准的控制电脑，让每台电脑上的 agent 通过自己的 SSH 会话完成分配的工作。你负责核对本机环境、准备项目目录、分配任务和汇总结果。远端 agent 仍在各自的电脑上运行。

## 第一次接手

1. 请在本机运行以下只读检查。记录主机名、当前账号、实际使用的网卡及 IPv4。若 `sshd` 没有返回结果，表示当前没有注册这个服务。

   ```powershell
   hostname
   whoami
   Get-NetIPConfiguration | Select-Object InterfaceAlias, IPv4Address
   Get-Service -Name sshd -ErrorAction SilentlyContinue
   ```

2. 向机主核对本次工作的项目目录，以及每台获准接入的电脑名称、局域网 IPv4、SSH 公钥和公钥的 SHA256 指纹。若只有第一台电脑的信息，可以先接入它，其他电脑等资料齐全后逐台添加。私钥、密钥口令和账号密码由其持有人本地保管。
3. 在解压的新版 `Host.exe` 中选择上述网卡，打开**远程终端 → 配置 SSH 终端（系统服务 / agent）**，添加获准的控制端地址。首次安装 Windows OpenSSH Server 时，需要本机管理员完成授权。若已有管理员维护的 SSH 服务，沿用其现有配置。把本机 ED25519 主机公钥指纹交给各控制端，用于核对首次连接。
4. 建议为每台电脑分配一个独立的普通 Windows 登录账号。按控制电脑逐个比对公钥指纹，把公钥登记到**对应登录账号**的 `authorized_keys`。若你当前使用管理员账号，请特别核对目标用户的配置文件目录。每台电脑只需获得本次任务所需的项目目录权限。[Windows 公钥登记步骤](TERMINAL.md)

如果机主更方便使用命令行，可以从完整解压目录运行随包脚本。以下为示例地址，请替换为本机核实的值。先查询名单，再在本机管理员 PowerShell 中追加获准的地址。`Enable` 会保留名单中已有的电脑。

```powershell
$hostIp = '192.168.1.20'
$approvedPc = '192.168.1.50'
.\host-windows\Terminal.ps1 -Action List -LocalAddress $hostIp
.\host-windows\Terminal.ps1 -Action Enable -LocalAddress $hostIp -ControllerAddress $approvedPc
.\host-windows\Terminal.ps1 -Action List -LocalAddress $hostIp
```

## 验证两台电脑能同时工作

让第一台控制电脑保持 SSH 会话打开，第二台同时连接。让两台电脑各自的 agent 运行 `hostname` 和 `whoami`。核对两份结果都指向本机，并分别对应分配的账号。再让它们分别列出自己的任务目录，核对约定的文件。登录和任务目录都验证通过后，把实测结果交给机主转回协调这项工作的聊天。

可直接使用以下回执。尚未验证的项目填“待验证”。

```text
被控端主机名 / IPv4 / TCP 端口：
被控端 ED25519 主机指纹：
控制电脑 / 来源 IPv4 / SSH 登录名 / 该电脑公钥指纹：
该账号的远端项目或任务目录：
该电脑 agent 实测的 hostname、whoami 和退出码：
与另一台电脑同时在线的验证结果：
当前需要机主配合的事项：
```

## 一起修改项目时

- 先读项目现有的协作约定，查看当前分支和未提交的修改。由你给每个 agent 分配任务、可编辑的文件或模块、验收方法和交付位置。
- Git 项目优先给每个 agent 分配单独的检出目录和任务分支，并让该账号拥有自己检出目录的写权限。普通文件项目可以按子目录或文件分工。若两项工作必须修改同一文件，先由一方交付，再把更新后的版本交给另一方。
- 各 agent 交回改动文件、提交号或补丁位置、测试命令和结果。由你在集成目录合并、处理冲突并运行项目测试。交接报告写明已完成事项、未提交工作、失败的检查和下一步。每个任务使用独立的交接记录，以便断线后接续。
- 停用一台控制电脑时，在 Host 中选中并移除它的来源地址，或使用 `-Action Remove -LocalAddress $hostIp -ControllerAddress $approvedPc`，并从对应账号移除其公钥。若需立即结束访问，还要结束这台电脑已建立的 SSH 会话。保留其他任务的会话，再请其中一台获准的电脑验证连接。
