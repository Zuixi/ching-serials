# Coding, Architecture & MVVM Standards

> Applies to all C# code across `ChingSerials.Core`, `ChingSerials.App`, and `tests/*`.

---

## 1. Language, Project & Compiler Baseline

- **Target**: `.NET 11`, C# latest (`<LangVersion>latest</LangVersion>`).
- **Mandatory MSBuild properties** (enforce in root `Directory.Build.props`):
  - `<Nullable>enable</Nullable>`
  - `<ImplicitUsings>enable</ImplicitUsings>`
  - `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` (or at minimum zero new warnings on touched files; disable only specific analyzer noise with justification).
  - `<AnalysisLevel>latest-recommended</AnalysisLevel>`
- **Formatting**: Follow `.editorconfig` strictly. Use file-scoped namespaces (`namespace ChingSerials.Core.Processing;`).

---

## 2. Core vs. App Separation Rules

1. `ChingSerials.Core` **MUST NOT** reference `Microsoft.WindowsAppSDK`, `Microsoft.UI.*`, `Windows.UI.*`, or `CommunityToolkit.Mvvm` UI types.
2. Core exposes **interfaces, immutable records/structs, and standard .NET events / `Channel` / `IAsyncEnumerable`**.
3. Core services must be **instantiable** (registered in DI, never `static` global state or process-wide singletons unless representing OS hardware like `IPortDiscoveryService`).
4. Never use `Task.Run` inside pure CPU helpers or leaf library methods unless explicitly documented in the spec (e.g., dedicated serial read loop). Prefer true async I/O (`ValueTask`, `CancellationToken`).

---

## 3. Naming & API Conventions

| Element | Convention | Example |
|---|---|---|
| Interfaces | `I` prefix, capability-oriented | `ISerialTransport`, `IPacketFramer`, `ISessionTap` |
| Immutable data transfer / frames | `readonly record struct` (hot path) or `sealed record` | `DataFrame`, `SerialConfig`, `PortDescriptor` |
| Async methods | `Async` suffix, accept `CancellationToken ct = default` as last parameter | `ConnectAsync(..., CancellationToken ct = default)` |
| Private fields | `_camelCase` | `private readonly IPortSession _session;` |
| Backing fields for `[ObservableProperty]` | `_camelCase` (CommunityToolkit.Mvvm generates `PascalCase`) | `[ObservableProperty] private bool _isConnected;` |
| Events | `EventHandler<TEventArgs>` with `sealed class ...EventArgs : EventArgs` | `event EventHandler<SessionErrorEventArgs>? ErrorOccurred;` |
| Constants / Keys | `PascalCase` (`const` or `static readonly`) | `public const int DefaultTimeoutMs = 20;` |

- **File size budget**: aim for 200–400 lines per file; **never exceed 700 lines**. Split by
  responsibility (e.g., extract a partial/helper/contracts file) before growing past the limit.
  Existing files above 700 lines are grandfathered but must be split before any substantial change.

---

## 4. MVVM & Dependency Injection (`ChingSerials.App`)

- Use **`CommunityToolkit.Mvvm`** source generators exclusively:
  - ViewModels inherit `ObservableObject` and are `public sealed partial class ...ViewModel`.
  - Use `[ObservableProperty]` and `[RelayCommand]` — never hand-write `INotifyPropertyChanged` boilerplate or `ICommand` implementations.
- **View / Code-Behind Discipline**:
  - XAML views contain presentation and visual state only.
  - Code-behind (`*.xaml.cs`) is strictly limited to: `InitializeComponent()`, assigning `ViewModel` from DI, wiring UI-only behaviors (focus, scroll-to-bottom, keyboard shortcuts, WinUI `Flyout` lifecycle). Zero serial logic or business rules in code-behind.
- **Cross-Block UI Communication**:
  - UI blocks (`ConnectionBar`, `ReceiveViewport`, `SendComposer`, `StatusStrip`, `Panels/*`) **MUST NOT** inject or reference each other's ViewModels or Views.
  - Share domain state via `ISessionWorkspace` (injectable singleton/scoped coordinator holding the active `IPortSession` and `DisplayOptions`).
  - Use `WeakReferenceMessenger.Default` only for fire-and-forget UI intents (e.g., `FocusSearchRequestedMessage`, `PopulateSendComposerMessage`).
- **UI Thread Marshaling**:
  - Never assume Core events fire on the UI thread.
  - Inject `IUiDispatcher` (thin wrapper over WinUI `DispatcherQueue`) into ViewModels and marshal state mutations explicitly.

---

## 5. Error Handling & Logging

- **No silent catches**: Never write empty `catch { }`. Either classify & propagate a domain error, log it with context, or explicitly comment why an exception is expected (e.g., `OperationCanceledException` during shutdown).
- **No raw exceptions to users**: Transport/IO/filesystem errors must be mapped to typed domain errors (`SerialErrorKind`, `StorageErrorKind`) so the App layer renders localized, actionable messages.
- **Hot-path allocation discipline**:
  - In `Transport` read loops, `Processing` framers, and `RawFrameStore` ingestion, avoid per-byte allocations, LINQ, and string formatting.
  - Use `ArrayPool<byte>.Shared` or reusable read buffers, `ReadOnlySpan<byte>`, and `ReadOnlyMemory<byte>`.
- **Disposal**:
  - Classes owning unmanaged handles, `CancellationTokenSource`, timers, or streams must implement `IDisposable` or `IAsyncDisposable`, guard against double-dispose, and unsubscribe all external event handlers.

---

## 6. Reuse First — Do Not Reinvent the Wheel

Before writing custom infrastructure, Win32 bindings, or UI controls, check in this priority order:

1. **.NET 11 BCL & Official Microsoft Packages**:
   - Concurrency & timers: `System.Threading.Channels`, `PeriodicTimer`, `System.Threading.Lock`, `ArrayPool<byte>`.
   - Serialization & encodings: `System.Text.Json`, `System.Text.Encoding.CodePages`.
   - Win32 P/Invoke: **`Microsoft.Windows.CsWin32`** (source-generated, exact, AOT-safe bindings via `NativeMethods.txt` — do NOT hand-author complex `CfgMgr32`/`SetupAPI` structs and marshaling!).
2. **CommunityToolkit & WinUI 3 Official Ecosystem**:
   - MVVM & messaging: `CommunityToolkit.Mvvm` (`ObservableObject`, `[RelayCommand]`, `WeakReferenceMessenger`).
   - UI controls & helpers: `CommunityToolkit.WinUI.Controls.SettingsControls`, `CommunityToolkit.WinUI.Controls.Sizers` (splitters), `CommunityToolkit.WinUI.Converters` — do NOT build DIY settings cards, resize splitters, or trivial converters.
3. **Proven Permissive OSS Packages**:
   - Serial I/O: `SerialPortStream >= 3.0.5` (Ms-PL).

### Dependency Governance
- All NuGet packages MUST be declared in `Directory.Packages.props` (Central Package Management); individual `.csproj` files must omit `Version="..."`.
- Allowed licenses: **`MIT`, `Apache-2.0`, `BSD-2/3-Clause`, `Ms-PL`**.
- **Strictly forbidden**: GPL/AGPL libraries (`Serial Studio`, `cutecom`, `Arduino IDE`), unlicensed repos (`Serial-Lab`, `SerialScope`, `WindTerm`), `System.IO.Ports`, and `System.Management` (WMI).
- Never pull UI packages into `ChingSerials.Core`.
- Record every borrowed pattern or third-party dependency in `THIRD-PARTY-NOTICES.md` in the same commit.
