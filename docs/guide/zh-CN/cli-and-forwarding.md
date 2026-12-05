# 4. 命令行伴侣（`cserial`）与串口网络转发

- **目录：** [用户手册总览](README.md)
- **上一篇：** [3. AI 代理（MCP）联调指南](ai-mcp-guide.md)
- **下一篇：** [5. 常见问题与排障速查](troubleshooting.md)
- **语言：** [English](../cli-and-forwarding.md)

本指南介绍两套面向进阶与跨平台开发者的工作流：使用独立命令行工具 **`cserial.exe`** 在终端直连嵌入式 Shell / 编写管道脚本，以及使用 **串口网络转发** 将 Windows 串口实时共享给 **Linux、WSL 2、CI 流水线或 Python 脚本**。

---

## 第一部分：命令行伴侣（`cserial.exe`）

`cserial.exe` 与 `ChingSerials.App.exe` 位于同一目录，是一款纯控制台子系统独立工具：它只依赖核心库 `ChingSerials.Core`，绝不会拉起 GUI 或 MCP 服务，也不会创建或改写 `settings.json` / `device-profiles.json`。

### 将 `cserial` 加入 `PATH`

- **安装包用户**：安装时勾选 **“Add cserial to PATH”** 即可全局直接使用（静默安装传 `/SILENT /TASKS="addtopath"`，升级传 `/MERGETASKS="addtopath"`）；卸载时会自动且仅清理该目录项。
- **便携版用户**：可直接按路径运行 `.\cserial.exe`，或手动把解压目录添加到当前用户的 `Path` 环境变量。

### 发现串口（`cserial ls`）

```powershell
cserial ls            # 格式化表格：COM 口、友好名称、VID:PID、序列号
cserial ls --json     # 机器可读 JSON 数组，方便脚本解析
cserial ls --watch    # 实时流式打印 +PORT / -PORT 热插拔事件，Ctrl+C 退出
```

### 连接目标串口（`cserial connect`）

`cserial` 支持多种快捷定位目标，并会在存在时以**只读方式**自动复用你在桌面端 `device-profiles.json` 中保存的波特率、数据位、校验位、停止位、流控与编码（可通过显式参数覆盖，或传 `--no-profile` 忽略）：

```powershell
cserial connect COM5 -b 115200     # 指定 COM 口（亦支持 \\.\COM12）
cserial connect                    # 电脑上仅有 1 个串口时自动选中
cserial connect last               # 自动连接桌面端最近一次使用的设备
cserial connect 303a:1001          # 按 USB VID:PID 匹配唯一设备
cserial connect "CP210"            # 按友好名称或描述关键字模糊匹配
cserial connect COM5 --wait        # 目标尚未插入或端口正被占用时自动等待
```

> **DTR / RTS 安全规则：** `cserial` **绝不**从设备档案中继承 DTR / RTS 电平，启动时两者恒为低电平，防止误复位板卡。若原生 USB CDC 设备需要拉高 DTR 才会吐日志，请显式传 `--dtr`（或在连接后按 `Ctrl+^` 再按 `d` 实时翻转）。

### 交互模式按键说明

在原生 Windows 控制台（Windows Terminal、`conhost`、VS Code 集成终端）下，`cserial` 进入全透明按键透传模式：

- **`Ctrl+C`、`Tab`、方向键、`Esc`、功能键** 全部直接转发给远端设备 —— `Ctrl+C` 用于中断开发板里的 Shell 任务，**不会**退出 `cserial`。
- **`Ctrl+]`** 无条件退出（可通过 `--escape <key>` 自定义）。
- **`Ctrl+^`** 打开 2 秒组合键窗口（传入 `--command-key none` 可完全禁用组合键，将 `0x1E` 透传给设备）：

