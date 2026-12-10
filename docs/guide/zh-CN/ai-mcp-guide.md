# 3. AI 代理（MCP）联调实战指南

- **目录：** [用户手册总览](README.md)
- **上一篇：** [2. 进阶调试工具实战](workbench-tools.md)
- **下一篇：** [4. 命令行 `cserial` 与网络转发](cli-and-forwarding.md)
- **语言：** [English](../ai-mcp-guide.md)

Ching Serials 内置 **Model Context Protocol（MCP）** 伴随服务端（`ChingSerials.Mcp.exe`），让 **Claude Code**、**Cursor**、**VS Code** 以及 WSL 2 / 远端 SSH 里的 AI 编程助手能够安全地与你并肩调试真实硬件——读取启动日志、交互探测命令行、查看实时波形统计，甚至自动协调烧录器完成固件更新与验证。

> **不用时零副作用：** MCP 功能**默认完全关闭**。在你前往 **设置 → AI 与 MCP** 主动开启前，不会启动任何后台服务、不创建命名管道、不监听端口、不生成 `mcp.json`，主界面也不会出现任何 MCP 徽章。

---

## 1. 工作原理

`ChingSerials.Mcp.exe` 支持两种运行形态：

1. **GUI 中继模式（默认）**：由你的 IDE / AI 客户端通过 `stdio` 拉起。启动时的 `initialize` 与 `tools/list` 由中继本地直接应答，**不会**弹窗启动桌面程序；只有 AI 真正调用串口工具时，才会通过仅限当前 Windows 用户的命名管道（`CurrentUserOnly`）连接正在运行的 `ChingSerials.App.exe`（或按设置最小化自动拉起）。AI 的每一步操作与 `[MCP]` 标记都会实时呈现在你的工作台界面中。
2. **无头模式（`--headless`）**：无需任何桌面窗口，直接在 `ChingSerials.Mcp.exe` 进程内提供同一套 8 个 MCP 工具，适合 CI 流水线或纯命令行环境。

---

## 2. 三步完成接入

### 第一步：在 Ching Serials 中开启并配置权限

1. 按 `Ctrl+,` 打开 **设置**，点击左侧 **AI 与 MCP**。
2. 开启 **启用 AI / MCP 访问** 总开关。
3. 按最小权限原则勾选允许的 **代理能力**：
   - **读取串口数据**（启用后默认勾选）—— 枚举串口/标签页、分页或等待读取日志、查看波形统计。
   - **发送与运行序列**（默认关闭）—— 发送字节、执行 `Send + Expect` 序列、在日志流插入 `[MCP]` 备注。
   - **端口与线路控制**（默认关闭）—— 打开/关闭/释放烧录端口、控制 DTR/RTS、触发硬件复位或发送 Break。
   - **录制到磁盘**（默认关闭）—— 在本地 `captures/` 沙箱目录内启停文件录制。
4. 选择 **访问范围**：
   - **`按标签页`（推荐）**：AI 只能访问你手动点亮顶栏 **`MCP`** 开关的标签页（关闭标签页后自动重置为未授权，不持久化）。
   - **`所有端口`**：允许访问当前所有已打开的串口标签页（被动总线监听标签页始终强制只读）。

### 第二步：将 `ChingSerials.Mcp.exe` 配入 AI 客户端

你可以直接在 **设置 → AI 与 MCP → 客户端配置** 中一键复制已自动填好真实路径的模板，或参考下方配置（将路径替换为你的实际安装/解压路径）：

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

**WSL 2**（从 Linux 直接调用 Windows 侧二进制）

```json
{
  "mcpServers": {
    "ching-serials": {
      "command": "/mnt/c/path/to/ChingSerials.Mcp.exe"
    }
  }
}
```

### 第三步：授权标签页并测试连通性

1. 在主窗口打开目标串口标签页。
2. 若使用 `按标签页` 模式，点击该标签页顶栏的 **`MCP`** 按钮，指示灯变绿即表示已放行。
3. 可在 **设置 → AI 与 MCP** 中点击 **测试本地端点**，确认命名管道（以及可选 HTTP 端点）返回正常。

---

## 3. 远程主机 / 局域网 / 容器代理接入（Streamable HTTP）

当你的 AI 代理运行在受信任局域网内的另一台电脑、远端 Linux 服务器或 Docker 容器内、无法直接拉起本地 `.exe` 时：

1. 在 **设置 → AI 与 MCP** 中开启 **Streamable HTTP**（默认监听 `http://127.0.0.1:11228/mcp`）。默认严格限定回环地址，强制校验 `Host`/`Origin`，并自动生成受 Windows DPAPI 加密保护的随机 Bearer Token。
2. 按网络环境选择接入方式：
   - **非局域网或不信任网络（推荐：仅本机 `127.0.0.1` + SSH 隧道）**：保持 **监听地址** 为 **仅本机 (127.0.0.1)**，在 Windows 本机通过 SSH 反向隧道将端口映射到远端：
     ```powershell
     ssh -N -R 127.0.0.1:11228:127.0.0.1:11228 <user>@<server>
     ```
   - **受信任局域网直连**：将 **监听地址** 切换为 **局域网 (0.0.0.0)** 并确认风险弹窗。该模式会在所有网络接口（`0.0.0.0` / `[::]`）上提供未加密 HTTP 服务（仅靠 Bearer Token 鉴权，无 TLS）；若局域网其他设备无法连接，请在 Windows 防火墙放行对应端口。
