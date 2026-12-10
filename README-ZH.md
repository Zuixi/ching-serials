<div align="center">

<img src="docs/assets/logo.png" width="96" height="96" alt="Ching Serials Logo" />

# Ching Serials

**面向嵌入式工程师与 AI 辅助硬件调试的现代化 Windows 串口工作台。**

[![Latest Release](https://img.shields.io/github/v/release/Zuixi/ching-serials?include_prereleases&style=flat-square&color=15803d&label=Release)](https://github.com/Zuixi/ching-serials/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-0078D4?style=flat-square&logo=windows&logoColor=white)](https://github.com/Zuixi/ching-serials/releases/latest)
[![CI](https://img.shields.io/github/actions/workflow/status/Zuixi/ching-serials/ci.yml?branch=main&style=flat-square&label=CI)](https://github.com/Zuixi/ching-serials/actions/workflows/ci.yml)
[![MCP Ready](https://img.shields.io/badge/MCP-8%20Tools%20%C2%B7%20stdio%20%2F%20HTTP-7c3aed?style=flat-square)](#ai-代理接入)
[![License: MIT](https://img.shields.io/badge/License-MIT-3b82f6?style=flat-square)](LICENSE)

[English](README.md) · [下载上手](#下载与快速上手) · [用户手册](docs/guide/zh-CN/README.md) · [核心功能](#核心功能) · [Modbus RTU](#modbus-rtu-主站与实时帧解码) · [命令行 (`cserial`)](#命令行伴侣) · [AI / MCP](#ai-代理接入) · [网络转发](#串口网络转发) · [快捷键](#快捷键) · [源码构建](#从源码构建)

<br />

<img src="docs/assets/workbench-hero.gif" alt="Ching Serials — 实时工作台演示：多串口标签页、Win2D DirectWrite ANSI 彩色日志、ScottPlot 5 实时波形、无损 HEX+ASCII 视图切换、Modbus RTU 实时解码、Send+Expect 指令序列运行器与双口被动总线监听" width="100%" />

*基于内置虚拟串口（`DEMO-LOOPBACK` 与 `DEMO-BUS`）实录 —— 多串口标签页、GPU 加速 Win2D DirectWrite 日志视口、离线程 ScottPlot 5 实时波形、Text / HEX+ASCII 无损切换、Modbus RTU 帧解码、`Send + Expect` 指令序列与双串口被动总线监听。*

</div>

---

## 为什么选择 Ching Serials

老牌串口助手往往停留在 WinForms 时代，界面拥挤、高波特率易卡死甚至夹带广告；而现代命令行终端面向 Shell 交互，不适合字节级硬件协议调试。**Ching Serials** 定位于原生 Windows 11 仪器级桌面工作台：

- **高速稳定、热插拔不崩溃** —— 基于 Win32 `CfgMgr32`/`SetupAPI` 毫秒级枚举串口（不依赖缓慢的 WMI），插拔实时刷新，USB 转串口换口号重连仍可按设备指纹自动识别；配备 GPU 加速 **Win2D DirectWrite** 虚拟日志视口（`< 1 ms` 帧绘制），921600+ 波特率高流量下内存有界不卡顿。
- **原始帧无损视图** —— 随时在 **Text**、**HEX**、**HEX+ASCII** 以及 **UTF-8 / GBK / GB18030 / ASCII** 间无损切换，历史记录不丢字；支持任意跨行文本选择与 `Alt+Drag` 矩形列块选择；DTR / RTS 严格由用户显式控制，连接 ESP32 / Arduino 等开发板不会意外触发复位。
- **内置常用实验室工具** —— 多串口标签页、多通道实时波形绘制、**Modbus RTU 主站与实时 `t3.5` 帧解码器**、纯被动双串口总线监听、交互式 `Send + Expect` 指令序列运行器、右侧常驻**活动栏（Activity Rail）**与全局**命令面板（`Ctrl+Shift+P`）**，一站式集成在同一窗口。
- **原生面向 AI、命令行与跨系统联调** —— 随附安全优先的 **MCP Server**（`ChingSerials.Mcp.exe`），可直接接入 Claude Code、Cursor、VS Code 与 WSL 2；附带独立 **`cserial.exe`** 串口命令行终端，支持交互透传与管道流模式；内置 **TCP / UDP 串口网络转发**，一键复制 `socat`、`ssh -R` 与 `pyserial` 命令。
- **零安装门槛** —— 自包含 `win-x64` 便携压缩包与按用户安装包，无需预装 `.NET` 运行时、无需管理员权限，支持 `portable.txt` 全便携目录存储。

---

## 下载与快速上手

> **系统要求：** Windows 10（1809 / 17763 及以上）或 Windows 11，**x64**。所有运行时已内置打包。

| 分发形式 | 适用场景 | 使用方式 |
|---|---|---|
| **便携版 ZIP**<br>`ChingSerials-*-win-x64-portable.zip` | 解压即用、U 盘随身携带、隔离环境 | 前往 [GitHub Releases 下载](https://github.com/Zuixi/ching-serials/releases/latest)，解压后直接运行 `ChingSerials.App.exe`。 |
| **按用户安装包**<br>`ChingSerials-*-win-x64-setup.exe` | 开始菜单快捷方式、可选将 `cserial` 加入 `PATH`、标准升级与卸载 | 前往 [GitHub Releases 下载](https://github.com/Zuixi/ching-serials/releases/latest) 并运行安装程序，无需管理员权限。 |

### 免硬件立即体验

手边暂时没有开发板？点击欢迎页的 **体验演示（Try Demo）**（或通过 `--demo` 参数启动）即可打开虚拟回环串口；也可按 `Ctrl+Shift+T` 打开总线监听标签页并开启 **Demo Bus**，实时体验双通道 `HOST ↔ MCU` 总线抓包。

```powershell
.\ChingSerials.App.exe --demo
```

### 便携模式（Portable Mode）

在 `ChingSerials.App.exe` 同级目录新建一个名为 `portable.txt` 的空文件。程序将自动把全部配置、设备档案、快捷指令、测试序列、转发规则与录制文件保存在同级 `data/` 目录中，不再写入 `%LOCALAPPDATA%\ChingSerials`。

<details>
<summary><strong>Windows SmartScreen 提示与 SHA-256 校验说明</strong></summary>

当前开源发布构建尚未进行商业代码签名。若首次运行弹出 Windows Defender SmartScreen 提示，建议先对照 Release 页面中的 `SHA256SUMS.txt` 校验文件哈希，确认一致后点击 **更多信息 → 仍要运行**：

```powershell
Get-FileHash .\ChingSerials-*-win-x64-portable.zip -Algorithm SHA256
Get-Content .\SHA256SUMS.txt
```

</details>

### 新手指南与使用手册

第一次使用，或想查阅单片机波形代码、接线示意与进阶玩法？请直接查阅完整的 **[用户手册](docs/guide/zh-CN/README.md)**：

- **[1. 新手 5 分钟上手](docs/guide/zh-CN/getting-started.md)** —— 安装与便携目录结构、安全连接第一块开发板、DTR/RTS 保护、Text/HEX 无损视图与流式录盘。
- **[2. 进阶调试工具实战](docs/guide/zh-CN/workbench-tools.md)** —— 实时波形单片机代码片段（C / Arduino / Python / JustFloat）、双口被动监听接线图、SSCOM `.ini` 导入、自动应答与 `Send + Expect` 序列。
- **[3. AI 代理（MCP）联调指南](docs/guide/zh-CN/ai-mcp-guide.md)** —— Claude Code / Cursor / VS Code / WSL 2 / SSH 接入步骤、自动释放烧录重连闭环与 `--headless` 无头模式。
- **[4. 命令行 `cserial` 与网络转发](docs/guide/zh-CN/cli-and-forwarding.md)** —— 终端透传快捷键、脚本管道自动化，以及 WSL 2 / Linux `socat` 与 `ssh -R` 联调实战。
- **[5. 常见问题与排障速查](docs/guide/zh-CN/troubleshooting.md)** —— 端口占用、USB-CDC 连上无输出、乱码排查、波形空白、SmartScreen 校验与崩溃日志定位。

---

## 核心功能

### 日常串口调试工作台

| 模块 | 核心能力 |
|---|---|
| **串口发现与配置** | 纯 Win32 `CfgMgr32`/`SetupAPI` 毫秒级枚举，完整显示 USB VID/PID、序列号与驱动信息；插拔自动刷新；按设备自动记忆串口参数；顶栏紧凑参数胶囊（`115200 · 8N1`）按需展开自定义波特率、数据/校验/停止位、流控、手动 DTR/RTS 与线路状态灯；`F5` 一键打开/释放端口，方便外部烧录固件。 |
| **接收视图** | GPU 加速 **Win2D DirectWrite** 虚拟日志画布（`< 1 ms` 绘制）；原始字节缓冲支撑 **Text / HEX / HEX+ASCII** 无损切换（零重投影显示切换与 `O(1)` HEX 排版）；支持 **UTF-8 / GBK / GB18030 / ASCII** 编码、ANSI SGR 彩色解析、任意跨行及 `Alt+Drag` 列块选择、智能自动分帧、`Ctrl+F` 悬浮搜索高亮、时间戳、收发分色计数、清晰区分实时/暂停状态的滚动控制与高吞吐内存保护。 |
| **发送与辅助自动化** | 支持文本、HEX 与混合转义输入；按设备自动记忆发送行尾（`\r`、`\n`、`\r\n`、无）；持久化可搜索发送历史；右侧常驻**活动栏**（带后台任务状态绿点）与 `Ctrl+Shift+P` **命令面板**；可分组**快捷指令集**（支持 `Ctrl+1..9` 快捷键与 SSCOM `.ini` 导入）；**定时发送**；默认关闭且带冷却/限流保护的**自动应答**；内置 **9 种校验算法**（`CRC-16/MODBUS`、`CRC-16/CCITT`、`CRC-32/ISO-HDLC`、`CRC-8/SMBUS`、`XOR-8`、`SUM-8`、`LRC-8`、`Fletcher-16`、`Adler-32`）。 |
| **录制、菜单与自动更新** | 面向长时烤机测试的**边收边存流式录制**；支持 `.txt`、`.csv` 与原始 `.bin` 导出；标题栏 Windows Terminal 风格统一全局菜单（`∨`）；基于静态清单的自动更新检测（**设置 → 关于与更新**），支持不阻塞串口日志的流式进度条与 SHA-256 强制校验（安装版一键静默升级并重启，便携版下载 ZIP 并定位目录）；原生 Windows 11 深/浅色主题；**简体中文 / English** 实时切换；多开窗口原子持久化写入，互不覆盖。 |

---

### 多串口标签页与实时波形绘制

在 Windows 11 原生标题栏标签页中同时并行调试多个串口（`Ctrl+T`）：跨标签页自动标注端口占用冲突并支持一键跳转至持有标签页，设置变更跨标签页实时同步，活跃会话关闭前自动提醒防误触。

按 `Alt+W`（或切换 **日志 / 分栏 / 波形**）即可在查看日志的同时观察实时数值波形：

- **离线程 ScottPlot 5 渲染引擎** —— 波形光栅化、缩放平移与十字游标计算全部移出 UI 线程，高频率数据流下拖动分栏、切换标签页与滚轮交互依然丝滑流畅。
- **每通道独立 Y 轴** —— 支持按通道聚焦量程、一键显隐、内联重命名、十字游标精确读数以及 **CSV / PNG** 一键导出。
- **内置 3 种协议解析器** —— **CSV / FireWater**（支持前缀过滤）、**Key=Value / 自定义正则**，以及带帧尾自动重同步的二进制 **VOFA+ JustFloat**（`00 00 80 7F`）。

---

### 纯被动双串口总线监听

使用两个 USB 转串口模块并联监听 TX / RX 线路时，按 `Ctrl+Shift+T` 打开专用的总线监听标签页：

<img src="docs/assets/bus-monitor.png" alt="Ching Serials — 纯被动双串口总线监听" width="100%" />

- **绝对零干扰** —— 严格只读监听模式确保零 TX 写入，并强制锁定关闭 DTR / RTS 与硬件流控，绝不干扰被测通信总线。
- **按到达顺序双路合流** —— 以时间轴交错呈现双路通信帧，支持自定义通道别名（如 `HOST` / `MCU`）、`All / A / B` 快速过滤、单路掉线独立重连、总线波形实时绘制、内置纯被动 **Modbus RTU 帧解码抽屉**与 `.txt` / `.csv` 导出。

---

### Modbus RTU 主站与实时帧解码

点击右侧活动栏的 **Modbus RTU** 图标，无需切换外部工具即可在同一窗口完成工业传感器、PLC 与 RS-485 从站调试：

<img src="docs/assets/modbus-rtu.png" alt="Ching Serials — Modbus RTU 主站与实时 t3.5 帧解码器、HEX 原始日志及波形联动" width="100%" />

- **主站读写与周期轮询** —— 完整支持标准公共功能码（`FC01`–`FC06`、`FC0F`、`FC10`）单次读写与定时轮询，支持广播写（`Slave ID = 0`）；寄存器表格支持 `UInt16`、`Int16`、`Hex16`、`Binary16`、`UInt32`、`Int32` 及 IEEE-754 `Float32` 解析，并提供 `ABCD` / `CDAB` / `BADC` / `DCBA` 字节序切换。
- **独立 `t3.5` 分帧与实时帧解码** —— 直接在显示分帧前旁路原始字节流，结合波特率自适应 `t3.5` 静默间隔与 CRC-16 提前切包，即使在 Text 视图下或数据包含 `0x0A` 字节也绝不拆错帧。
- **跨模块安全仲裁与总线被动解码** —— 主动轮询与读写统一纳入工作区 TX 仲裁（与指令序列、网络转发、MCP 互斥且人类优先）；同时作为纯被动解码抽屉无缝集成至双串口总线监听标签页（`CH-A` / `CH-B`）。

---

### 交互式 `Send + Expect` 指令序列运行器

在右侧停靠的 **指令序列** 面板中编排上电自检、AT 握手流程与回归验证步骤：

<img src="docs/assets/sequence-runner.png" alt="Ching Serials — 交互式 Send + Expect 指令序列运行器" width="100%" />

- **声明式收发断言** —— 串联 `发送 → 等待期望响应 → 延时` 步骤，支持子串、正则与 HEX 匹配、失败重试、循环执行与单步调试。
- **防竞态匹配与实时状态徽章** —— 发送前先武装接收匹配器避免竞态漏帧，每步实时展示 `PASS (ms)` / `WAIT` / `TIMEOUT` 状态胶囊。
- **完善互斥保护** —— 序列运行期间自动锁定手动发送、自动应答与网络转发入站写入；支持从已有快捷指令分组一键导入生成序列。

---

## 命令行伴侣

`cserial.exe` 是与 `ChingSerials.App.exe`、`ChingSerials.Mcp.exe` 同目录发布的独立控制台工具，面向嵌入式 Shell 与自动化脚本场景：按键逐字节透传（`Ctrl+C`、`Tab` 与方向键直达设备）、默认安全过滤不可信终端转义序列、USB 重新枚举自动重连，且绝不会拉起 GUI 或改写配置文件。

```powershell
# 发现串口
cserial ls                         # 人类可读表格
cserial ls --json                  # 机器可读 JSON
cserial ls --watch                 # 持续监听热插拔到达/移除事件

# 交互式透传连接（存在已保存的设备档案时以只读方式自动复用参数）
cserial connect COM5 -b 115200     # 指定 COM 口
cserial connect                    # 仅存在一个串口时自动选中
cserial connect last               # 连接 settings.json 中记录的上一台设备
cserial connect 303a:1001          # 按 VID:PID 匹配唯一 USB 设备

# 脚本管道与录制
type cmds.txt | cserial connect COM5                       # 流模式（发送完毕且接收空闲后自动退出）
cserial connect COM5 > rx.bin                              # 字节级精确二进制捕获
cserial connect COM5 --log session.txt --log-format text   # 交互调试同时录制会话日志
```

- **原生终端透传体验** —— `Ctrl+C`、`Tab`、方向键及常规按键直接发送至设备（`Ctrl+C` 不会中断 CLI）。使用 `Ctrl+]` 无条件退出；按 `Ctrl+^` 开启 2 秒组合键窗口（`b` 发送 250 ms Break、`d` 切换 DTR、`r` 切换 RTS、`c` 重连、`s` 状态、`x` 退出、`?` 帮助、`Ctrl+^ Ctrl+^` 发送字面量 `0x1E`；传入 `--command-key none` 可禁用组合键）。
- **输出安全净化（`--vt`）** —— 输出到控制台或管道时默认 `--vt safe`（放行 SGR 颜色、光标移动与行编辑，拦截 OSC 52 剪贴板/标题写入、备用屏幕、RIS 终端复位、DA/XTWINOPS、鼠标/焦点上报与 C1 控制符）。重定向到磁盘文件时自动切换 `--vt raw` 保证字节精确；运行 `htop` / `vi` 等全屏 TUI 时可显式指定 `--vt raw`，`--hex` 则输出 16 字节诊断十六进制转储。

<details>
<summary><strong>流模式、Git Bash / PowerShell 注意事项、退出码与加入 PATH 说明</strong></summary>

**流模式与终端兼容性** —— 当 stdin 非 Windows 控制台（管道、文件或 Git Bash / mintty）时，`cserial` 自动进入带背压的非交互流模式（`--idle-exit <ms>` 默认 `1000`，`--duration <ms>` 限定采集时长）。若重连超时或设备拔出时仍有 stdin 字节未发送，将打印 `error: <n> bytes could not be sent.` 并以退出码 `5` 结束。需要交互式终端请使用 Windows Terminal、`conhost`、VS Code 集成终端或 `winpty`。在 Windows PowerShell 5.1 中通过管道发送非 ASCII 文本前请先设置 UTF-8（PowerShell 7+ 已默认 UTF-8）：

```powershell
[Console]::OutputEncoding = $OutputEncoding = [Text.UTF8Encoding]::new($false)
"version`r`n" | cserial connect COM5
```

**退出码**

| 代码 | 含义 |
|---|---|
| `0` | 正常结束（退出键、流结束、`--duration` 到期、`ls`、`--help`/`--version`） |
| `1` | 意外失败 |
| `2` | 用法/语法错误或参数冲突 |
| `3` | 目标不存在、有歧义或为空，或 `--wait-timeout` 到期 |
| `4` | 串口被占用或拒绝访问 |
| `5` | 设备移除、重连超时，或 stdin 字节未发送完 |
| `6` | 串口配置无效 |
| `130` | 被中断（`Ctrl+Break`、控制台关闭或流模式 `Ctrl+C`） |

**将 `cserial` 加入 PATH** —— 便携版用户可直接按路径调用 `cserial.exe` 或手动添加目录。安装包提供默认未勾选的 **“Add cserial to PATH”** 可选任务（静默安装 `/SILENT /TASKS="addtopath"`，升级 `/MERGETASKS="addtopath"`），卸载时仅清理自身写入的安装目录条目。

</details>

---

## AI 代理接入

Ching Serials 随主程序附带 `ChingSerials.Mcp.exe` —— 原生 **Model Context Protocol（MCP）** 服务端，让 AI 编程助手与你并肩调试硬件：自动分析启动日志、探测 AT / CLI 命令行、运行验证序列、读取波形统计，甚至配合外部烧录器完成自动释放与重连。

> **默认零副作用：** 在你前往 **设置 → AI 与 MCP** 主动开启之前，MCP 功能**完全关闭** —— 不启动后台服务、不创建管道、不监听端口，主界面也不会出现任何多余徽章或提示；相关配置独立保存在 `mcp.json` 中。

### 快速接入

1. 打开 **设置 → AI 与 MCP**（`Ctrl+,`），启用 **AI / MCP 访问**，并按需勾选允许的能力范围。
2. 将位于 `ChingSerials.App.exe` 同目录的 `ChingSerials.Mcp.exe` 配置到你的 AI 客户端（也可直接在设置页一键复制已填好路径的配置片段）：

<table>
<tr>
<td width="50%" valign="top">

**Claude Code**
```powershell
claude mcp add ching-serials -- "C:\path\to\ChingSerials.Mcp.exe"
```

**Cursor**（`.cursor/mcp.json`）
```json
{
  "mcpServers": {
    "ching-serials": {
      "command": "C:\\path\\to\\ChingSerials.Mcp.exe"
    }
  }
}
```

</td>
<td width="50%" valign="top">

**VS Code**（`.vscode/mcp.json`）
```json
{
  "servers": {
    "ching-serials": {
      "type": "stdio",
      "command": "C:\\path\\to\\ChingSerials.Mcp.exe"
    }
  }
}
```

**WSL 2**
```json
{
  "mcpServers": {
    "ching-serials": {
      "command": "/mnt/c/path/to/ChingSerials.Mcp.exe"
    }
  }
}
```

</td>
</tr>
</table>

<details>
<summary><strong>无头命令行模式（--headless）与远程 SSH / Streamable HTTP</strong></summary>

**无头模式（无需 GUI）** —— 在 CI 或纯终端环境中直接通过 `stdio` 提供同一套 8 个 MCP 工具（所有写与硬件控制权限默认关闭，需显式开启）：

```powershell
# 仅对指定串口提供只读访问
.\ChingSerials.Mcp.exe --headless --port COM5 --baud 115200

# 显式授权对 COM5 的写入与端口/引脚控制能力
.\ChingSerials.Mcp.exe --headless --port COM5 --baud 115200 --allow-write --allow-hw-control
```

**远程服务器 / 局域网 / 容器代理（Streamable HTTP）** —— 在 **设置 → AI 与 MCP** 中按需开启 **Streamable HTTP**（默认仅监听本机回环 `http://127.0.0.1:11228/mcp`，并支持经确认开启局域网 `0.0.0.0` 直连；内置 Windows DPAPI 加密 Bearer Token 与严格 `Origin`/`Host` 校验）。在非局域网或不信任网络中，请保持仅本机并通过 SSH 反向隧道安全转发至远端主机：

```powershell
ssh -N -R 127.0.0.1:11228:127.0.0.1:11228 <user>@<server>
```

</details>

### 提供的工具、资源与提示词

| 工具 | 权限类别 | 说明 |
|---|---|---|
| `serial_discover` | 只读 | 枚举串口与设备指纹、已打开标签页、线路状态与当前 MCP 授权策略。 |
| `serial_read` | 只读 | 基于 `since_seq` / `next_seq` 增量读取接收帧，支持正则等待与空闲稳定等待，告别轮询。 |
| `serial_waveform_summary` | 只读 | 返回当前活跃波形各通道的最小值、最大值、均值与最新采样值。 |
| `serial_send` | 写入 | 发送文本、HEX 或混合负载，并可选附带单步期望响应等待。 |
| `serial_run_sequence` | 写入 | 运行已保存或内联的 `Send + Expect` 测试序列，支持重试与逐步进度通知。 |
| `serial_connection` | 硬件控制 | 打开、关闭端口，或调用 `release_for_flash` 将端口移交外部烧录器（`esptool` / `pyocd` / `STM32CubeProgrammer`），烧录完成后通过 `reconnect` 按设备指纹等待重连。 |
| `serial_control_pins` | 硬件控制 | 控制 DTR / RTS 电平、触发复位脉冲或发送 Line Break 信号。 |
| `serial_log` | 写入 / 录制 | 在日志流中插入 `[MCP]` 里程碑标记，或在本地 `captures/` 沙箱内启停文件录制。 |

同时提供实时 MCP **Resources**（`serial://ports`、`serial://sessions`、`serial://sessions/{tabId}/recent`）与内置诊断 **Prompts**（`diagnose_boot_log`、`analyze_hex_protocol`）。

### 安全设计

- **按标签页授权与细粒度能力隔离** —— 读取、发送、硬件控制与录制彼此独立开关；按标签页模式下需手动点亮顶栏 `MCP` 徽章方可访问（关闭标签页自动收回，不持久化）。
- **人类永远优先** —— 手动输入、断开连接或点击底栏 **紧急暂停（Pause）** 会立即抢占并取消在途 AI 操作；总线监听标签页始终强制只读。
- **按需拉起与不可信数据隔离** —— IDE 启动时的 `initialize` 与 `tools/list` 由中继本地即时应答，不会拉起 GUI 窗口；所有设备输出均标注 `device_untrusted`，防范固件日志中的提示词注入风险。

---

## 串口网络转发

通过右侧停靠的 **网络转发** 面板，把任意 Windows 串口会话实时共享给 **Linux**、**WSL 2**、**CI 流水线**或本地 Python 脚本：

<img src="docs/assets/network-forwarding.png" alt="Ching Serials — 串口网络转发与实时波形联调" width="100%" />

- **支持 TCP 服务端、TCP 客户端与 UDP** —— 单标签页可并行配置多条规则，支持仅外发（`RX →`）或双向透传（`⇄`），内置有界队列与底栏实时状态徽章（`⇄ 1`）。
- **一键复制 Linux / WSL 2 互操作命令** —— 规则启动后可直接复制对应命令：
  ```bash
  # 在 Linux / WSL 2 中把 Windows 串口映射为虚拟 /tmp/vcom0 串口设备
  socat pty,link=/tmp/vcom0,raw,echo=0 tcp:127.0.0.1:41234

  # 通过 SSH 反向转发给远端 Linux 构建机
  ssh -R 41234:127.0.0.1:41234 user@linux-host

  # 在 Python 中通过 pyserial 直接读写
  python3 -c "import serial; s = serial.serial_for_url('socket://127.0.0.1:41234'); print(s.read(64))"
  ```
- **拔插保活与安全防线** —— USB 设备拔插或烧录期间远端 TCP 连接保持不断；绑定非回环局域网地址前需二次确认；交互式或 MCP 序列运行期间自动暂停远端入站写入。

---

## 快捷键

| 分类 | 快捷键 | 功能 |
|---|---|---|
| **标签页与窗口** | `Ctrl+T` / `Ctrl+Shift+T` | 新建串口标签页 / 新建纯被动总线监听标签页 |
| | `Ctrl+Shift+N` | 新建 Ching Serials 独立窗口 |
| | `Ctrl+W` | 关闭当前标签页 |
| | `Ctrl+Tab` / `Ctrl+Shift+Tab` | 切换至下一个 / 上一个标签页 |
| **连接与视图** | `F5` | 打开 / 关闭（释放）当前串口 |
| | `Ctrl+K` | 聚焦串口选择下拉框 |
| | `Ctrl+Shift+P` | 打开全局命令面板（搜索命令、工具面板或快捷指令） |
| | `Alt+W` | 循环切换主区视图（`日志` → `分栏` → `波形`） |
| | `Ctrl+F` | 搜索与过滤接收日志 |
| | `Ctrl+P` | 暂停 / 恢复自动滚动 |
| | `Ctrl+L` | 清空接收区显示 |
| | `Alt+Drag` | 在接收视口中进行矩形列块选择（适用于 `HEX` / `HEX+ASCII`） |
| **发送与设置** | `Ctrl+E` | 聚焦发送输入框（`Enter` 发送，`Shift+Enter` 换行） |
| | `Alt+C` | 向设备发送 `Ctrl+C`（`0x03`）中断字节 |
| | `Ctrl+1` … `Ctrl+9` | 快速触发快捷指令槽位 1–9 |
| | `Ctrl+,` / `F1` | 打开应用设置 / 查看快捷键帮助 |

---

## 技术栈与架构

| 层次 | 选型 |
|---|---|
| **运行时与语言** | .NET 11，C#（开启 Nullable 与严格分析器） |
| **桌面 UI** | WinUI 3（Windows App SDK），免打包自包含部署 |
| **日志视口** | [Win2D](https://github.com/microsoft/Win2D)（`Microsoft.Graphics.Win2D`，GPU 加速 Direct2D / DirectWrite 虚拟画布） |
| **串口引擎** | [RJCP.SerialPortStream](https://github.com/jcurl/RJCP.DLL.SerialPortStream) + Win32 `CfgMgr32`/`SetupAPI`（`CsWin32`） |
| **实时波形** | [ScottPlot 5](https://scottplot.net/) + SkiaSharp（离线程渲染工作器） |
| **MVVM 与 DI** | CommunityToolkit.Mvvm、Microsoft.Extensions.DependencyInjection |
| **MCP 协议** | [ModelContextProtocol C# SDK](https://github.com/modelcontextprotocol/csharp-sdk)（`stdio` 中继 + 按需开启的 Streamable HTTP） |
| **自动化测试** | xUnit + [com0com](https://com0com.sourceforge.net/) 虚拟串口对 |

Ching Serials 将零 UI 依赖的核心领域库（`ChingSerials.Core`）、薄层 WinUI 3 桌面工作台（`ChingSerials.App`）、独立命令行终端（`cserial.exe`）与 MCP 伴随程序（`ChingSerials.Mcp.exe`）清晰解耦。完整架构说明见 [docs/architecture.md](docs/architecture.md)，关键设计决策见 [docs/adr/README.md](docs/adr/README.md)。

---

## 从源码构建

<details>
<summary><strong>环境要求与构建 / 验证命令（Windows x64 + .NET 11 SDK）</strong></summary>

1. 在 Windows 10/11 上安装 [.NET 11 SDK (x64)](https://dotnet.microsoft.com/download/dotnet/11.0)。
2. 运行统一质量门禁与构建脚本：

```powershell
# 环境自检（.NET 11 SDK、Git Hooks、可选 com0com 虚拟串口）
pwsh scripts/verify.ps1 -Doctor

# 快速门禁（文档链接检查、CPM、代码格式、Release x64 编译、核心与零副作用测试）
pwsh scripts/verify.ps1 -Fast

# 完整门禁（含集成测试、MCP 协议测试、App 测试与 WinUI 3 自包含发布冒烟检查）
pwsh scripts/verify.ps1 -Full

# 打包 win-x64 便携版 ZIP 与 SHA256SUMS.txt（产物输出至 dist/）
pwsh scripts/verify.ps1 -Release -Version 1.0.0
```

Inno Setup 安装包打包方式详见 [packaging/README.md](packaging/README.md)。

</details>

---

## 路线图

- [x] 核心串口引擎（Win32 `CfgMgr32` 热插拔、`SerialPortStream`、原始帧缓冲、智能分帧、Text/HEX/HEX+ASCII、UTF-8/GBK/GB18030、ANSI SGR）
- [x] 日常调试工作台（快捷指令、定时发送、自动应答、9 种校验算法、流式录制与导出、便携模式、中英双语界面）
- [x] 标题栏多串口标签页、离线程 ScottPlot 5 实时波形绘制、纯被动双串口总线监听、交互式 `Send + Expect` 指令序列运行器
- [x] 双传输 MCP Server（`stdio` 中继、`--headless`、默认回环 + 可确认开启局域网的 Streamable HTTP）与串口网络转发（`TCP` / `UDP`）
- [x] 独立 `cserial.exe` 命令行伴侣（原生终端透传、`Ctrl+]` 退出、`Ctrl+^` 组合键、`--vt safe` 输出净化、`ls` 枚举、流模式与安装包可选 PATH 任务）
- [x] 基于静态清单的自动更新检测与验证下载（**设置 → 关于与更新** 非阻塞下载进度条、SHA-256 强制校验、安装版静默升级与便携版 ZIP 引导）以及标题栏统一全局菜单（`∨`、`Ctrl+Shift+N`）
- [x] GPU 加速 Win2D DirectWrite 虚拟日志视口、现代化右侧活动栏与命令面板（`Ctrl+Shift+P`）、冷启动与首连性能优化，以及 **Modbus RTU 主站与实时 `t3.5` 帧解码器**（含总线监听被动解码集成）
- [ ] 未来探索方向：沙盒脚本引擎、A-to-B 透明总线桥接

---

## 参与贡献与致谢

欢迎提交 Issue 与 Pull Request —— 大规模改动前请先开 Issue 对齐范围。使用 AI 辅助开发前请先阅读 [AGENTS.md](AGENTS.md)，了解已确定的架构约束与验证门禁。

本项目站在以下成熟开源项目的肩膀上（完整署名见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)）：

- **[Comrade](https://github.com/antoniovazquezblanco/Comrade)**（MIT）—— WinUI 3 分层架构、热插拔设备身份识别与自包含部署参考。
- **[SerialPortStream](https://github.com/jcurl/RJCP.DLL.SerialPortStream)**（Ms-PL）—— 跨驱动高可靠串口通信后端。
- **[COMDBG](https://github.com/wenhuix/COMDBG)**（BSD-3）与 **[diSerial](https://github.com/dsdtech-official/diSerial)**（Apache-2.0）—— 经典串口调试助手交互工作流启发。

## 许可证

基于 [MIT License](LICENSE) 开源。
