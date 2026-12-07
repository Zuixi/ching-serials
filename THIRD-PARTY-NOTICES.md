# Third-Party Notices

Ching Serials is licensed under the MIT License (see [LICENSE](LICENSE)).
This file records third-party NuGet dependencies and open-source reference projects whose patterns or inspiration are used in Ching Serials.

## NuGet Dependencies

| Package | License | Repository / Source |
|---|---|---|
| `RJCP.SerialPortStream` | Ms-PL | https://github.com/jcurl/RJCP.DLL.SerialPortStream |
| `Microsoft.Windows.CsWin32` | MIT | https://github.com/microsoft/CsWin32 |
| `Microsoft.WindowsAppSDK` | MIT | https://github.com/microsoft/WindowsAppSDK |
| `Microsoft.Windows.SDK.BuildTools` | MIT | https://www.nuget.org/packages/Microsoft.Windows.SDK.BuildTools |
| `Microsoft.Extensions.DependencyInjection` | MIT | https://github.com/dotnet/runtime |
| `Microsoft.Extensions.Hosting` | MIT | https://github.com/dotnet/runtime |
| `ModelContextProtocol` | Apache-2.0 | https://github.com/modelcontextprotocol/csharp-sdk |
| `ModelContextProtocol.AspNetCore` | Apache-2.0 | https://github.com/modelcontextprotocol/csharp-sdk |
| `CommunityToolkit.Mvvm` | MIT | https://github.com/CommunityToolkit/dotnet |
| `CommunityToolkit.WinUI.Controls.SettingsControls` | MIT | https://github.com/CommunityToolkit/Windows |
| `CommunityToolkit.WinUI.Controls.Sizers` | MIT | https://github.com/CommunityToolkit/Windows |
| `CommunityToolkit.WinUI.Converters` | MIT | https://github.com/CommunityToolkit/Windows |
| `ScottPlot` | MIT | https://github.com/ScottPlot/ScottPlot |
| `SkiaSharp` (and transitive `SkiaSharp.NativeAssets.Win32`) | MIT | https://github.com/mono/SkiaSharp |
| `HarfBuzzSharp` (transitive via `ScottPlot` / `SkiaSharp.HarfBuzz`) | MIT | https://github.com/mono/SkiaSharp |
| `Microsoft.Graphics.Win2D` | MIT | https://github.com/microsoft/Win2D |
| `Microsoft.NET.Test.Sdk` | MIT | https://github.com/microsoft/vstest |
| `xunit` & `xunit.runner.visualstudio` | Apache-2.0 | https://github.com/xunit/xunit |
| `coverlet.collector` | MIT | https://github.com/coverlet-coverage/coverlet |

## Open-Source Reference Projects

| Project | License | Attribution |
|---|---|---|
| [Comrade](https://github.com/antoniovazquezblanco/Comrade) | MIT | Architectural reference for Core/UI layering, device identity & hot-plug patterns, and unpackaged self-contained WinUI 3 deployment configuration. |
| [COMDBG](https://github.com/wenhuix/COMDBG) | BSD-3-Clause | Feature workflow inspiration for hex send formatting, CRC16 append, timed send, and auto-reply concepts. |
| [diSerial](https://github.com/dsdtech-official/diSerial) | Apache-2.0 | Feature workflow inspiration for send history, periodic send, explicit DTR/RTS controls, and localization. |
| [llcom](https://github.com/chenxuuu/llcom) | Apache-2.0 | Competitive survey reference for mixed escape-sequence send mode, checksum breadth, and quick-command organization. |
| [AtopSerial](https://github.com/Atop-Studio/AtopSerial) | Apache-2.0 | Competitive survey reference for modern Windows serial workbench layout and protocol debugging ergonomics. |
