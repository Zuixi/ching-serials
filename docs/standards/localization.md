# Localization & Resource Standards (`zh-CN` / `en-US`)

> Rule: **Zero hardcoded user-facing strings** in XAML or ViewModels. All UI labels, tooltips, error messages, and dialogs MUST come from `.resw` resources.

---

## 1. Resource File Layout

```text
src/ChingSerials.App/Strings/
  en-US/
    Resources.resw          # Source-of-truth fallback locale
  zh-CN/
    Resources.resw          # Complete Simplified Chinese parity
```

- Every key added to `en-US/Resources.resw` MUST be added to `zh-CN/Resources.resw` in the same commit.
- `en-US` is the default fallback language when the OS UI language is neither English nor Simplified Chinese.

---

## 2. Key Naming Conventions

### XAML `res:Res.Key` Keys (Direct Control Binding)
Format: `<BlockOrPanel>_<ControlName>.<Property>` — identical to the legacy `x:Uid` convention, so no
`.resw` keys were renamed when [ADR-0006](../adr/0006-live-localization-via-res-key.md) replaced
`x:Uid` with `res:Res.Key`.

Supported `<Property>` suffixes (closed list, enforced by `src/ChingSerials.App/Services/Res.cs`):
`Content`, `Text`, `PlaceholderText`, `Header`, `OffContent`, `OnContent`, `Message`,
`ToolTipService.ToolTip`. Adding a newly localizable property means adding its suffix to that list.

| Example Key | `en-US` Value | `zh-CN` Value |
|---|---|---|
| `ConnectionBar_ConnectButton.Content` | `Open` | `打开` |
| `ConnectionBar_ConnectButton.ToolTipService.ToolTip` | `Open or release serial port (F5)` | `打开或释放串口 (F5)` |
| `SendComposer_SendButton.Content` | `Send` | `发送` |
| `ReceiveViewport_SearchBox.PlaceholderText` | `Search or filter frames (Ctrl+F)` | `搜索或过滤帧 (Ctrl+F)` |

### Code / ViewModel Lookup Keys (via `ILocalizationService`)
Format: `<Area>_<Identifier>` (no dot suffix unless bound via `res:Res.Key`)

| Prefix | Usage | Example |
|---|---|---|
| `Error_` | Mapped from `SerialErrorKind` / `StorageErrorKind` | `Error_PortBusy`, `Error_DeviceRemoved` |
| `Status_` | Connection states and status strip text | `Status_Connected`, `Status_Reconnecting` |
| `Panel_` | `IToolPanel.TitleResourceKey` | `Panel_QuickCommands`, `Panel_PeriodicSend` |
| `Checksum_` | `IChecksumProvider.DisplayNameKey` | `Checksum_None`, `Checksum_Crc16Modbus` |
| `Dialog_` | Confirmation dialogs and file picker labels | `Dialog_ExportTitle`, `Dialog_ClearConfirm` |

---

## 3. Core Layer Localization Contract

- `ChingSerials.Core` **NEVER** holds localized display strings.
- Core exposes typed enums (`SerialErrorKind`, `FramingMode`) or stable resource keys (`IChecksumProvider.DisplayNameKey`).
- `ChingSerials.App` resolves keys through `ILocalizationService`:

```csharp
public interface ILocalizationService
{
    string CurrentLanguage { get; }          // "system", "en-US", "zh-CN"
    string GetString(string key);
    bool TryGetString(string key, out string value);  // no key-echo fallback; used by Res.Key binder
    string Format(string key, params object[] args);
    void SetLanguage(string languageTag);
}
```

---

## 4. Runtime Language Switching & Quality Rules

- Support three user choices in Settings: **Follow System**, **English (en-US)**, **简体中文 (zh-CN)**.
- Changing language is **live, in-place, and mandatory**: every XAML string uses `res:Res.Key`
  (`Services/Res.cs`), which re-applies all live targets on `LanguageChanged`. No restart prompt, no
  visual-tree rebuild, and no interruption of an open port / active capture. `x:Uid` is forbidden
  because MRT Core resolves it once at load and cannot hot-swap (see
  [ADR-0006](../adr/0006-live-localization-via-res-key.md)).
- ViewModel-side strings (composed status text, dropdown option labels, dialog messages) keep using
  `GetString` / `Format` and refresh from the same `LanguageChanged` event.
- **Formatting**: Never concatenate fragments like `GetString("Port") + " " + name + " " + GetString("Busy")`. Always use composite format strings (`"Port {0} is already in use by another application."`) so word order translates naturally between English and Chinese.
- **Technical terms**: Keep standard protocol tokens untranslated in both locales (`COM5`, `115200`, `8N1`, `HEX`, `ASCII`, `UTF-8`, `GBK`, `CRC16`, `DTR`, `RTS`, `CTS`, `DSR`, `TX`, `RX`).
