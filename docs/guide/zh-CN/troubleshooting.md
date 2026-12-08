# 5. 常见问题与排障速查

- **目录：** [用户手册总览](README.md)
- **上一篇：** [4. 命令行 `cserial` 与网络转发](cli-and-forwarding.md)
- **语言：** [English](../troubleshooting.md)

整理了硬件连接、实时波形、命令行、AI / MCP 与 Windows 环境下最常见的问题及对应排查方案。

---

## 串口连接与硬件问题

### 打开串口提示「端口被占用 / 拒绝访问」

Windows 同一时刻只允许一个进程独占打开某个 COM 口：

- **先看是否已被其他标签页打开**：端口下拉列表会直接给已被其他标签页占用的端口贴上租约徽章，点击即可跳转过去。
- **检查其他串口或烧录工具**：确认已关闭 Arduino IDE 串口监视器、PuTTY、Tera Term、`cserial.exe` 或正在运行的烧录器（`esptool`、`STM32CubeProgrammer` 等）。
- **命令行配合烧录器使用**：使用 `cserial connect COM5 --wait`，工具会自动静默等待端口空闲后再接管，不必手动反复重试。

### 显示已连接，但接收区完全没有数据

1. **原生 USB CDC 开发板（ESP32-S3 USB-Serial/JTAG、RP2040、STM32 VCP、Arduino Leonardo/Micro）**：这类固件通常会检测主机是否拉高 **DTR** 信号，未拉高时会直接丢弃 `printf` 输出。而 Ching Serials 为避免误复位，默认将 DTR 保持关闭。
   - **桌面端解决**：点开顶栏 `115200 · 8N1` 参数胶囊，开启 **初始 DTR**；或在右侧 **线路信号** 面板手动点亮 **DTR**。
   - **命令行解决**：启动时加上 `--dtr`（`cserial connect COM5 --dtr`），或连接后按 `Ctrl+^` 再按 `d` 翻转 DTR。
2. **检查物理接线**：确认 `TX ↔ RX` 已交叉连接，且双方共地（`GND`）。
3. **选错了双口调试器的口号**：J-Link、FT2232、ESP-Prog 等调试器会枚举出两个 COM 口，对照端口下拉列表里的友好名称和序列号，切换另一个端口试试。

### 收到的数据全是乱码或大量 `\xNN` 转义

- **波特率不匹配（最常见）**：核对板卡实际波特率（如 `115200`、`9600`、`921600`，以及 ESP8266 ROM 启动阶段的 `74880`）。当非法字节比例过高时，Ching Serials 也会主动给出波特率错配提示。
- **文本编码不匹配**：国内或传统嵌入式固件常使用 **GBK / GB18030** 输出中文。直接在接收区工具栏把 `UTF-8` 切换为 `GBK` 或 `GB18030`，已缓冲的历史日志会瞬间无损重解码，无需重连；后续 `Text` / `MIX` 发送也会同步使用该编码，并按 USB 设备指纹自动保存在 `device-profiles.json`。
- **二进制协议误用 Text 视图**：直接点击工具栏切换到 **`HEX`** 或 **`HEX+ASCII`**。

### 发送命令后终端重复打印两个 `#` / `$` 提示符，或 ESP-AT / 单片机发送后没反应

不同串口固件对行尾结束符的约定不同：

- **重复打印两个 `#` / `$` 提示符**：Linux、OpenHarmony、Android、U-Boot 及多数 RTOS 串口 Shell 会把 **`\r\n`** 识别为**两次回车**（`\r` 执行命令，紧随其后的 `\n` 在新提示符下再次触发空回车）。将底部发送栏的行尾下拉框设为 **`\r`**（新设备默认）或 **`\n`** 即可消除；若在发送 `\r\n` 时触发该现象，接收区上方也会弹出提示条，支持一键切换为 `\r`。
- **发送 `AT` 或指令后 ESP-AT / 裸机 MCU 无响应**：部分固件（如 **ESP-AT**，或裸机代码里按 `\n` / `\r\n` 判帧的固件）只认 `\r\n` 或 `\n`，收到单独 `\r` 时不会回复。在底部发送栏将行尾切为 **`\r\n`**（或 **`\n`**）即可，该设备下次插入会自动记住；如果你平时主要调试此类设备，可在 **设置（`Ctrl+,`）→ 交互 → 默认发送行尾** 中把全局默认值改为 `\r\n`。

### 每次打开串口，ESP32 / Arduino 都会重启

- 点击顶栏 `115200 · 8N1` 参数胶囊，确保 **初始 DTR** 与 **初始 RTS** 均为 **关闭** 状态。
- 若你之前曾为该板卡勾选过 DTR / RTS，取消勾选并重连一次即可覆盖保存在 `device-profiles.json` 中的旧记录。
- 补充说明：部分 USB 转串口驱动在设备刚插入首次枚举时，操作系统驱动层可能会产生一次瞬态脉冲；枚举完成后保持初始 DTR/RTS 关闭，后续开合串口就不会触发复位。

### 开发板复位或烧录后，Windows 给它分配了新的 COM 号

- 在顶栏参数胶囊中保持 **自动重连** 开启（命令行 `cserial` 默认即开启 `--reconnect`）。
- Ching Serials 会按硬件指纹（**VID / PID / USB 序列号**）持续追踪设备，即使 `COM5` 重启后变成 `COM6` 也能自动重连。

