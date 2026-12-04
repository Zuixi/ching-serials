# Ching Serials（串口调试助手）

[English](README.md)

一款现代化的 **Windows 串口调试工具**：枚举串口、查看串口信息、配置串口参数、发送指令，
并以文本 / 十六进制方式查看接收数据。技术栈：**C# + WinUI 3**。

> **当前状态：v2.1 功能已就绪（`M0`–`M12` 全部落地）。** 标题栏多串口标签页、主区分栏实时波形绘制（`ScottPlot 5`）、纯被动双串口总线监听、交互式 `Send + Expect` 指令序列运行器、零副作用双传输的 **MCP Server（AI 代理接入）**，以及 **串口网络转发（TCP / UDP）**，连同免打包自包含 `win-x64` 便携分发、按用户安装包与可选 `winget` 发布流程均已验证通过，详见下方[路线图](#路线图)。

## 为什么再做一款串口工具？

老牌串口助手大多停留在 WinForms / .NET Framework 4.0 时代，界面拥挤陈旧甚至带广告；而现代终端工具
面向命令行场景，不适合字节级的设备调试。Ching Serials 取其中间：原生 Windows 11 风格的渐进式精简界面，
底层是模块化、高可靠、支持热插拔的串口引擎，并内置嵌入式开发者每天真正常用的功能——Text/HEX/HEX+ASCII
无损切换、智能分包、快捷指令集、搜索过滤、CRC 校验追加、定时发送、流式录制，以及按设备记忆串口配置。

## v2.0 / v2.1 核心功能

- **标题栏多串口标签页（`TabView`）** —— 单窗口并行打开多个独立串口会话，每标签页拥有隔离的 DI 作用域，
  内置跨标签页原子端口租约冲突提示与一键跳转、设置变更跨标签页实时同步，以及活跃任务关闭保护。
- **主区分栏实时波形绘制** —— 支持 **仅文本 / 上下分栏 / 仅波形** 三种视图，基于 `ScottPlot 5`（`SignalXY`）
  实现每通道独立 Y 轴、十字游标读数、缩放/平移与 CSV/PNG 导出，内置 **CSV / FireWater**、**键值正则** 与
  可自动重同步的二进制 **VOFA+ JustFloat**（`00 00 80 7F`）解析器。
- **纯被动双串口总线监听** —— 专用总线监听标签页（`Ctrl+Shift+T`），基于只读传输装饰器
  （`ReadOnlySerialTransportDecorator`，零 TX 写入、强制关闭 DTR/RTS 与流控）实现按到达顺序合流、
  双通道自定义别名（`[CH-A]` / `[CH-B]`）与过滤、`NullFrameStore` 内存零冗余、单槽掉线自动重连以及 `.txt`/`.csv` 导出。
- **交互式指令序列运行器** —— 支持 `Send -> Expect RX -> 延时 / 重试 / 循环 / 单步` 自动化调试，
  采用 `O(1)` 后台通道匹配与先挂门后发送防竞态机制、实时 `PASS (ms)` / `WAIT` / `TIMEOUT` / `RX OVERFLOW`
  状态徽章、一键从快捷指令分组导入，以及与自动应答/周期发送/手动发送的完整双向互斥保护（默认关闭安全模型）。
- **AI 代理接入（MCP，v2.1）** —— 常驻但按需启动的 `stdio` 中继（`ChingSerials.Mcp.exe`）向 Claude Code、Cursor、VS Code、WSL2 等 MCP 客户端提供 8 个工具（`serial_discover`、`serial_connection`、`serial_read`、`serial_send`、`serial_run_sequence`、`serial_waveform_summary`、`serial_control_pins`、`serial_log`）、2 个可订阅资源、2 个提示词与设备内容不可信指引。串口发现/清单类请求由共享目录本地应答，不会启动 GUI；需要 GUI 的调用通过仅限当前用户（`CurrentUserOnly`）的按会话命名管道与主/备选举完成。可选的仅回环 **Streamable HTTP** 端点（`127.0.0.1:11228/mcp`，DPAPI 保护 Bearer Token、`Origin`/`Host` 校验）供远程 SSH/容器代理使用；`--headless` 无需 GUI 即可运行同一套工具。安全模型：默认关闭、`mcp.json` 与 `settings.json` 隔离、串口发送冲突时用户永远优先、紧急暂停立即取消在途操作、写操作需显式授权，`release_for_flash` 可将端口交给外部烧录器并在 USB 重新枚举后按设备指纹重连。
- **串口网络转发（v2.1，`M12`）** —— 将当前会话串口以 **TCP 服务端**、**TCP 客户端** 或 **UDP** 规则暴露给 Linux、WSL2、CI 或本地脚本，内置有界收发队列、一键复制 `socat` / `ssh -R` / `pyserial` 互操作命令、非回环局域网绑定显式确认、底栏实时状态徽章、设备拔插/烧录期间远端保活，并在用户或 MCP 交互式序列运行期间自动抑制远端写入。
- **串口列表** —— 基于纯 Win32 `CfgMgr32`/`SetupAPI` 毫秒级枚举（不依赖 WMI），实时显示 COM 口及友好名称、
  USB VID/PID、驱动信息；插拔自动刷新；设备换口号重新插入后仍能识别并自动重连。
- **极简完整参数配置** —— 顶栏紧凑参数胶囊（`115200 · 8N1`），按需展开配置自定义波特率、数据位、校验位、
  停止位、流控，以及手动 DTR/RTS 控制与线路状态显示；支持 `F5` 一键打开/释放端口（烧录友好）。
- **接收区** —— 原始帧优先缓冲，支持 **Text / HEX / HEX+ASCII** 无损切换、UTF-8/GBK/GB18030/ASCII 编码、
  基础 ANSI 颜色解析、智能默认分帧（按模式自动适配）、`Ctrl+F` 搜索过滤、时间戳、收发着色、暂停滚动、
  921600 波特率高流量内存有界与收发计数。
- **发送区与快捷指令** —— 文本 / HEX / 混合转义输入，可配置行尾（`\r` / `\n` / `\r\n` / 无）、持久化可搜索发送历史、
  回车即发送，内置可分组的**快捷指令集**面板（`Ctrl+1..9`）。
- **调试辅助** —— 定时 / 周期发送、自动应答（默认关闭的安全模型 + 回声/冷却/速率保护）、10 种校验算法追加（含 CRC-16/32/8、LRC-8、Fletcher-16、Adler-32）、**边收边存流式录制**与 `.txt`/`.csv`/`.bin` 日志导出。
- **体验细节** —— 按设备持久化配置、便携模式（Portable）、支持多开窗口、中英双语界面、
  设备拔出不崩溃、串口被占用时给出清晰提示。
- **零安装负担** —— 免打包、自包含便携压缩包（解压即用；无需管理员权限，无需预装运行时），另提供可选按用户安装包与可选 `winget` 发布自动化。

## 技术栈

| 层次 | 选型 |
|---|---|
| 运行时 | .NET 11，C# |
| UI | WinUI 3（Windows App SDK），免打包、自包含部署 |
| 串口引擎 | [SerialPortStream](https://github.com/jcurl/RJCP.DLL.SerialPortStream) —— 以可靠性著称的 `SerialPort` 替代实现 |
| MVVM / DI | CommunityToolkit.Mvvm、Microsoft.Extensions.DependencyInjection |
| 波形绘制 | [ScottPlot 5](https://scottplot.net/)（`ScottPlot.WinUI` + SkiaSharp） |
| AI 代理接入 | [ModelContextProtocol C# SDK](https://github.com/modelcontextprotocol/csharp-sdk) 2.4.0 —— `stdio` 中继 + 可选仅回环 Streamable HTTP |
| 测试 | xUnit + [com0com](https://com0com.sourceforge.net/) 虚拟串口对 |

架构：与 UI 无关的 `ChingSerials.Core` 类库（高内聚领域积木 + 可插拔 TX/RX 管线 `ISessionTap` / `IPacketFramer` / `IChecksumProvider`）+ 薄薄一层 WinUI 3 工作台（`IToolPanel` 插件槽）。详见 [docs/architecture.md](docs/architecture.md)。

## 站在巨人的肩膀上

本项目借鉴并复用（附署名）以下成熟开源项目：

- **[Comrade](https://github.com/antoniovazquezblanco/Comrade)**（MIT）—— WinUI 3 分层架构、
  热插拔与设备身份识别、自包含部署配置。
- **[SerialPortStream](https://github.com/jcurl/RJCP.DLL.SerialPortStream)**（Ms-PL）——
  串口后端，以 NuGet 包方式引入。
- **[COMDBG](https://github.com/wenhuix/COMDBG)**（BSD-3）、
  **[diSerial](https://github.com/dsdtech-official/diSerial)**（Apache-2.0）——
  调试助手类功能的参考。

署名详情见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

## 构建与运行

```powershell
# 运行完整质量门禁（文档、CPM、格式化、Release x64 编译、核心测试、发布冒烟检查）
pwsh scripts/verify.ps1 -Full

# 打包 win-x64 便携版 ZIP 与 SHA256SUMS.txt（输出到 dist/）
pwsh scripts/verify.ps1 -Release -Version 0.0.4

# 以无硬件虚拟回环演示模式直接启动
.\publish\win-x64\ChingSerials.App.exe --demo

# 无需 GUI，直接以 stdio 向 AI 客户端提供同一套 8 个 MCP 工具
.\publish\win-x64\ChingSerials.Mcp.exe --headless --port COM5
```

## 路线图

- [x] 搭建解决方案骨架（Core / App / Tests），打通 WinUI 3 自包含部署
- [x] Discovery 积木：纯 Win32 `CfgMgr32`/`SetupAPI` 串口枚举 + 热插拔监听 + 设备身份识别
- [x] Transport & Processing 积木：`SerialPortStream`、智能分帧、编解码（UTF-8/GBK/HEX）、CRC16、基础 ANSI 颜色
- [x] Session 管线：原始帧有界缓冲、`ISessionTap` 旁路扇出、33ms UI 批处理与高流量压测
- [x] 工作台主界面：顶栏连接与参数胶囊、虚拟化接收区与 `Ctrl+F` 搜索过滤、底部发送栏
- [x] 工具面板与持久化：快捷指令集、定时发送、线路信号、流式录制与日志导出、按设备记忆配置与便携模式
- [x] 中英双语本地化、设置弹窗、主题与高 DPI 体验打磨、GitHub Actions 便携版发布流水线
- [x] v1.1：自动应答插件（`AutoReplyTap` + `AutoReplyPanel`，默认关闭的安全模型）、扩展校验（CRC-32、CRC-8、LRC、Fletcher-16、Adler-32）、可选安装包与可选 `winget` 发布自动化
- [x] v2.0（`M7`–`M10`）：标题栏多串口标签页、主区分栏实时波形绘制（`ScottPlot 5` + FireWater/键值正则/JustFloat）、纯被动双串口总线监听、交互式 `Send + Expect` 指令序列面板
- [x] v2.1（`M11`）：零副作用双传输 MCP Server —— 常驻按需 `stdio` 中继、命名管道主/备选举与故障转移、可选仅回环 Streamable HTTP、8 个工具 + 资源/提示词、`--headless`、隔离 `mcp.json`、紧急暂停与用户优先的工作区仲裁
- [x] v2.1（`M12`）：串口网络转发（`TCP` 服务端/客户端 + `UDP`）—— 面向 Linux/WSL2/CI 的远端互操作（`socat` / `ssh -R` / `pyserial`）、局域网暴露安全确认、插拔/烧录保活与序列运行期入站抑制
- [ ] v2.2+ 展望：沙盒脚本引擎、A-to-B 透明总线桥接、更新检测

## 参与贡献

欢迎 AI 辅助开发 —— 请先阅读 [AGENTS.md](AGENTS.md)，其中记录了已确定的架构决策与规则。
人类贡献者：大改动前请先开 issue 讨论，保持项目范围克制。

## 许可证

[MIT](LICENSE)