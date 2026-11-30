# ADR-0006: Live Localization via `Res.Key` Attached Property Over `x:Uid`

- **Status**: Accepted
- **Date**: 2026-11-29

## Context
WinUI 3 resolves `x:Uid` strings through MRT Core **once**, while the XAML page is loaded. Changing
`ResourceContext.QualifierValues["Language"]` afterwards affects only *new* lookups, so an already
realized visual tree keeps the startup language forever.

`Ching Serials` therefore ran two localization tracks in parallel:

1. `x:Uid` in XAML (static, resolved at load) — 116 sites across 11 XAML files.
2. `ILocalizationService.GetString` in ViewModels, refreshed from `LanguageChanged` — ~10 subscribers.

Switching language in Settings updated track 2 but not track 1, leaving the UI permanently
half-translated. The two candidate workarounds both institutionalize the defect:

- **Prompt a restart** — acceptable as a fallback, but it makes runtime switching a second-class
  feature forever.
- **Rebuild the visual tree** — all ViewModels are DI singletons (`App.xaml.cs`), so a rebuilt view
  re-resolves `x:Uid` strings while singleton ViewModels keep their cached strings. The result is a
  *new* inconsistency (fresh XAML language + stale ViewModel language) that is harder to reason about
  than the original bug.

## Decision
- Introduce **`Services/Res.cs`**: an attached property `res:Res.Key` that replaces `x:Uid`.
  - Key convention is unchanged: `<Uid>.<Property>` suffixes in `Resources.resw`
    (`Content`, `Text`, `PlaceholderText`, `Header`, `OffContent`, `OnContent`, `Message`,
    `ToolTipService.ToolTip`). Migration is mechanical and `.resw` files stay untouched.
  - Values are applied immediately on attach **and** re-applied on `Loaded`, so a resource still wins
    over inline XAML content exactly as `x:Uid` did.
  - Live targets are kept in a weak-reference registry (swept periodically), and every entry is
    re-applied on `ILocalizationService.LanguageChanged`, marshalled through each element's
    `DispatcherQueue`.
- Extend `ILocalizationService` with `TryGetString(key, out value)` so the binder can distinguish
  "resource missing" from "resource present" without abusing the `GetString` key-echo fallback.
- **One track only**: XAML uses `res:Res.Key`; ViewModels keep `GetString`/`Format` for composed and
  computed strings. `x:Uid` is forbidden.
- Enforcement: `UiStyleGuardTests.AppXaml_UsesResKeyInsteadOfXamlUid` fails the build gate if `x:Uid`
  returns, and `LocalizationParityTests` accepts both spellings so key-existence coverage survives the
  migration.

## Consequences
- **Positive**: Language switching is instant and complete with no restart, no visual-tree rebuild, and
  no session interruption (open ports, capture, and recording keep running). `.resw` keys, parity
  guards, and the existing naming convention are unchanged.
- **Negative / Trade-offs**: One extra attached-property set per localized element, and a weak registry
  that must be swept (bounded, ~100 bytes per entry). `Window.Title` is not a `DependencyObject`
  property target, so window titles stay in code-behind (`UpdateWindowTitle` + `LanguageChanged`).
  Adding a newly localizable property means adding its suffix to the closed list in `Res.cs`.