---

## 实时波形与总线监听

### 日志区有数据滚动，但波形区一直是空的

1. **检查解析器是否选对**：
   - `temp=42.5 pwm=60` 这类日志请选 **`Key = Value`**。
   - `1.23,4.56,7.89` 请选 **`CSV / FireWater`**。
   - 以 `00 00 80 7F` 结尾的二进制浮点帧请选 **`JustFloat`**。
2. **检查换行符**：文本类解析器（`Key = Value` 与 `CSV / FireWater`）在收到换行符（`\n`）时产出采样行，请确保固件在每行末尾输出 `\n` 或 `\r\n`。
3. **检查附加过滤条件**：点开波形协议下拉框旁的齿轮图标，确认没有残留不匹配的 **CSV 前缀** 或 **自定义正则**；在 **总线监听** 标签页里还需确认来源通道过滤（`全部 / A / B`）。
4. **检查时间窗口**：如果数据在 10 秒前就停止发送了，可把时间窗口从 `10 s` 切换到 `30 s` / `All`，或点击 **自动缩放 Y**。

---

## 命令行（`cserial.exe`）

### 在 Git Bash / mintty 里运行 `cserial` 自动进入了流模式

Git Bash 的 `mintty` 与原生 Windows 控制台程序之间通过管道通信，而非 Win32 控制台句柄，因此 `cserial` 会将标准输入识别为非交互管道。需要完整交互终端体验，请使用 **Windows Terminal**、`conhost`（`cmd` / PowerShell）、**VS Code 集成终端**，或在 Git Bash 中执行 `winpty cserial connect COM5`。

### 在 Windows PowerShell 5.1 中用管道发送中文出现乱码

旧版 Windows PowerShell 5.1 管道默认沿用系统传统代码页而非 UTF-8。发送非 ASCII 文本前先设置 UTF-8（或升级到 PowerShell 7+）：

```powershell
[Console]::OutputEncoding = $OutputEncoding = [Text.UTF8Encoding]::new($false)
"测试`r`n" | cserial connect COM5
```

### `Ctrl+C` 透传给开发板了，怎么退出 `cserial`？

按 **`Ctrl+]`**（`Ctrl` 加右中括号 `]`）即可无条件退出；也可以先按 `Ctrl+^` 再按 `x`，或在启动时通过 `--escape ctrl+x` 自定义退出键。

---

## AI 代理（MCP）

### AI 客户端提示 MCP 未启用或工具调用被拒绝

按以下顺序逐项排查：

1. 打开 **设置（`Ctrl+,`）→ AI 与 MCP**，确认 **启用 AI / MCP 访问** 开关已打开。
2. 确认已勾选对应权限（**读取** / **发送与运行序列** / **端口与线路控制** / **录制到磁盘**）。
3. 若访问范围是 **`按标签页`**，请确认目标标签页顶栏的 **`MCP`** 按钮已被点击点亮（绿点）。
4. 查看底栏是否误触开启了 **紧急暂停（Pause）**，如有请解除暂停。
5. 注意：**总线监听** 标签页强制只读，任何写入、引脚或 Break 调用都会被拒绝。

### 把便携目录拷贝到另一台电脑后，提示 Bearer Token 无法解密

`mcp.json` 中用于 Streamable HTTP 的 Bearer Token 使用了绑定当前 Windows 账户与机器密钥的 **DPAPI** 加密保护。跨机器或跨用户迁移便携文件夹后，只需前往 **设置 → AI 与 MCP** 点击 **重新生成** 签发新 Token，并更新 HTTP 客户端配置即可。

---

## Windows 安全提示与崩溃日志

### 首次运行弹出 Windows Defender SmartScreen 拦截提示

当前开源发布版本尚未购买商业代码签名证书。建议先比对 GitHub Release 附带的 `SHA256SUMS.txt` 校验文件完整性，核对无误后点击 **更多信息 → 仍要运行**：

```powershell
Get-FileHash .\ChingSerials-*-win-x64-portable.zip -Algorithm SHA256
Get-Content .\SHA256SUMS.txt
```

### 配置文件和崩溃日志存放在哪里？

在软件内打开 **设置（`Ctrl+,`）→ 存储与数据**，点击 **打开数据目录** 即可直达，或手动前往：

- **标准安装模式**：`%LOCALAPPDATA%\ChingSerials\`
- **便携模式**（存在 `portable.txt`）：`<软件目录>\data\`
- **崩溃日志**（若遇到意外闪退）：
  - 主路径：`<数据目录>\logs\crash.log`
  - 兜底路径（数据目录不可写时）：`%TEMP%\ChingSerials-crash.log`

在提交 [GitHub Issue](https://github.com/Zuixi/ching-serials/issues) 反馈问题时，欢迎附上：软件版本号（设置页左下角可见）、Windows 系统版本、USB 转串口芯片型号（如 CP2102 / CH340 / FT232 / ESP32-S3 CDC）以及 `crash.log` 中的相关片段，能帮我们最快定位修复。

---

### 继续阅读

- **上一篇：** [4. 命令行 `cserial` 与网络转发](cli-and-forwarding.md)
- **目录：** [用户手册总览](README.md)