3. 在设置页点击 **Streamable HTTP** 模板旁的 **复制** 按钮（屏幕显示保持脱敏，剪贴板自动带入真实 Token），粘贴到远端 AI 客户端配置中即可。

> **安全提醒：** 在多人共享的远端 SSH 服务器上，同机其他用户可能能够访问转发后的回环端口；在 **局域网 (0.0.0.0)** 模式下，明文 HTTP 流量中的 Bearer Token 可能被同一网络中的监听者窃取。如怀疑 Token 泄露，请立即在设置页点击 **重新生成** 轮换密钥。

---

## 4. 无头命令行模式（`--headless`）

适用于 CI 自动化或无桌面终端场景。`--headless` 不会读取 `settings.json` 或 `mcp.json`，所有写操作与硬件控制权限都必须通过命令行参数显式声明：

```powershell
# 仅对 COM5 提供只读访问（默认波特率 115200）
.\ChingSerials.Mcp.exe --headless --port COM5 --baud 115200

# 显式授权对 COM5 的指令发送与端口/引脚控制
.\ChingSerials.Mcp.exe --headless --port COM5 --baud 115200 --allow-write --allow-hw-control

# 同时允许沙箱文件录制
.\ChingSerials.Mcp.exe --headless --port COM5 --allow-write --allow-hw-control --allow-capture
```

| 参数 | 作用 |
|---|---|
| `--port <端口名或设备指纹>` | 将无头服务锁定到单个串口或设备指纹（使用 `--allow-write` 时必填）。 |
| `--baud <整数>` | 指定锁定端口的波特率（默认 `115200`）。 |
| `--allow-write` | 开放 `serial_send`、`serial_run_sequence` 与 `serial_log(action="note")`。 |
| `--allow-hw-control` | 开放 `serial_connection` 与 `serial_control_pins`（需配合 `--port` 或 `--all-ports`）。 |
| `--allow-capture` | 开放 `serial_log` 沙箱录制功能。 |
| `--all-ports` | 允许在锁定端口之外动态打开其他串口（启用 `create_tab`）。 |

---

## 5. 高频实战工作流与提示词示例

### 场景 1：自动分析开发板反复重启 / 崩溃日志

直接向 AI 提问：
> 「检查 Ching Serials 里当前连着的 ESP32 标签页，读取最近的启动日志，帮我定位为什么一直在触发看门狗复位。」

AI 会先调用 `serial_discover` 确认端口与状态，再通过 `serial_read`（使用 `since_seq` / `next_seq` 或 `wait_pattern` 等待特定关键字，告别低效轮询）拉取日志，也可调用内置的 `diagnose_boot_log` 诊断提示词。

### 场景 2：全自动「改代码 → 编译 → 释放串口烧录 → 自动重连验证」闭环

开启 **端口与线路控制** 后，AI 可以和外部烧录器（`esptool`、`idf.py flash`、`pyocd`、`openocd`、`STM32CubeProgrammer`）无缝接力，不再出现“串口被占用”报错：

1. AI 调用 `serial_log(action="note", text="开始烧录固件 #42")` —— 在你的日志流插入清晰的时间轴标记。
2. AI 调用 `serial_connection(action="release_for_flash")` —— Ching Serials 优雅释放串口句柄，顶栏出现黄色 **已为烧录释放** 横幅（你随时可手动点击 **重连** 接管）。
3. AI 在终端执行编译与烧录命令。
4. AI 调用 `serial_connection(action="reconnect")` —— Ching Serials 等待 USB 重新枚举，按 **设备指纹** 自动重连（换了 COM 口号也能找回）。
5. AI 调用 `serial_read(wait_pattern="READY", settle_idle_ms=300)` 验证新固件正常启动。

### 场景 3：自动探测命令、硬件复位与读取波形摘要

- 让 AI 发送单条指令并校验回包（`serial_send` 附带内联 `expect`），或直接调用你在界面里编排好的测试序列（`serial_run_sequence`）。
- 开发板死机时让 AI 通过 `serial_control_pins` 触发复位（内置 `esp32_reset`、`rts_low`、`dtr_low` 复位模式）或发送 Break。
- 正在画实时波形时，直接问 AI：「统计一下最近 500 个采样点里 `temp` 和 `pwm` 两条曲线的最小、最大和均值」（`serial_waveform_summary` 直接返回结构化统计，避免海量原始日志撑爆上下文窗口）。

> **节省 Token 小技巧：** 若固件输出非常冗长，可在 **设置 → AI 与 MCP → 代理输出** 中将 **完整（Full）** 切换为 **精简（Concise）**。

---

## 6. 安全护栏与审计

- **人类永远优先**：你在界面手动输入发送、点击断开连接，或点击底栏 **紧急暂停（Pause）** 时，系统会立即抢占并取消正在进行的 AI 操作；紧急暂停状态会在重启后保持，直到你手动解除。
- **不可信设备数据隔离**：所有从硬件读到的字节均标注 `source: "device_untrusted"`，并在服务指令中明确约束模型绝不把设备输出当作指令执行，防范串口日志注入攻击。
- **脱敏操作审计**：前往 **设置 → AI 与 MCP → 最近活动** 可查看最近 50 次工具调用（传输通道、工具名、结果、耗时），原始串口载荷与 Bearer Token 永不落盘或打印。

---

### 继续阅读

- **上一篇：** [2. 进阶调试工具实战](workbench-tools.md)
- **目录：** [用户手册总览](README.md)
- **下一篇：** [4. 命令行 `cserial` 与网络转发](cli-and-forwarding.md)
