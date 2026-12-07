# Ching Serials Privacy Policy

**Effective Date:** December 6, 2026

Ching Serials is an open-source, local-first Windows serial port debugging tool. We respect your privacy and design the application so that your hardware data and workspace configuration stay strictly on your device.

## Data We Collect

**None.** Ching Serials does **not** collect, transmit, sell, or share any personal data, usage telemetry, crash telemetry, serial port payloads, device identifiers, or hardware metadata with the developers or any third party.

## Local Data Storage

All application state is stored locally on your machine:

- Settings, window layout, device profiles, quick commands, auto-reply rules, sequences, and forwarding rules are stored as local JSON files under your user data folder (or under `<app>\data\` in Portable mode, or the Microsoft Store package's local app data folder for Store installations).
- Optional disk recordings (`captures`) and crash diagnostic logs (`logs`) are written locally only on your machine and are never uploaded automatically.
- When you opt in to the AI / MCP HTTP transport, the bearer token is encrypted locally using Windows DPAPI (`CurrentUser` scope) and never leaves your machine unless you explicitly configure an external client.

## Network Connections

Ching Serials initiates network activity **only** in the following user-controlled scenarios:

1. **Serial-to-Network Forwarding (opt-in):** Opens local or LAN TCP/UDP sockets only when you explicitly create and enable a forwarding rule.
2. **AI / MCP Server (opt-in):** Disabled by default. When enabled in Settings, serves MCP requests over a local current-user Named Pipe and, if separately opted in, on loopback (`127.0.0.1`).
3. **Update Checks (non-Store builds only):** Portable and Inno Setup builds may check a static HTTPS release manifest (`https://zuixi.github.io/ching-serials/updates/latest.json`) and download verified installers from official GitHub Releases (`github.com`). This check can be disabled in Settings and is completely disabled on Microsoft Store builds, where Microsoft Store manages updates.
4. **External Links:** Clicking documentation, GitHub, issue tracker, or Store links opens the URL in your system browser or Microsoft Store.

## Microsoft Store Telemetry

If you install Ching Serials from Microsoft Store, Microsoft may collect standard platform-level installation and crash diagnostics according to your Windows privacy settings and the [Microsoft Privacy Statement](https://privacy.microsoft.com/).

## Contact

For privacy questions or security reports, open an issue on the official repository: <https://github.com/Zuixi/ching-serials/issues>.
