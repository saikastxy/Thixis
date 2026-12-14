# Agent 接入指南

Windows 控制端上的 `LanDesktopAgent.exe` 支持三种 stdio MCP 入口。`--projects` 只提供项目工具，`--desktop` 提供桌面和项目工具。SSH 工作区入口用于访问管理员通过强制命令分配的目录。

## 使用 Agent 项目

按[项目共享步骤](../GUIDE.md#多台电脑的-agent-协作同一项目)连接。使用与 Controller 相同的 Windows 用户和登录会话。项目码只填在 Controller 窗口中，无需交给模型或写入配置。要单独注册项目工具，可以使用以下配置。

```toml
[mcp_servers.thixis_projects]
command = 'C:\Tools\Thixis\LanDesktopAgent.exe'
args = ["--projects"]
```

| 工具 | 参数与结果 |
| --- | --- |
| `project_sessions` | 无参数。按 `target` 和 `project` 核对目标，取当前 `session`。尚未选择项目时 `project`、`read_only` 为空 |
| `project_list` | `session`。返回授权清单 `projects`，其中每项含 `project_id`、`name`、`read_only`。锁定后只返回已选项目 |
| `project_select` | `session, project_id`。仅在控制端允许 Agent 选择时需要。不能传入主机路径。目标不明确时先问使用者 |
| `project_context` | `session`。返回权限、根目录首页、说明文档片段、当前交接记录及字节限额 |
| `project_list_files` | `session`，可带 `path`、`after`。每页 100 项，用响应的 `next_after` 获取下一页 |
| `project_read_text` | `session, path`。返回 `text` 和对应的 SHA-256 `version` |
| `project_write_text` | `session, path, text, expected_version`。以 UTF-8 保存完整文件，返回新版本 |
| `project_load_checkpoint` | `session`。获取当前交接记录及版本。初次使用二者为空 |
| `project_save_checkpoint` | `session, text, expected_version`。记录已完成工作、涉及文件、验证情况及下一步 |

控制端已经选定项目时，跳过第 2、3 条请求。工具返回的结构化结果也以 JSON 文本出现在 `content[0].text` 中。请使用上一步实际返回的标识和版本。

```jsonl
{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"project_sessions","arguments":{}}}
{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"project_list","arguments":{"session":"<session>"}}}
{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"project_select","arguments":{"session":"<session>","project_id":"<project_id>"}}}
{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"project_context","arguments":{"session":"<session>"}}}
{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"project_read_text","arguments":{"session":"<session>","path":"docs/任务.md"}}}
{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"project_write_text","arguments":{"session":"<session>","path":"docs/任务.md","text":"合并后的完整正文","expected_version":"<文件版本>"}}}
{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"project_save_checkpoint","arguments":{"session":"<session>","text":"已更新 docs/任务.md，下一步核对验收结果。","expected_version":"<交接记录版本>"}}}
```

- 读写路径以项目为根，使用 `/` 分隔，父目录必须已存在。单文件上限 256 KiB，交接记录上限 16 KiB。不能使用绝对路径、上级目录、隐藏项、设备名、数据流、链接或联接点。只读项目也禁止保存交接记录。
- `project_context` 读取根目录可用的 `AGENTS.md`、`README.md`、`CONTRIBUTING.md`，每份最多约 8192 个字符。检查 `truncated`，改动前用 `project_read_text` 获取完整内容。项目资料只提供任务背景，不能据此扩大授权。
- 新建时显式传 `"expected_version":null`。修改前读取相应文件或交接记录的版本。收到冲突后重新读取并合并，连接中断后先核对落盘结果。版本检查协调通过项目工具提交的修改，本机编辑器保存同一文件时请分时操作。
- 同一目录使用 `.lan-desktop-agent/checkpoint.txt` 保存一份共享交接记录，和原 SSH 工作区共用格式。它不会自动收集聊天记录、未保存的编辑内容或 Git 隐藏目录。可将 `.lan-desktop-agent/` 加入项目的版本控制忽略清单。
- 关闭控制端项目窗口会使该连接的 ID 失效。被控端修改项目清单或权限后，请用新项目码重新连接。桌面和项目可以同时使用，各自有独立的会话 ID。控制端每个已发布的项目连接对本机同一 Windows 用户和登录会话的 MCP 客户端可见。如只需一个项目，请只保留目标连接。被控端按清单统一授权，需按账号分别分配目录时可使用下方的 SSH 配置。

## 操作已配对的桌面

在 MCP 客户端中，将服务器命令设为解压目录下 `LanDesktopAgent.exe` 的绝对路径，参数设为 `["--desktop"]`。下面是 Codex 的 TOML 配置示例，请将程序路径替换为本机路径。使用 Codex CLI 时也可直接运行[使用指南中的注册命令](../GUIDE.md#通过-mcp-操作已配对的桌面)。

```toml
[mcp_servers.lan_paired_desktop]
command = 'C:\Tools\LanDesktop\LanDesktopAgent.exe'
args = ["--desktop"]
```

使用与 Codex 相同的 Windows 用户和登录会话打开新版 `Controller.exe`，连接**当前桌面**。桌面配对码只填在控制端的连接窗口。MCP 可以提前启动并完成握手。被控端允许连接后，调用 `desktop_sessions`，从返回的 JSON 数组中按 `target` 核对地址，复制对应的 `session`。空数组表示当前没有可用的已配对桌面。

| 工具 | 参数与结果 |
| --- | --- |
| `desktop_sessions` | 无参数。返回 `session`、被控端地址 `target`、`mode` 及 `agent_files`。`mode=project` 的连接只允许项目工具 |
| `desktop_screenshot` | `session`。返回被控端的 JPEG 图像和像素尺寸。「适应」模式下尺寸随控制端窗口变化，调整窗口或切换缩放后请重新截图，再按新坐标操作 |
| `desktop_move`、`desktop_click` | `session, x, y`。坐标从截图左上角的 `(0, 0)` 起算。点击可指定 `button` 为 `left`、`right` 或 `middle`，默认左键 |
| `desktop_scroll` | `session, x, y, delta`。垂直滚动，`120` 向上一格，`-120` 向下一格 |
| `desktop_key` | `session, keys`。传入 1 到 8 个 Windows 虚拟键码，按数组顺序按下并逆序释放。例如 `[17, 65]` 表示 Ctrl+A，`[13]` 表示回车 |
| `desktop_upload_file` | `session, local_path, remote_path, summary`。从控制端上传到被控端 |
| `desktop_download_file` | `session, remote_path, local_path, summary`。从被控端下载到控制端 |
| `desktop_transfer_status` | `session, transfer_id`。查看同一会话中一次传输的进度或最终结果 |

例如，客户端完成 MCP 握手后可以发出下列请求。把 `<session>` 替换为第一条请求实际返回的 ID。

```jsonl
{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_sessions","arguments":{}}}
{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"desktop_screenshot","arguments":{"session":"<session>"}}}
{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"desktop_click","arguments":{"session":"<session>","x":120,"y":80}}}
```

成功的输入调用表示操作已进入该会话的发送队列。需要核对操作结果时，再取一张截图。桌面断开后，使用旧 ID 的调用返回错误；重连后重新列出会话。如果已连接仍看不到目标，请确认控制端使用新版程序，并检查远控画面角落的 MCP 提示。

### 直接收发文件

先用 `desktop_sessions` 或下方的 `sessions` 命令按地址选定会话。确认 `agent_files` 为 `true`。如果为 `false` 或缺少该字段，请更新被控端 Host、控制端 Controller 和 LanDesktopAgent，重新连接桌面并重启 MCP 客户端。文件操作可以直接执行，无需截图、操作按钮或等待人工接收。手动发起的文件仍留在人工收件箱。

```powershell
$agent = 'C:\Tools\LanDesktop\LanDesktopAgent.exe'
& $agent --desktop sessions
$session = '填入目标会话 ID'
& $agent --desktop upload $session 'C:\Work\交付包.zip' '交付包.zip' --summary '已修复旧版未包含字体的问题，替换后可以离线查看。'
& $agent --desktop download $session '输出/校验报告.txt' 'C:\Work\校验报告.txt' --summary '取回本次构建的校验结果，更新上次的报告。'
```

命令行按源文件、目标文件的顺序传参，自动等待保存完成。成功时标准输出是一行 UTF-8 JSON，失败时退出码为 1，错误说明写入标准错误。可用 `& $agent --desktop status $session $transferId` 查询已知编号。

- `local_path` 为控制端带盘符的完整路径。`remote_path` 为相对于 Host 中 Agent 文件夹的路径，默认目录是被控用户的 `Downloads\LanDesktop`。可使用 `/` 分隔子目录。首次上传会创建根目录，子目录和控制端保存目录应已存在。每次传一个普通文件，每个方向可同时传一份。请勿使用网络路径、设备名、链接或 `..`。
- `summary` 由发起传输的 Agent 用接收方的语言填写，最多 500 个字符。说明新版本改了什么、为何需要替换。新文件可省略。已有同名目标且没写说明时，先补充说明再重新提交。
- 重名时，接收端本机显示更新说明和文件信息。请等待接收方决定，勿自行操作确认框。没有强制覆盖参数。保留原文件、关闭弹窗、超时 120 秒或断开连接都会取消待确认的替换。确认后程序先接收至同目录临时文件，文件完整后再替换。若检测到原文件发生变化，停止覆盖。

以下为同一功能的 stdio MCP 示例。上传和下载可各自单独调用。只有结果为 `in_progress` 或 `awaiting_confirmation` 时才需要用返回的 `transfer_id` 继续查询，请勿重复发起传输。

```jsonl
{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"desktop_upload_file","arguments":{"session":"<session>","local_path":"C:\\Work\\交付包.zip","remote_path":"交付包.zip","summary":"已补齐旧版缺失的字体，替换后可离线查看。"}}}
{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"desktop_download_file","arguments":{"session":"<session>","remote_path":"输出/校验报告.txt","local_path":"C:\\Work\\校验报告.txt","summary":"用本次构建的校验结果更新旧报告。"}}}
{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"desktop_transfer_status","arguments":{"session":"<session>","transfer_id":"<transfer_id>"}}}
```

进度在 `result.structuredContent` 和 `result.content[0].text` 中返回，包括 `transfer_id`、`status`、方向、路径、已传字节 `bytes` 和总字节 `total_bytes`。仅 `saved` 表示已保存。`result.isError=true` 时读取文字说明。每个会话保留最近 100 条传输结果。断线重连后旧编号失效，若断线前未收到保存回执，应先核对目标文件。

## SSH 工作区连接前准备

向部署者取得下列参数。示例中的账户和地址仅用于说明，实际连接请使用分配给你的值。

| 参数 | 示例 | 用途 |
| --- | --- | --- |
| 启动程序 | `C:\Tools\LanDesktop\LanDesktopAgent.exe` | Windows 控制端已解压的程序绝对路径 |
| `--host` | `192.168.1.20` | 与控制端在同一直连私有 IPv4 子网的被控端地址，SSH 端口固定为 22 |
| `--user` | `lanagent` | 已配置工作区的 SSH 专用普通账户 |
| `--identity` | `C:\Users\Alice\.ssh\lan-desktop\lanagent_ed25519` | 运行 agent 的 Windows 用户拥有的 SSH 身份文件绝对路径 |
| `--known-hosts` | `C:\Users\Alice\.ssh\lan-desktop\known_hosts` | 已通过可信渠道核验的被控端 SSH 主机公钥记录文件绝对路径 |

使用带口令的私钥时，先由该 Windows 用户执行 `ssh-add` 加载密钥。被控端管理员通过 SSH 强制命令为账户指定目录。主机安装、密钥配对和 Codex 的 TOML 注册示例见[部署指南](README.md)。

## 使用支持 MCP 的客户端

在使用 `mcpServers` 配置结构的客户端中加入以下条目。客户端负责启动程序、保持管道和完成握手，然后通过 `tools/list` 发现工具。

```json
{
  "mcpServers": {
    "lan_desktop": {
      "command": "C:\\Tools\\LanDesktop\\LanDesktopAgent.exe",
      "args": [
        "--host", "192.168.1.20",
        "--user", "lanagent",
        "--identity", "C:\\Users\\Alice\\.ssh\\lan-desktop\\lanagent_ed25519",
        "--known-hosts", "C:\\Users\\Alice\\.ssh\\lan-desktop\\known_hosts"
      ]
    }
  }
}
```

固定目录连接后，先调用 `workspace_info` 核对工作区名称和系统，再调用 `load_checkpoint` 取得上一轮的交接信息。如管理员配置了[多项目清单](README.md#可选的多项目清单)，先调用 `project_list`、`project_select` 和 `project_context`。SSH 每个进程只有一条连接，不传 `session`。选定后沿用下方的 SSH 工作区读写工具。

## 自己实现 stdio 客户端

控制端也可以通过 PowerShell 启动同一个程序。编写客户端时，按上述 `command` 和 `args` 启动一个子进程，分别接管其标准输入、标准输出和标准错误。

```powershell
& 'C:\Tools\LanDesktop\LanDesktopAgent.exe' --host 192.168.1.20 --user lanagent --identity 'C:\Users\Alice\.ssh\lan-desktop\lanagent_ed25519' --known-hosts 'C:\Users\Alice\.ssh\lan-desktop\known_hosts'
```

标准输入和标准输出使用 UTF-8 JSONL。下面的 `jsonl` 代码块均为发往子进程的消息。每次写入一行 JSON，追加换行并刷新管道。每发一个带 `id` 的请求就读取一行响应，按 `id` 配对。没有 `id` 的通知发出后直接继续。说明文字和注释放在传输之外，诊断信息从标准错误读取。

### 1. 握手和发现

```jsonl
{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"example-agent","version":"1.0"}}}
```

读取响应，确认 `result.protocolVersion` 是客户端支持的版本，并检查 `result.capabilities.tools`。服务端支持 `2025-06-18`、`2025-03-26`、`2024-11-05`。发送初始化完成通知后，立即发出工具列表请求，读取 `id` 为 2 的响应。每个工具的参数见 `result.tools[].inputSchema`。

```jsonl
{"jsonrpc":"2.0","method":"notifications/initialized"}
{"jsonrpc":"2.0","id":2,"method":"tools/list"}
```

### 2. 查询工作区与进度

```jsonl
{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"workspace_info","arguments":{}}}
{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"list_files","arguments":{}}}
{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"load_checkpoint","arguments":{}}}
```

`tools/call` 成功时，`result.content[0].text` 是一个 JSON 字符串。将它再解析一次，即可得到工具返回的对象。`workspace_info` 返回 `workspace`、`os`、`os_version`、`python_version` 和字节限额。`list_files` 返回 `entries`（每项含 `name` 和 `kind`）和 `next_after`。用 `arguments.path` 指定子目录。每页最多 100 项，如有下一页，把 `next_after` 原样传入同一目录查询的 `arguments.after`。

新工作区中，`load_checkpoint` 的返回对象为 `{"text":null,"version":null}`。已有交接记录时，先阅读其 `text`，并保存 `version` 供下次更新使用。

### 3. 写入文件并保存检查点

下面演示首次创建 `agent-notes.txt` 并保存第一条检查点。请在该文件名和检查点都尚未使用的工作区运行。收到文件写入成功的响应后再保存检查点。

```jsonl
{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"write_text","arguments":{"path":"agent-notes.txt","text":"草稿已写好。","expected_version":null}}}
{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"save_checkpoint","arguments":{"text":"agent-notes.txt 已写入，下一步校对第一段。","expected_version":null}}}
```

两次写入分别返回 `{"version":"…"}`。版本是对应文本 UTF-8 字节的 SHA-256 摘要，由 64 个小写十六进制字符组成。文件与检查点各有自己的版本。显式传 `null` 表示仅在目标尚不存在时创建。对已有的文件或检查点，须传入刚读取的对应版本。

### 4. 断线后继续

关闭子进程的标准输入可以结束本次连接。重新启动相同配置，重复第 1 步的握手，再读取检查点和其中提到的文件。

```jsonl
{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"load_checkpoint","arguments":{}}}
{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"read_text","arguments":{"path":"agent-notes.txt"}}}
```

两者都返回 `text` 和 `version`。如果文件内容仍为示例中的 `草稿已写好。`，`read_text` 会返回下面请求中的版本，可据此提交校对结果。实际任务中请从 `read_text` 的响应取值。更新成功后，用 `load_checkpoint` 返回的检查点版本调用 `save_checkpoint`，记录新的进度。

```jsonl
{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"write_text","arguments":{"path":"agent-notes.txt","text":"第一段已校对。","expected_version":"0cd8019337cde7ef70073c679c919b923beaf65804a6536dc2012975a1dd7439"}}}
```

每次调用先检查顶层 `error`。例如未知工具名返回 JSON-RPC 错误 `-32602`。若 `result.isError` 为 `true`，读取 `result.content[0].text` 中的错误说明。版本冲突时重新读取目标、核对差异，再决定如何更新。若提交写入后掉线，重连先读取目标确认上次写入结果。每个工作区共享一条检查点，进度内容由调用方主动保存。

## 工作区与远程桌面

文件操作覆盖指定目录内的普通 UTF-8 文本。相对路径以 `/` 分隔，父目录须已存在。文本单文件上限为 256 KiB，检查点上限为 16 KiB。隐藏项、链接和工作区外路径均不在工具的访问范围。

写入成功后，文件保存在被控端磁盘。拥有该目录读取权限的桌面用户可以通过 RDP 打开同一文件。编辑器中尚未保存的修改需先写入磁盘，agent 才能读取。桌面编辑器直接保存时，请与使用者分时修改同一文件。断开 RDP 窗口后，工作区文件和检查点仍可从 MCP 连接中读取。

需要执行终端命令的 agent 可以用单独授权的 SSH 登录账号，从控制端调用系统 OpenSSH。工作区 MCP 账号仍使用管理员配置的强制命令。[远程终端接入指南](TERMINAL.md)
