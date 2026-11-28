# Milestone M4: Storage, Streaming Recording, Automation & Tool Panels

- **Status**: `[x] Completed`
- **Dependencies**:
  - `M4.1` and `M4.2` depend only on `M2` (**can run in parallel with `M3`!**).
  - `M4.3` depends on `M3`, `M4.1`, and `M4.2`.
- **Required Reading**:
  - [Spec 05: Automation](../specs/05-automation.md)
  - [Spec 06: Storage](../specs/06-storage.md)
  - [Spec 07: UI Workbench](../specs/07-ui-workbench.md)

---

## Tasks

### [x] M4.1 Storage, Per-Device Profiles, Exporters & `FileRecorderTap` (Core) — *Parallelizable with M3*
- **Owned Paths**: `src/ChingSerials.Core/Storage/**`, `tests/ChingSerials.Core.Tests/Storage/**`
- **Deliverables**:
  - `StoragePaths` (Portable `portable.txt` detection vs `%LocalAppData%\ChingSerials\`).
  - `AtomicJsonStore` (temp write + atomic replace + retry + corrupt backup) with 4-writer concurrency unit test.
  - `AppSettingsStore` & `DeviceProfileStore` (read-merge-write safe across multiple app instances).
  - `FrameExporter` (`.txt`, `.log`, RFC-4180 `.csv`, exact `.bin`).
  - `FileRecorderTap : IFileRecorder, ISessionTap` (non-blocking `OnFrame`, background buffered `FileStream` writer, graceful flush on `StopAsync`/`DisposeAsync`).
  - Full unit test suite per `Spec 06`.

### [x] M4.2 Automation Core (`QuickCommandStore` & `PeriodicSender`) — *Parallelizable with M3*
- **Owned Paths**: `src/ChingSerials.Core/Automation/**`, `tests/ChingSerials.Core.Tests/Automation/**`
- **Deliverables**:
  - `QuickCommand`, `QuickCommandStore` (CRUD, group filtering, reorder, `ShortcutSlot` deduplication, JSON import/export via `IAtomicJsonStore`).
  - `PeriodicSender : IPeriodicSender` (`PeriodicTimer`, `>= 10 ms` guard, upfront payload validation, auto-stop on disconnect/unplug, `MaxCount` auto-stop).
  - Full unit test suite per `Spec 05`.

### [x] M4.3 Tool Panels (`IToolPanel`) & Storage/Recording UI Integration
- **Dependencies**: `M3`, `M4.1`, `M4.2`
- **Owned Paths**: `src/ChingSerials.App/Panels/QuickCommands/**`, `src/ChingSerials.App/Panels/PeriodicSend/**`, `src/ChingSerials.App/Panels/LineSignals/**`, plus wiring in `Shell/`, `ConnectionBar/`, `StatusStrip/`
- **Deliverables**:
  - `QuickCommandsPanel : IToolPanel` (groups, search, one-click send, `Ctrl+1..9` bindings, Add/Edit/Delete, "Load into Composer" via `WeakReferenceMessenger`, Import/Export JSON).
  - `PeriodicSendPanel : IToolPanel` (interval, repeat count, Start/Stop, live sent counter, synced with `SendComposer` micro-bar pill).
  - `LineSignalsPanel : IToolPanel` (explicit DTR/RTS switches, live CTS/DSR/CD/RI LEDs, CDC DTR hint).
  - Wire `DeviceProfileStore` into `ConnectionBar` (auto-restore config/view/encoding on device select; save on connect/change).
  - Wire `FileRecorderTap` & `FrameExporter` into `StatusStrip` (`● REC` toggle pill + `Export` dialog + `Portable` badge).
  - Clean async shutdown in `MainWindow.Closed` (stops periodic send, flushes active recorder, saves profiles & settings).

---

## Verification Commands
```powershell
dotnet test tests/ChingSerials.Core.Tests
dotnet build ChingSerials.sln -c Release -p:Platform=x64
```

## Handoff Notes
- **M4.1–M4.2**: Implemented `ChingSerials.Core/Storage/` (`StoragePaths`, `AtomicJsonStore`, `AppSettingsStore`, `DeviceProfileStore`, `FrameExporter`, `FileRecorderTap`) and `ChingSerials.Core/Automation/` (`QuickCommandStore`, `PeriodicSender`), registered in `CoreServiceCollectionExtensions`, with unit tests achieving 81.7% (`Storage`) and 89.8% (`Automation`) line coverage.
- **M4.3**: Implemented lazy `IToolPanel` plugins (`QuickCommandsPanel`, `PeriodicSendPanel`, `LineSignalsPanel`), wired `DeviceProfileStore` into `ConnectionBar`, `IFileRecorder`/`IFrameExporter`/Portable badge into `StatusStrip`, and graceful async shutdown in `MainWindow.Closed`. Cross-block isolation enforced by `ArchitectureGuardTests`; verified via `pwsh scripts/verify.ps1 -Full`.
