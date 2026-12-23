![Thixis，灰色点阵中的黑白标志，右上角是一枚青绿色菱形](assets/concepts/thixis.svg)

# Thixis

Thixis 是一款局域网远程桌面与项目协作工具。你可以在笔记本上接着操作工作站的 Windows 桌面，也可以只共享一个项目文件夹，让多台电脑上的编程助手读写同一份代码。设备在可信局域网内直连，无需云端中转。

[快速上手](#快速上手) · [使用指南](GUIDE.md) · [Agent 接入](agent/CONNECT.md) · [更新日志](CHANGELOG.md) · [从源码构建](#从源码构建)

| [共享桌面](GUIDE.md#直接操作当前-windows-桌面) | [共享项目](GUIDE.md#多台电脑的-agent-协作同一项目) |
| :--- | :--- |
| ![两块屏幕上的指针指向同一处](assets/concepts/shared-desktop.svg) | ![两个编程助手连接同一份项目](assets/concepts/shared-project.svg) |
| 双方看到同一块主屏幕。远程操作、传文件，或查看 CPU、内存和 GPU 最近一分钟的变化。 | 一个 Agent 修改代码，另一个补测试。保存时检查文件版本，换人时可以读取交接记录。 |

<details>
<summary>查看 Windows 界面（示例设备）</summary>

| 控制端 · 浅色 | 被控端 · 深色 |
| :--- | :--- |
| ![从局域网设备列表选择工作站并输入控制码](assets/ui/controller-light.png) | ![选择共享网络、设置控制码和开启共享](assets/ui/host-dark.png) |

</details>

## 快速上手

准备两台在同一直连私有 IPv4 子网内的 Windows x64 电脑，并安装 .NET Framework 4.8 或更高版本。使用源码时先[构建](#从源码构建)，再将同一份 `Thixis.zip` 完整解压到两台电脑。

### 连接当前桌面

1. 在工作站打开 `Host.exe`，选择网卡，设置 8 至 64 个字符的控制码，点击「共享桌面和 Agent」。未添加文件夹时，项目清单为空。
2. 在笔记本打开 `Controller.exe`，进入「当前桌面」，选中工作站，输入控制码，点击「连接当前桌面」。找不到设备时，可手动输入 Host 显示的 IPv4 地址。
3. 在远程画面打开记事本，输入一行字。两块屏幕上应同时出现这行字。结束时在 Host 点击「停止桌面和 Agent」。要保留项目连接，先勾选「停止桌面后继续共享项目」。

**短暂断网或 IP 改变时，请保留远控窗口。** 两端都更新后，使用控制码连接的桌面会在原网卡、原网络和原子网内尝试[自动重连](GUIDE.md#断网和换址后自动重连)，最长两分钟。恢复后请核对新地址。需要 Agent 终端时，重新点「供 Agent 使用」。

同一个控制码最多允许 **4 个远程连接**共用主屏幕。每个人都能操作键鼠，只有同时操作时才按加入顺序决定优先级，后加入者优先。需要原始分辨率时，在浮动工具栏点 **100%**。

在 Host 顶部可以[查看每个控制端及其 Agent 的活动](GUIDE.md#查看谁在操作桌面)。圆环表示手动操作，菱形表示该连接的 Agent 最近有活动。桌面四周的柔光与编号颜色对应，Agent 的色段还带有向内渐隐的叶序点阵。

**只把控制码交给完全可信的人。** 持码者可以操作当前桌面、管理项目读写、确认文件覆盖、开启终端和剪贴板，无需机主逐次确认。临时协助可用需机主确认的[一次性配对码](GUIDE.md#直接操作当前-windows-桌面)。锁屏、切换用户或进入 UAC 安全桌面会结束共享。

**多人可同时开终端。** 两端完整更新后，每个人都能在自己的[浮动工具栏](GUIDE.md#画面上的浮动工具)点「终端 → 连接终端」或「供 Agent 使用」。新成员加入时，原有终端保持运行。断开一条桌面连接只结束这条连接的关联终端。最多同时使用 8 条终端连接，所有命令都以被控端当前用户的身份运行。文件和剪贴板仍由最后加入且在线的人管理。

在 2K 或 4K 屏幕上，建议先用「适应」模式。连续滚动时会临时减小传输画面，停下约 0.2 秒后恢复清晰。「100%」始终保留原始像素。点[「性能」](GUIDE.md#查看被控端性能)可查看工作站负载。按 **Ctrl + Shift + F12** 可释放卡住的按键和鼠标按钮。

### 只共享项目

1. 在 Host 打开「Agent 项目」，点「添加文件夹」或[导入收到的 ZIP](GUIDE.md#从-zip-导入项目)。项目默认只读。保存修改和交接记录前，选中对应项目并点「允许读写」。
2. 点击「开始项目共享」，将地址和项目码通过可信渠道交给协作者。桌面已在共享时，添加项目后立即生效。
3. 在 Controller 打开「Agent 项目」，输入地址和项目码，点「获取项目」，选中目标后点「使用所选项目」。按[接入指南](agent/CONNECT.md#使用-agent-项目)注册 `LanDesktopAgent.exe --projects`。已注册新版 `--desktop` 的客户端可直接使用项目工具。

项目码与桌面控制码分开验证。最多 8 台项目控制端可与 4 台桌面控制端同时连接。**持项目码的人可以从清单中任选一个项目，重连后可以改选。** 调整清单或权限会断开项目连接并更换项目码。项目工具只在选定目录内操作，写入限已有目录中的 UTF-8 文本，不提供桌面或命令执行权限。

### 同时连接多台设备

在 Windows 控制端的[「多设备协作」](GUIDE.md#在控制端连接多台设备)窗口，每个标签对应一个项目或一条 Agent 终端连接。切换标签时任务继续运行，关闭标签只断开该连接。

例如，让 Agent 同时检查两台工作站上的代码版本，再将测试结果写入项目交接记录。通过 MCP（模型上下文协议）接入的客户端可用 `desktop_sessions` 按地址查找会话，用 [`terminal_run_many`](agent/CONNECT.md#在一个-mcp-客户端协调多台设备) 向最多 8 条已授权终端会话分别发送命令。

## 其他连接方式

- Windows 和 macOS 13 及以上版本可单独使用[远程终端](GUIDE.md#独立远程终端)和[纯文本剪贴板](GUIDE.md#远程剪贴板)。首次连接没有预置主机密钥，机主应核对来源地址后再允许连接。终端使用启动它的用户权限。
- 在 Windows 上可以[手动互传文件](GUIDE.md#手动互传文件)，或让 [Agent 直接收发文件](agent/CONNECT.md#直接收发文件)。
- 需要独立账号和桌面时，可使用具备 RDS 授权的 Windows Server 或 Linux xrdp [部署多人独立桌面](GUIDE.md#部署多人独立桌面)。只需分配工作目录时，可配置 [SSH 工作区](agent/README.md)。

仅在获准访问的设备和可信网络中使用 Thixis。请勿将服务端口映射到公网。详见[局域网和访问方向](GUIDE.md#局域网和访问方向)。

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
