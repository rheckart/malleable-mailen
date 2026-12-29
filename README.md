# Malleable Mailien

[![built with: dna](https://img.shields.io/badge/built%20with-dna-512BD4)](https://github.com/VincentH-Net/dotnet-agentic-engineering)

A malleable, cross-platform, AI-sculptable communication platform built on **.NET 11 / C#**.

All four phases are implemented and integrated in this repository:
- **Phase 1:** Declarative workspace specs, defense-in-depth sandboxed Lua scripting (`Lua-CSharp`), AI-assisted workspace sculpting, and a wire-compatible ASP.NET Core replacement for the Go `mailien-api` cloud server.
- **Phase 2:** Local SQLite data store (WAL, FTS5, JSON1 annotations, immutable `spec_revisions`), parameterized query compiler, wire-compatible E2EE crypto (`XChaCha20-Poly1305` + `Argon2id` + `HKDF-SHA256` + Crockford recovery key), Fastmail JMAP / Gmail API / IMAP-SMTP / CalDAV / CardDAV providers, Scam Shield + AngleSharp HTML sanitizer + Domain Intel + first-party inspectable Lenses, and full JSON-RPC 2.0 MCP server.
- **Phase 3:** Shared AwAUI (`0.3.27`) self-drawn desktop host (`Mailien.Desktop` + shared `Mailien.Desktop.Core`) using Shadcn New York controls, Tailwind v4 styling, live Omarchy CSS theming, spec-driven right-click `ContextMenu`, F12 DevTools, all 13 dynamic widgets, Spec Time-Machine undo/redo, Inspect/Fork Lens modal, Settings (`Ctrl+,`) with hot-swappable multi-provider AI client, plus shared Blazor RCL (`Mailien.UI`), optional hosted Web UI (`ENABLE_WEB_UI=true`), and `.NET MAUI` mobile scaffold (`Mailien.Mobile`).
- **Phase 4:** Always-on server-side `run_on: server` automations (sandboxed + capability-checked), scheduled sends/snooze/cron digests, and hosted remote MCP (`/mcp`) with scoped `mlm_` bearer tokens and metadata-only audit logging.

## Two-Tier Malleability Architecture

- **Tier A — AOT / Mobile-Safe Declarative Runtime (`Mailien.Domain`, `Mailien.Specs`, `Mailien.Data`, `Mailien.Query`, `Mailien.Crypto`)**:
  Responsive YAML/JSON `WorkspaceSpec` layouts (desktop + mobile), perspectives, keymaps, declarative rules, regex-based Lenses, card templates, and MCP exports. Runs everywhere including iOS (no JIT required).
- **Tier B — Sandboxed Lua Runtime (`Mailien.Scripting`)**:
  Optional Lua rule and extractor scripts executed via `Lua-CSharp` (zero JIT, AOT/mobile-safe) with a strict AST allowlist, read-only metatable-protected host proxies, bounded instruction/time/stack budgets (uncatchable even across `pcall`/`xpcall`), 100 ms regex timeout wrapper, mechanical capability inference, and a read-only Inbox Simulator. Runs everywhere — Desktop, Server, and Mobile.

## Solution Layout

```text
Mailien.slnx
├── src/
│   ├── Mailien.Domain/        # Zero-dependency immutable records, Phase 4 models & contracts (AOT-safe)
│   ├── Mailien.Specs/         # WorkspaceSpec schema, YAML/JSON codec, ComponentRegistry, validator
│   ├── Mailien.Scripting/     # Sandboxed Lua-CSharp engine, declarative evaluator, InboxSimulator
│   ├── Mailien.AI/            # Microsoft.Extensions.AI clients, ScamShield analyzer, Spec Sculptor
│   ├── Mailien.Data/          # SQLite WAL/FTS5/JSON1 LocalDbStore, immutable spec_revisions, 14-key sync
│   ├── Mailien.Query/         # Parameterized MailienQueryParser, SqliteQueryCompiler, ReactiveQueryService
│   ├── Mailien.Crypto/        # BouncyCastle Argon2id + HKDF + XChaCha20-Poly1305 E2EE & CloudSyncClient
│   ├── Mailien.Providers/     # JMAP, Gmail API/PKCE, IMAP/SMTP, CalDAV, CardDAV, iCal, vCard, DemoSeed, SyncEngine
│   ├── Mailien.Intelligence/  # HtmlEmailSanitizer, DomainIntelChecker, ScamShieldEngine, LensRuntime & built-ins
│   ├── Mailien.Mcp/           # JSON-RPC 2.0 MCP server (31 core + 4 sculpting + dynamic exports), Stdio/Unix/HTTP
│   ├── Mailien.AppCore/       # Shared pure-C# UI models, settings, keymaps, starter packs, workspace state
│   ├── Mailien.UI/            # Blazor RCL with MalleableShell, SpecNode, all 13 widgets, CSS
│   ├── Mailien.Desktop.Core/  # Shared desktop runtime, SQLite/settings adapter, OmarchyThemeWatcher, D-Bus bridge, MCP runner
│   ├── Mailien.Desktop/       # AwAUI (0.3.27) self-drawn cross-platform desktop host (Wayland/X11/Win32/macOS, Shadcn, F12 DevTools)
│   ├── Mailien.Server/        # ASP.NET Core (.NET 11) cloud API, Phase 4 automations/jobs/MCP, optional Web UI
│   └── Mailien.Mobile/        # .NET MAUI Blazor Hybrid scaffold (net11.0-android;net11.0-ios; excluded from .slnx)
├── packs/                     # Starter packs (classic-omamail, hey-screener, dev-triage, finance-receipts)
├── deploy/                    # Multi-stage Dockerfile, Traefik & self-hosted Compose files
└── tests/
    ├── Mailien.Specs.Tests/
    ├── Mailien.Scripting.Tests/
    ├── Mailien.Data.Tests/
    ├── Mailien.Providers.Tests/
    ├── Mailien.Mcp.Tests/
    ├── Mailien.UI.Tests/
    ├── Mailien.Desktop.Tests/
    ├── Mailien.Server.Tests/
    └── Mailien.Server.Phase4.Tests/
```

## Build & Test

Requires .NET SDK 11 (`global.json`).

```sh
dotnet build Mailien.slnx -c Release
dotnet test Mailien.slnx -c Release --no-build --logger "console;verbosity=minimal"
```

## Desktop & MCP CLI

```sh
# Launch AwAUI desktop shell seeded with realistic demo mail/calendar/contacts/scam data
dotnet run --project src/Mailien.Desktop -- --demo

# Launch with built-in AwAUI F12 DevTools open (or press F12 at runtime; pass --software to force CPU rendering)
dotnet run --project src/Mailien.Desktop -- --demo --devtools

# Run stdio JSON-RPC 2.0 MCP server (31 core tools + 4 sculpting tools + dynamic WorkspaceSpec exports)
# Diagnostic/audit metadata goes strictly to stderr; stdout carries only JSON-RPC frames.
dotnet run --project src/Mailien.Desktop -- --mcp --demo
```

MCP policy flags (`mcp_allow_send`, `mcp_allow_permanent_delete`) default to `false` (least privilege).

## Server Endpoints

Wire-compatible with Mailien Desktop v0.7.x:
- `GET /healthz`, `GET /readyz` (plus `--healthcheck` CLI probe)
- `POST /v1/auth/start`, `POST /v1/auth/verify`, `POST /v1/auth/refresh`, `POST /v1/auth/logout`, `GET /v1/auth/me`
- `POST /v1/billing/checkout`, `POST /v1/billing/portal`, `POST /v1/webhooks/stripe` (`501 billing_disabled` in `SELF_HOSTED=true`)
- `POST /v1/ai/scam-check` (16 KB cap, 24h verdict dedupe cache, monthly quota, Gemini → OpenRouter fallback)
- `GET /v1/sync`, `POST /v1/sync`, `DELETE /v1/sync` (XChaCha20-Poly1305 E2EE snapshot + delta sync, schema v1 & v2)

Malleable & Phase 4 endpoints:
- `POST /v1/ai/sculpt` — zero-email-content workspace spec sculpting with Lua sandbox diagnostic self-healing loop
- `GET /v1/packs`, `GET /v1/packs/{slug}`, `POST /v1/packs`, `DELETE /v1/packs/{slug}` — pack registry with verified capability manifests
- `GET /v1/automations/spec`, `PUT /v1/automations/spec`, `POST /v1/automations/evaluate` — sandboxed `run_on: server` automations
- `POST /v1/jobs/schedule`, `GET /v1/jobs`, `DELETE /v1/jobs/{id}` — scheduled sends, snooze wakeups, and cron digests
- `POST /v1/mcp/tokens`, `GET /v1/mcp/tokens`, `DELETE /v1/mcp/tokens/{id}`, `GET /v1/mcp/audit` — scoped `mlm_` tokens and metadata-only audit log
- `POST /mcp` — hosted Streamable HTTP MCP endpoint (accepts `mlm_` token or Ed25519 JWT)
- Optional hosted Web UI: set `ENABLE_WEB_UI=true` (defaults to `false`) to serve the interactive Blazor Server `MalleableShell` at `/`.

## Linux & Windows Distributions (`DotnetPackaging`)

Requires [`DotnetPackaging.Tool`](https://github.com/SuperJMN/DotnetPackaging) installed globally (`dotnet tool install --global DotnetPackaging.Tool`).

```sh
# Build all self-contained Linux (Arch/Omarchy, Debian/Ubuntu, Fedora/RPM, AppImage)
# and Windows (setup .exe + portable .zip) distributions
# (NativeAOT on native host OS; cross-packaging Windows from Linux falls back to trimmed single-file ReadyToRun)
./scripts/package-distros.sh
# Optional flags: --arch arm64, --version 0.8.8, --targets arch,deb,rpm,appimage,win-exe,win-zip

# Arch / Omarchy only
./scripts/package-arch.sh

# Install examples (no .NET runtime or JIT required on the target host):
sudo pacman -U artifacts/mailien-0.8.8-1-x86_64.pkg.tar.zst        # Arch / Omarchy
sudo apt install ./artifacts/mailien_0.8.8_amd64.deb               # Debian / Ubuntu
sudo dnf install ./artifacts/mailien-0.8.8-1.x86_64.rpm            # Fedora / openSUSE
chmod +x artifacts/Mailien-0.8.8-x86_64.AppImage && ./artifacts/Mailien-0.8.8-x86_64.AppImage
# Windows: run Mailien-0.8.8-win-x64-setup.exe (or extract Mailien-0.8.8-win-x64-portable.zip)
```

Every push to `main` triggers [`.github/workflows/release.yml`](.github/workflows/release.yml), which builds and tests in `prepare`, packages NativeAOT distributions in parallel on `ubuntu-latest` (`package-linux`) and `windows-latest` (`package-windows`), combines checksums into `SHA256SUMS.txt`, auto-increments the patch version from the latest `vX.Y.Z` tag (or honors a higher `<Version>` in `Mailien.Desktop.csproj` / `workflow_dispatch` override), and publishes a new GitHub Release automatically.

On NVIDIA Linux systems, Mailien automatically falls back to AwAUI's `--software` renderer to avoid blank/transparent Wayland GPU swapchain frames (override with `--gpu` or `AWAUI_RENDERER=vulkan`). Standard Omarchy desktop runtime tools used at runtime (`libsecret` for keyring storage, `wl-clipboard` for Wayland OTP copy, `xdg-utils` for opening links) are already present on Omarchy. To test multi-machine workspace and preference sync, configure the same **Cloud Sync Server URL**, **User ID**, **Auth Token**, and **E2EE Vault Passphrase** under **Settings → Cloud & Sync** on both machines.

## Self-Hosting

```sh
cd deploy
cp .env.selfhost.example .env   # set POSTGRES_PASSWORD and ALLOWED_EMAILS (optional: ENABLE_WEB_UI=true)
docker compose -f docker-compose.selfhost.yml up -d
```

## Mobile Build (`Mailien.Mobile`)

`Mailien.Mobile` is intentionally excluded from `Mailien.slnx` so Linux CI environments do not need Android/iOS workloads installed. It wires the shared SQLite store (`FileSystem.AppDataDirectory/mailien.db`), `.NET MAUI` `SecureStorage` (Android Keystore / iOS Keychain), all mail/calendar/contacts providers, E2EE cloud sync, and mobile thread reader/mailbox drawer UI.

On a machine with `.NET MAUI` workloads and JDK 21–25:

```sh
# Install Android MAUI workload once
dotnet workload install maui-android

# Build signed Release APK (or pass --debug / --install / --launch)
./scripts/build-android.sh
./scripts/build-android.sh --install --launch

# Or invoke dotnet directly (requires JDK 21-25 and Android SDK API 37)
dotnet build src/Mailien.Mobile/Mailien.Mobile.csproj -f net11.0-android -c Release

# iOS (macOS with Xcode required)
dotnet build src/Mailien.Mobile/Mailien.Mobile.csproj -f net11.0-ios -c Release
```
