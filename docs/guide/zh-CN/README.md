# Ching Serials 用户手册

- **首页：** [返回中文首页](../../../README-ZH.md)
- **语言：** [English](../README.md)

欢迎阅读 **Ching Serials** 使用说明。无论你是第一次接入开发板、调试实时 PID 波形、在命令行操作嵌入式 Shell，还是准备让 AI 编程助手协同调试硬件，都可以从下方按场景直达对应指南。

---

## 按场景查阅

| 指南 | 核心内容 | 适合人群 |
|---|---|---|
| **[1. 新手 5 分钟上手](getting-started.md)** | 安装与便携模式、无硬件体验 Demo 模式、安全打开第一个串口、Text/HEX/编码无损切换、流式录盘与多串口标签页。 | 初次使用与日常串口调试 |
| **[2. 进阶调试工具实战](workbench-tools.md)** | 实时波形绘制（附可直接复制的 C / Arduino / Python 单片机代码）、双口被动总线监听接线方法、导入 SSCOM 快捷指令、自动应答与 `Send + Expect` 指令序列。 | 嵌入式上电调测、传感器调参、协议抓包 |
| **[3. AI 代理（MCP）联调指南](ai-mcp-guide.md)** | 接入 Claude Code / Cursor / VS Code / WSL 2 与远端 SSH 代理、按标签页安全授权、自动化「编译 → 释放烧录 → 重连验证」闭环，以及 `--headless` 无头模式。 | AI 辅助硬件开发与 CI 自动化 |
| **[4. 命令行 `cserial` 与串口网络转发](cli-and-forwarding.md)** | 将 `cserial.exe` 用作原生透传串口终端或管道脚本工具；通过 TCP / UDP 将 Windows 串口桥接给 Linux / WSL 2 / Python（`socat`、`ssh -R`、`pyserial`）。 | 终端重度用户与跨系统联调 |
| **[5. 常见问题与排障速查](troubleshooting.md)** | 串口被占用、USB-CDC 连上没输出、中文/波特率乱码、一连接就复位、波形空白、Git Bash / PowerShell 注意事项、MCP 权限排查与崩溃日志位置。 | 遇到问题快速定位解决 |

---

## 快速定位：三个可执行文件分别用来干什么？

Ching Serials 在同一目录发布三个彼此配合的可执行程序：

| 程序 | 定位 | 适用场景 |
|---|---|---|
| **`ChingSerials.App.exe`** | 原生 WinUI 3 桌面工作台 | 多串口并行调试、HEX 协议分析、实时波形绘图、纯被动双口总线监听、序列自动化与网络转发。 |
| **`cserial.exe`** | 独立命令行终端与流模式 CLI | 嵌入式 Linux / Zephyr / NuttX / RTOS 交互 Shell（`Ctrl+C`、`Tab`、方向键直达设备）、脚本管道与免界面抓包。 |
| **`ChingSerials.Mcp.exe`** | MCP 伴随服务端（`stdio` 中继与 `--headless`） | 填入 Claude Code、Cursor、VS Code 等 AI 客户端配置，让 AI 代理安全地读取日志或协同操作串口。 |

---

## 需要架构与开发者文档？

工程架构、设计规范与架构决策记录（ADR）为英文工程文档：

- [系统架构设计（Architecture）](../../architecture.md)
- [架构决策记录（ADRs）](../../adr/README.md)
- [打包与发布说明（Packaging）](../../../packaging/README.md)
- [贡献与 AI 协作规范（AGENTS.md）](../../../AGENTS.md)
