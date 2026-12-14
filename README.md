![Thixis · 触及—转变。玻璃标志轻触水面，涟漪从接触点向外扩散。](assets/concepts/thixis.jpg)

# Thixis 局域网桌面与项目协作

Thixis 让你从手边的电脑接着做另一台电脑上的工作。你可以和对方操作同一个 Windows 桌面，让几台电脑上的编程助手协作修改同一份项目，或单独连接终端、同步剪贴板。设备在可信局域网内直接通信，无需云端中转。

[快速上手](#快速上手) · [更新日志](CHANGELOG.md) · [完整使用指南](GUIDE.md) · [Agent 接入](agent/CONNECT.md) · [从源码构建](#从源码构建) · [Apache 2.0](LICENSE)

## 设计理念 · 触及—转变

标志的一角轻触水面，涟漪改变了倒影。在 Thixis 里，这一触可以是笔记本上的一次按键，改变的是工作站里那份仍然打开的文档。

**触及**始于一次授权。工作站前的人选好要共享的内容，笔记本前的人就能接上正在进行的工作。只需读一份代码时，机主可以只开放项目目录，桌面和终端都保持关闭。

**转变**发生在协作方式上。两个人可以一边看同一个桌面，一边让各自的编程助手分工修改同一份项目。结束桌面共享时，也可以保留项目连接。文件和交接记录留在工作站上，下一位接手的人知道改到了哪里。

## 快速上手

### 在两台电脑上操作同一个桌面

![桌面共享概念图。工作站和笔记本显示相同的山景，光标停在同一处。](assets/concepts/shared-desktop.jpg)

准备两台位于同一直连私有 IPv4 子网的 Windows 电脑，安装 .NET Framework 4.8 或更高版本。如果你从 GitHub 下载的是源码，请先[构建](#从源码构建)，再将生成的 `Thixis.zip` 完整解压到两台电脑。

1. **在工作站上**打开 `Host.exe`，选择网卡，设置 8 至 64 个字符的控制码，点击「共享桌面和 Agent」。Agent 服务会同步开启，项目清单只包含你主动添加的文件夹。
2. **在笔记本上**打开 `Controller.exe`，进入「当前桌面」，选中工作站，输入控制码，点击「连接当前桌面」。如果列表为空，可以手动输入 Host 显示的 IPv4 地址。
3. **验证连接**。用笔记本在远程桌面打开记事本，输入一行字。两块屏幕上应该同时出现这行字。结束时，在 Host 点击「停止桌面和 Agent」。要保留项目连接，先在「Agent 项目」窗口勾选「停止桌面后继续共享项目」。

默认「适应」模式按窗口大小传输画面。需要查看原始像素时点「100%」。如果按键或拖动卡住，点击浮动工具里的「重置键鼠」或在远控窗口按 **Ctrl + Shift + F12**。

共享期间，持有控制码的同网段用户可以接入，一次限一台控制端。临时协助时可以使用需要机主确认的[一次性配对码](GUIDE.md#直接操作当前-windows-桌面)。锁屏、切换用户或进入 UAC 安全桌面会结束共享。

### 让多个 Agent 接续同一份项目

![项目协作概念图。代码修改和交接记录都指向同一个项目文件夹。](assets/concepts/shared-project.jpg)

例如，一个 Agent 修复界面，另一个补测试。它们通过 MCP（模型上下文协议）读写工作站上的文件。若双方从同一版本开始修改同一个文件，后提交者会收到冲突提示，需要重新读取并合并。交接时可以保存改动说明、验证结果和下一步。

1. 在工作站的 Host 窗口底部打开「Agent 项目」，点击「添加文件夹」。已经连接「当前桌面」时，也可以直接在远程画面中选择工作站上的目录。项目默认只读。需要保存修改时，请在工作站本机选中对应目录并点击「允许读写」。
2. **只共享项目**时点击「开始项目共享」。**桌面已在共享**时，添加的项目会立即生效。将地址和最新项目码通过可信渠道交给协作者。每台控制端在「Agent 项目」里获取清单并选定一个项目。
3. 在控制端按[项目工具接入步骤](GUIDE.md#多台电脑的-agent-协作同一项目)注册 `LanDesktopAgent.exe --projects`，然后让 Agent 先读项目上下文和交接记录。

**授权范围**由工作站管理。项目码和桌面控制码分开使用。最多 8 台项目控制端可与 1 台桌面控制端同时连接。每条项目连接锁定一个项目，持码者重新连接时可选择本次清单中的其他项目。修改清单或权限会断开项目连接并更换项目码。读写授权允许直接保存文件，请将密钥和私人资料留在共享目录外。项目接口不提供桌面、键鼠或命令执行权限。

[项目工具和版本冲突示例](agent/CONNECT.md#使用-agent-项目) · [通过 MCP 操作已配对的桌面](agent/CONNECT.md#操作已配对的桌面)

## 其他连接方式

| 想做的事 | 选择的入口 | 适用环境 |
| --- | --- | --- |
| 两台电脑互传文件 | [当前桌面里的文件传输](GUIDE.md#手动互传文件) | 两端使用 Windows |
| 在一台电脑复制，在另一台粘贴 | [远程剪贴板](GUIDE.md#远程剪贴板) | Windows 与 macOS，可独立同步纯文本 |
| 在另一台电脑上运行命令 | [独立远程终端](GUIDE.md#独立远程终端) | Windows 与 macOS，使用启动终端的用户权限 |
| 多人分别登录，各自使用独立桌面 | [多人独立桌面](GUIDE.md#部署多人独立桌面) | Windows 控制端，配合具备 RDS 授权的 [Windows Server](host-windows/README.md) 或 [Linux xrdp](host-linux/README.md) 主机 |
| 为每位协作者分配单独的账号和目录 | [SSH 工作区](agent/README.md) | 使用 OpenSSH、公钥和指定的工作目录 |

仅在获准访问的设备和可信网络中使用 Thixis。请勿将服务端口映射到公网。网络隔离、端口和故障排查请见[局域网和访问方向](GUIDE.md#局域网和访问方向)。

## 从源码构建

在 64 位 Windows 上安装 .NET Framework 4.8 或更高版本和 Go 1.26 或更高版本。在仓库根目录打开 PowerShell，运行以下命令。

```powershell
.\build.ps1
```

首次构建需要下载 Go 模块。脚本会编译程序、运行自动化检查并生成 `dist\Thixis.zip`。Windows 运行时请将 `turbojpeg.dll` 保留在程序旁。Mac 用户解压其中的 `LanTerminal-macOS.zip`，运行 `LanTerminal.command` 即可使用终端和剪贴板。

另可在源码目录用 Python 3.8 或更高版本运行工作区和 Linux 主机测试。部分测试需要 Linux 环境。实际设备上的验证步骤见[双人验收清单](GUIDE.md#双人验收)。

```powershell
python -B -m unittest discover -s agent/tests
python -B -m unittest discover -s host-linux/tests
```

## 开源许可

Thixis 的原创代码、文档和概念图采用 [Apache License 2.0](LICENSE)（`Apache-2.0`）。第三方组件保留各自的许可。详见 [libjpeg-turbo 来源](third-party/libjpeg-turbo/UPSTREAM.md)和[许可声明](third-party/libjpeg-turbo/LICENSE.md)。终端依赖的许可随构建产物 `LanTerminal-LICENSES.txt` 提供。

This software is based in part on the work of the Independent JPEG Group.
