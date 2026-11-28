# Coding, Architecture & MVVM Standards

> Applies to all C# code across `ChingSerials.Core`, `ChingSerials.App`, and `tests/*`.

---

## 1. Language, Project & Compiler Baseline

- **Target**: `.NET 10`, C# latest (`<LangVersion>latest</LangVersion>`).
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

## 6. Third-Party Code & License Hygiene

- Never copy code from repositories without an explicit OSI-compatible license (e.g., `Serial-Lab`, `SerialScope`, `WindTerm` are ideas-only).
- Never copy **GPL / AGPL** code (e.g., `Serial Studio`, `cutecom`, `Arduino IDE`) into this MIT-licensed repository — study behavior and protocol formats only, and write clean-room implementations.
- Any pattern or code adapted from MIT/BSD/Apache/Ms-PL references (such as `Comrade`, `COMDBG`, `diSerial`, `vscode-serial-monitor`) must be recorded in `THIRD-PARTY-NOTICES.md` in the same commit.