| 组合键 | 动作 |
|---|---|
| `Ctrl+^` 再按 `b` | 发送 250 ms Line Break 信号 |
| `Ctrl+^` 再按 `d` | 翻转 DTR 电平 |
| `Ctrl+^` 再按 `r` | 翻转 RTS 电平（开启硬件流控时自动忽略） |
| `Ctrl+^` 再按 `c` | 立即重新连接 |
| `Ctrl+^` 再按 `s` | 打印当前连接参数与引脚状态 |
| `Ctrl+^` 再按 `x` | 退出会话 |
| `Ctrl+^` 再按 `?` | 显示按键帮助 |
| `Ctrl+^` 再按 `Ctrl+^` | 向设备发送字面量 `0x1E` 字节 |

### 常用交互参数组合

```powershell
# 针对不回显或需要 CRLF 的 MCU 命令行调整回车/退格映射并开启本地回显
cserial connect COM5 --enter crlf --backspace bs --echo

# 交互调试的同时同步录制到磁盘（text | hex | raw）
cserial connect COM5 --log session.log --log-format text

# 以 16 字节诊断十六进制转储格式查看二进制流
cserial connect COM5 --hex

# 在串口上运行 vi / htop / menuconfig 等全屏 TUI 时显式放行原始 VT 序列
cserial connect COM5 --vt raw

# 拔线后不自动等待重连，直接以退出码 5 退出
cserial connect COM5 --no-reconnect
```

默认输出净化策略为 **`--vt safe`**（控制台与管道下放行 SGR 颜色、光标移动与行编辑，拦截 OSC 52 剪贴板/标题改写、备用屏幕、RIS 复位、DA/XTWINOPS 等危险转义序列）；重定向输出到磁盘文件时自动切换为 **`--vt raw`**，保证字节级精确捕获。

### 非交互流模式与脚本自动化

当 `stdin` 是管道或文件时，`cserial` 自动进入带背压保护的非交互流模式：

```powershell
# 从文件发送指令，打印设备回包，接收空闲 1 秒后自动退出
type cmds.txt | cserial connect COM5 --idle-exit 1000

# 精确抓取 5 秒原始二进制数据到文件
cserial connect COM5 --duration 5000 > capture.bin

# 仅 Windows PowerShell 5.1 需要：通过管道发送非 ASCII 中文前先设置 UTF-8
# （PowerShell 7+ 已默认 UTF-8）
[Console]::OutputEncoding = $OutputEncoding = [Text.UTF8Encoding]::new($false)
"version`r`n" | cserial connect COM5
```

> **Git Bash / mintty 提示：** Git Bash 默认终端 `mintty` 给原生 Windows 控制台程序传入的是管道，因此 `cserial` 在其中会自动以流模式运行。需要交互式终端请使用 **Windows Terminal**、`conhost`、VS Code 集成终端，或在 Git Bash 中加前缀 `winpty cserial ...`。

### 退出码速查

| 退出码 | 含义 |
|---|---|
| `0` | 正常结束（退出键、流传输完成、`--duration` 到期、`ls`、`--help`/`--version`） |
| `1` | 意外运行时错误 |
| `2` | 命令行参数语法错误或参数冲突 |
| `3` | 目标不存在、匹配有歧义、无可用端口，或 `--wait-timeout` 超时 |
| `4` | 串口被其他程序占用或拒绝访问 |
| `5` | 设备拔出、重连超时，或流模式下仍有未发送完的 stdin 字节 |
| `6` | 无效串口配置（例如波特率超出范围） |
| `130` | 被外部中断（`Ctrl+Break`、控制台关闭或流模式下的 `Ctrl+C`） |

---

## 第二部分：串口网络转发

打开桌面端右侧工具抽屉中的 **网络转发（Network Forwarding）** 面板，即可把当前已打开的串口以 TCP / UDP 方式实时暴露给远端程序，同时在 Ching Serials 窗口里继续同步观察日志与波形。

![串口网络转发面板：运行中的 TCP :41234 双向桥接与实时波形](../../assets/network-forwarding.png)

### 三种转发模式对比

