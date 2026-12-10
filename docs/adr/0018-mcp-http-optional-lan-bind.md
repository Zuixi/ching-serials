# ADR-0018: Opt-In LAN Bind Mode (`0.0.0.0`) for MCP Streamable HTTP

- **Status**: Accepted (amends [ADR-0009](0009-mcp-dual-transport-and-safety-model.md) §1 and [Spec 12](../specs/12-mcp.md) §1, §2.1, §7.1, §8)
- **Date**: 2026-12-10

## Context

[ADR-0009](0009-mcp-dual-transport-and-safety-model.md) restricted the opt-in MCP Streamable HTTP endpoint to loopback (`127.0.0.1` + best-effort `[::1]`) and required remote agents to tunnel over SSH (`ssh -N -R`).

In practice, many embedded teams run AI coding agents on a second workstation, Linux build host, VM, WSL2 mirrored/NAT host, or lab server on the **same trusted LAN** as the Windows PC holding the physical UART/USB-serial hardware. Requiring a persistent SSH reverse tunnel adds friction when direct LAN access (`0.0.0.0:{port}`) is desired (tracked in GitHub issue #45).

At the same time, binding `0.0.0.0` by default would silently expand the network attack surface for local-only users, and unencrypted HTTP over LAN still requires explicit visibility and browser-origin hardening.

## Decision

1. **Binary Opt-In Bind Mode (`McpHttpBindMode`) — Default Remains Loopback**:
   - Add `McpHttpBindMode : byte { Loopback = 0, Lan = 1 }` to `ChingSerials.Core.Mcp` and `HttpBindMode = McpHttpBindMode.Loopback` to `McpSettings` (appended with a default value so existing `mcp.json` files deserialize safely to `Loopback`).
   - `McpSettingsStore.Sanitize` validates `Enum.IsDefined(settings.HttpBindMode)` and falls back to `McpHttpBindMode.Loopback`.
   - `IMcpHttpHost` gains `McpHttpBindMode? BoundBindMode { get; }`, `McpHttpHostSnapshot GetSnapshot()` (lock-free immutable runtime snapshot), and accepts `McpHttpBindMode bindMode = McpHttpBindMode.Loopback` on `StartAsync(...)`.
   - Switching `HttpBindMode` triggers the same stop-before-start Kestrel recycle (with `_operationCoordinator.CancelHttp()`) as changing `HttpPort` or rotating the Bearer token, and `McpSettingsWatcher` marks `httpChanged = true` on `HttpBindMode` changes.

2. **Kestrel Binding & Request Guard Semantics**:
   - **`Loopback` (default)**: Unchanged. Binds `127.0.0.1:{port}` (+ best-effort `[::1]:{port}`) and enforces the exact loopback `Host` allow-list (`127.0.0.1:{port}`, `localhost:{port}`, `[::1]:{port}`).
   - **`Lan` (`0.0.0.0`)**: Binds all interfaces via `ListenAnyIP(port)` (dual-stack IPv6+IPv4 on Windows) with automatic fallback to `IPAddress.Any` (`0.0.0.0:{port}`) if IPv6 bind fails.
   - **Shared fail-closed invariants in BOTH modes**:
     - Bearer token authentication (`Authorization: Bearer <token>`, 32-byte CSPRNG, DPAPI-stored, constant-time `FixedTimeEquals`) remains mandatory; HTTP refuses to start without a persisted token.
     - Kestrel enforces bounded concurrency and header limits (`MaxConcurrentConnections = 128`, `MaxRequestHeadersTotalSize = 16 KB`, `RequestHeadersTimeout = 15 s`, `KeepAliveTimeout = 2 min`), and `401` rate-limiting is tracked per remote IP (`30/min` -> `429`, bounded to 256 tracked IPs) and evaluated **before** token parsing/comparison so a flooding LAN peer cannot degrade the GUI or starve other clients.
     - Any non-empty `Origin` header returns `403` (blocks browser CSRF and cross-origin/DNS-rebinding `POST`/auth requests).
     - `EnableLegacySse = false`, `SessionMode = HttpServerSessionMode.StatefulForInitializeClients`, and the `256 KB` request body cap remain unchanged.
   - **`Host` validation in `Lan` mode**: Requires a non-empty, syntactically valid `Host` header (`Uri.CheckHostName(...) != UriHostNameType.Unknown`) whose explicit port matches the bound port (`HttpPort` is clamped to `1024..65535`). This supports direct LAN IPv4/IPv6 literals, DHCP renewals, mDNS (`.local`), Tailscale/VPN hostnames, and corporate LAN DNS while rejecting malformed or port-mismatched `Host` headers. Browser DNS-rebinding defense in `Lan` mode rests on rejecting any non-empty `Origin` plus mandatory Bearer authentication.

3. **Settings UI, Explicit Confirmation, Client Template & Persistent Visibility**:
   - Inside **Settings -> AI / MCP -> Streamable HTTP**, add a segmented two-option toggle (`SegmentedToggleStyle`, matching Scope and Output mode) for Listen Address: **Localhost (`127.0.0.1`)** (default) vs. **LAN (`0.0.0.0`)**.
   - Switching to `LAN (0.0.0.0)` in Settings — or re-enabling **Streamable HTTP** in Settings when `HttpBindMode` is already persisted as `Lan` (e.g. from an edited `mcp.json`) — requires explicit confirmation via `IDialogService.ShowContentDialogAsync` (default button = Cancel, fail-closed when no confirmation callback is wired) before persisting or rebinding, matching M12's non-loopback confirmation guardrail. Turning **Streamable HTTP** OFF in Settings automatically reverts `HttpBindMode` to `Loopback` so users are never trapped with a hidden persisted LAN setting and future re-enables start safely on `127.0.0.1`. Previously confirmed settings persisted in `mcp.json` resume on app startup while surfacing the persistent `Warning` `InfoBar` and `StatusStrip` `(LAN)` indicator. Both the confirmation dialog and the persistent `Warning` `InfoBar` clearly state that `0.0.0.0` / `[::]` binds **all network interfaces** (LAN, VPN, and any public IPv4/IPv6 interface) over **unencrypted HTTP** where a passive observer can intercept the Bearer token (no TLS), recommend using only on trusted networks (or Localhost + SSH tunnel otherwise), and note Windows Firewall inbound rules.
   - In `Lan` mode (when `EnableHttpTransport` is enabled), the copy-paste Streamable HTTP template uses a cached, off-UI-thread `ILanAddressProvider` (demoting Hyper-V/WSL/Docker virtual switches, supporting RFC1918 and Tailscale `100.64.0.0/10`, falling back to `<lan-ip>`). **Test local endpoint** continues probing `127.0.0.1:{port}/mcp` and displays a caption clarifying it does not verify remote LAN firewall rules.
   - `StatusStrip` (`MCP · {port} (LAN)`, widened so zh-CN does not ellipsize) and Settings Live Status (`Listening on 0.0.0.0:{port}/mcp (LAN)`) clearly distinguish LAN exposure from loopback listening.

## Consequences

- **Positive**: Direct LAN MCP access works out of the box without SSH tunneling, with zero behavior change for users who keep the default `Loopback` mode or leave HTTP disabled.
- **Negative / Trade-offs**: Plaintext HTTP over a shared LAN relies on network trust plus the Bearer token (no built-in TLS); users on untrusted networks should keep `Loopback` mode and use the SSH reverse-tunnel template.
- **Neutral**: Zero-side-effect invariants (`Z1`–`Z10`), Named Pipe hosting, tool/policy/arbitration semantics, and Core's SDK-free boundary are unchanged.
