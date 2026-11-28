# Milestone M3: WinUI 3 Workbench MVP & 921600 Viewport Gate

- **Status**: `[x] Completed`
- **Dependencies**: `M2` complete
- **Parallelism**: Can run in parallel with `M4.1` (Storage Core) and `M4.2` (Automation Core).
- **Required Reading**:
  - [Spec 07: UI Workbench](../specs/07-ui-workbench.md)
  - [Spec 08: Receive Viewport](../specs/08-ui-receive-viewport.md)
  - [WinUI 3 & UX Standards](../standards/winui3-and-ux.md)
  - [ADR-0005](../adr/0005-itemsrepeater-over-richeditbox.md)
  - [Localization](../standards/localization.md)

---

## Tasks

### [x] M3.1 App Services, `ISessionWorkspace`, Theme Tokens & Workbench Shell
- **Owned Paths**: `src/ChingSerials.App/Shell/**`, `src/ChingSerials.App/Services/**`, `src/ChingSerials.App/Styles/**`, `src/ChingSerials.App/App.xaml*`, `src/ChingSerials.App/Strings/**`
- **Deliverables**:
  - `IUiDispatcher` (`DispatcherQueue` wrapper), `ILocalizationService`, `IThemeService` (System/Light/Dark + Mica with Win10 fallback), `IDialogService`.
  - `SessionWorkspace : ISessionWorkspace` and `IToolPanel` lazy registry.
  - `ThemeTokens.xaml` semantic brushes (Light & Dark).
  - `MainWindow` (set `Title` from `App_DisplayName` via `ILocalizationService`) + `WorkbenchHost` 4-region layout (`ConnectionBar`, `ReceiveViewport`, `SendComposer`, `StatusStrip`) + collapsible `ToolShelf` + window-wide keyboard accelerators (`F5`, `Ctrl+K`, `Ctrl+L`, `Ctrl+F`, `Ctrl+P`, `Ctrl+E`).
  - App-side crash guard: hook `Application.UnhandledException` in `App.xaml.cs` so classified transport/storage errors surface as localized user messages (`InfoBar` / dialog) instead of an unhandled crash; keep `Strings/{en-US,zh-CN}/Resources.resw` in sync (`LocalizationGuardTests`).
  - Post-activation async initialization (window paints first, then discovery starts).

### [x] M3.2 `ConnectionBar`, `SendComposer` & `StatusStrip` Blocks
- **Owned Paths**: `src/ChingSerials.App/Blocks/ConnectionBar/**`, `src/ChingSerials.App/Blocks/SendComposer/**`, `src/ChingSerials.App/Blocks/StatusStrip/**`
- **Deliverables**:
  - `ConnectionBar`: live port picker (`COM5 · FriendlyName` + VID/PID), compact config pill (`115200 · 8N1`) + full settings `Flyout` (custom baud, data/parity/stop/flow, explicit DTR/RTS, auto-reconnect), `F5` Open/Close/Cancel-Reconnect button, non-blocking `InfoBar` error banner.
  - `SendComposer`: `Text | HEX` toggle, live forgiving Hex validator + byte count badge, line ending pill, checksum pill (`None`, `CRC16-Modbus`, `CRC16-CCITT`, `Sum8`), `Up`/`Down` send history, `Enter`/`Shift+Enter` send.
  - `StatusStrip`: connection indicator dot, 500 ms throttled RX/TX byte & rate counters, reset counters button, placeholders for Record & Export actions.

### [x] M3.3 `ReceiveViewport` Block + 921600 Flood Verification Gate
- **Owned Paths**: `src/ChingSerials.App/Blocks/ReceiveViewport/**`, `tests/ChingSerials.Core.Tests/Viewport/**`
- **Deliverables**:
  - Unit-testable `FrameViewProjector` (Text UTF-8/GBK/ASCII, HEX, HEX+ASCII, ANSI SGR parse/strip, NUL byte safety, search/regex filter matching).
  - `UiFrameBatcher` (33 ms `DispatcherQueueTimer` polling `IRawFrameStore.CopySince` with cap 500/tick).
  - Virtualized `ItemsRepeater` + `ScrollViewer`, sticky bottom auto-scroll, floating `"↓ Jump to bottom (N new)"` pill, `Ctrl+F` floating Search/Filter bar, font zoom (`Ctrl+Wheel`, `Ctrl+/-/0`), and copy actions (row copy, multi-select `Ctrl+C`, Copy Visible).
  - **Mandatory Gate**: Debug/dev loopback flood toggle (or test harness) verifying smooth scrolling, pause, search, and lossless `Text <-> HEX <-> GBK` switching at `92 KB/s` (921600 baud).

### [x] M3.4 Carryover Test Coverage from M2 (`SerialPortStreamTransport` ODE Race)
- **Owned Paths**: `tests/ChingSerials.IntegrationTests/Transport/**` (or dedicated transport race test seam if needed in `tests/ChingSerials.Core.Tests/Transport/**`)
- **Deliverables**:
  - Add targeted test coverage exercising `SerialPortStreamTransport`'s `ObjectDisposedException`-to-`SerialTransportException` catch branches in `WriteAsync` and `SendBreakAsync` (real `SerialPortStream` handle teardown race via `com0com` or injectable stream race test).

---

## Verification Commands
```powershell
dotnet build ChingSerials.sln -c Release -p:Platform=x64
dotnet test tests/ChingSerials.Core.Tests
```

## Handoff Notes
- **M3.1–M3.3**: Built `Services/` (`UiDispatcher`, `MrtLocalizationService`, `ThemeService`, `DialogService`), `Shell/` (`SessionWorkspace`, `ToolPanelRegistry`, `SwitchableSerialTransportFactory` with `--demo` & 921600 loopback flood toggle, `MainWindow`, `WorkbenchHost`, `DisplayOptions`), `Styles/ThemeTokens.xaml`, `Blocks/` (`ConnectionBar`, `SendComposer`, `StatusStrip`, virtualized `ReceiveViewport` with `FrameViewProjector` + 33 ms `FrameBatchPumpEngine` + `ItemsRepeater` + `Ctrl+F` search/filter), and synced `en-US`/`zh-CN` `.resw` resources.
- **M3.4 & Gates**: Added `internal ISerialPortStreamHandle` seam + `SerialPortStreamTransportRaceTests` (Core.Tests) and `com0com` concurrent-close test, plus `FrameViewProjectorTests`, `ReceiveViewportBatcherSoakTests` (92 KB/s soak), and cross-block UI isolation guard in `ArchitectureGuardTests`. Note: `ChingSerials.App.csproj` sets `<LangVersion>preview</LangVersion>` so `CommunityToolkit.Mvvm` 8.4.0 emits C# partial-property `[ObservableProperty]` implementations for WinRT AOT (`MVVMTK0045`). Verified with `pwsh scripts/verify.ps1 -Full` (136 Core tests, publish smoke pass).