| 模式 | 方向选项 | 典型用途 |
|---|---|---|
| **TCP 服务端** | `RX →`（默认只读）或 `⇄`（双向） | 把 Windows 串口暴露给 WSL 2、Linux（`socat`）、SSH 隧道或 Python（`pyserial`）主动连入（默认上限 8 个并发客户端，最高可调至 32）。 |
| **TCP 客户端** | `RX →` 或 `⇄` | 主动把串口流推送到外部日志采集器或测试服务器，内置 `250 ms`～`10 s` 指数退避重连。 |
| **UDP** | `RX →` 或 `⇄` | 低开销数据报转发，支持指定单播目标及被动记录回发对端。 |

每个串口标签页最多可并行运行 **8 条规则**；启动后底栏会出现实时 `⇄ N` 状态徽章，点击即可快速切回面板。

### 实战 1：在 WSL 2 / Linux 中虚拟成 `/tmp/vcom0` 串口

1. 在 Ching Serials 中打开物理串口。
2. 在 **网络转发** 面板点击 **添加规则（Add Rule）**：
   - 模式选 **TCP 服务端**，方向选 **双向（`⇄`）**（只需旁路采集则选默认 **仅串口 → 网络**），绑定地址 `127.0.0.1`，端口填 `41234`（填 `0` 则由系统分配临时端口）。
3. 点击 **启动（Start）**，随后点击规则卡片上的 **复制 Linux 命令** 图标。
4. 在 WSL 2（镜像网络模式）或已建好隧道的 Linux 中执行复制出来的 `socat` 命令：
   ```bash
   socat pty,link=/tmp/vcom0,raw,echo=0 tcp:127.0.0.1:41234
   ```
5. 此后任意 Linux 串口工具（`minicom`、`screen`、`picocom`、`pyserial` 或你的 C/C++ 测试程序）都可以直接打开 `/tmp/vcom0`。

> **WSL 2 NAT 模式说明：** 若你的 WSL 2 处于默认 NAT 网络模式导致 `127.0.0.1` 无法直连宿主机，推荐使用下方 **SSH 反向隧道**，或绑定 Windows 的 WSL 虚拟网卡 IP（绑定非回环地址时软件会弹出局域网安全确认提示）。

### 实战 2：通过 SSH 反向隧道分享给远端 Linux 构建机

1. 在 Windows 端启动回环 **TCP 服务端** 规则（`127.0.0.1:41234`）。
2. 复制并执行 **SSH Reverse** 命令：
   ```powershell
   ssh -R 41234:127.0.0.1:41234 user@linux-host
   ```
3. 在远端 Linux 上直接运行 `socat pty,link=/tmp/vcom0,raw,echo=0 tcp:127.0.0.1:41234` 或使用 `pyserial` 连接 `127.0.0.1:41234`。

### 实战 3：用 Python（`pyserial`）直接读写

```python
import serial

with serial.serial_for_url("socket://127.0.0.1:41234", timeout=2) as ser:
    ser.write(b"AT+GMR\r\n")
    print(ser.read(128).decode("utf-8", errors="replace"))
```

### 烧录保活与安全保护

- **拔插与烧录不断线**：物理 USB 拔插、按 `F5` 释放或 MCP 执行 `release_for_flash` 期间，已连入的网络客户端保持不断开；串口离线期间远端写入会被安全抑制，重连后无缝恢复。
- **序列运行期写入互斥**：当本标签页正在执行交互式或 MCP `Send + Expect` 序列时，网络侧入站写入自动暂停，防止远端并发写入干扰断言步骤。
- **局域网暴露确认**：绑定 `0.0.0.0`、`::` 或局域网网卡地址前会强制弹出安全确认，避免误将硬件串口暴露给不可信网络。

---

### 继续阅读

- **上一篇：** [3. AI 代理（MCP）联调指南](ai-mcp-guide.md)
- **目录：** [用户手册总览](README.md)
- **下一篇：** [5. 常见问题与排障速查](troubleshooting.md)
