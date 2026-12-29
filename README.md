<img src="assets/icon.png" width="96" height="96" alt="Mailien">

# Malleable Mailien

[![built with: dna](https://img.shields.io/badge/built%20with-dna-512BD4)](https://github.com/VincentH-Net/dotnet-agentic-engineering)
[![.NET 11](https://img.shields.io/badge/.NET-11-512BD4)](https://dotnet.microsoft.com/)
[![UI: AwAUI](https://img.shields.io/badge/UI-AwAUI-0EA5E9)](https://github.com/AwAUI/AwAUI)

A native, malleable, cross-platform, AI-sculptable email, calendar, and contacts platform built on **.NET 11 / C#** and [**AwAUI**](https://github.com/AwAUI/AwAUI) — with direct server-verified sync for Fastmail, Gmail, and IMAP/SMTP, local-first SQLite storage, client-side E2EE sync, built-in MCP, and a self-hostable cloud backend.

**Website:** [mailien.caballus.tech](https://mailien.caballus.tech/) · **Releases:** [GitHub Releases](https://github.com/rheckart/malleable-mailen/releases) · **Self-Hosting Guide:** [Self-Hosting (Docker Compose)](#self-hosting-docker-compose) · **UI Engine:** [AwAUI](https://github.com/AwAUI/AwAUI)

## Highlights

- **Native Self-Drawn Desktop (Powered by [AwAUI](https://github.com/AwAUI/AwAUI)):** A fast, single-binary NativeAOT desktop shell for Linux (Wayland/X11), Windows, and macOS using AwAUI's self-drawn renderer, Shadcn New York controls, Tailwind v4 styling, live Omarchy theme syncing, and built-in `F12` DevTools — no Electron or embedded browser runtime required.
- **Two-Tier Malleability & AI Workspace Sculpting:** Customize layouts, perspectives, keymaps, rules, and inspectable Lenses declaratively in YAML/JSON (`WorkspaceSpec`, AOT/mobile-safe) or extend them with sandboxed, zero-JIT `Lua-CSharp` scripts. Press `Ctrl+K` to sculpt your workspace with AI, preview changes in a read-only Inbox Simulator, and undo/redo any revision with the Spec Time-Machine (`Ctrl+Z` / `Ctrl+Shift+Z`).
- **Self-Hostable Cloud Backend (Docker Compose):** Run your own private .NET 11 `Mailien.Server` + PostgreSQL 16 stack (`SELF_HOSTED=true`) for client-side E2EE cross-device sync, optional server-side AI (Scam Shield & Workspace Sculptor via Gemini, OpenRouter, or local Ollama), `run_on: server` automations, scheduled jobs, hosted remote MCP (`/mcp`), and an optional Blazor Web UI (`ENABLE_WEB_UI=true`) — with zero Stripe config and zero email credentials on the server.
- **Cross-Platform Desktop & Mobile Releases:** Automated NativeAOT packages for Arch/Omarchy, Debian/Ubuntu, Fedora/RPM, AppImage, Windows installer/portable, plus a signed Android APK (Obtainium-friendly) and `.NET MAUI` iOS scaffold.

## Install

Prebuilt, self-contained NativeAOT desktop packages (no `.NET` runtime or JIT required on the target machine) and signed Android APKs are published automatically on [GitHub Releases](https://github.com/rheckart/malleable-mailen/releases) with checksums in `SHA256SUMS.txt`.

| Platform | Release Asset | Install / Run |
| --- | --- | --- |
| **Arch / Omarchy Linux (x64)** | `mailien-<ver>-1-x86_64.pkg.tar.zst` | `sudo pacman -U mailien-<ver>-1-x86_64.pkg.tar.zst` |
| **Debian / Ubuntu (x64)** | `mailien_<ver>_amd64.deb` | `sudo apt install ./mailien_<ver>_amd64.deb` |
| **Fedora / RHEL / openSUSE (x64)** | `mailien-<ver>-1.x86_64.rpm` | `sudo dnf install ./mailien-<ver>-1.x86_64.rpm` |
| **Universal Linux (x64)** | `Mailien-<ver>-x86_64.AppImage` | `chmod +x Mailien-<ver>-x86_64.AppImage && ./Mailien-<ver>-x86_64.AppImage` |
| **Windows (x64 Installer)** | `Mailien-<ver>-win-x64-setup.exe` | Run installer (*unsigned; click More info → Run anyway if SmartScreen prompts*) |
| **Windows (x64 Portable)** | `Mailien-<ver>-win-x64-portable.zip` | Extract and run `mailien.exe` |
| **Android (APK / Obtainium)** | `Mailien-<ver>-android.apk` | Sideload APK or track this repo in Obtainium |

### Quick Install Latest Release (Arch & Omarchy Linux)

```sh
PKG_URL="$(curl -fsSL https://api.github.com/repos/rheckart/malleable-mailen/releases/latest \
  | grep -oE 'https://[^"]+\.pkg\.tar\.zst' | head -n1)"
curl -fLO "$PKG_URL" && sudo pacman -U "./$(basename "$PKG_URL")"
```

> [!NOTE]
> **Linux GPU & Desktop Integration:** On NVIDIA Linux systems, Mailien automatically falls back to AwAUI's `--software` renderer to avoid blank/transparent Wayland GPU swapchain frames (override with `--gpu` or `AWAUI_RENDERER=vulkan`). Runtime desktop helpers (`libsecret` for OS keyring storage, `wl-clipboard` for Wayland OTP copy, `xdg-utils` for opening links) are included out of the box on Omarchy.

## Capabilities

### Mail
- **Fastmail via JMAP:** Connects with a Fastmail JMAP API token, syncs all mailboxes, custom labels, and identities, supports real-time SSE push updates, and preserves custom labels on Archive.
- **Gmail (OAuth PKCE & App Password):** Connect via your own Google Cloud Desktop OAuth loopback PKCE client (Gmail, Calendar, and People APIs) or via IMAP + SMTP with an App Password.
- **Standard IMAP / SMTP:** Works with self-hosted and third-party mail servers via MailKit.
- **Local-First SQLite Engine:** WAL-mode SQLite with FTS5 full-text search, JSON1 lens annotations, immutable `spec_revisions`, and a parameterized query compiler for fast reactive views.
- **One-Time Verification Codes (OTP):** Built-in Verification Code Lens extracts 4–8 digit 2FA codes into a sticky card and desktop notification with one-click **Copy code** and **Copy & delete** actions.
- **Privacy & Security:** Credentials stay in your OS secret store (`libsecret` on Linux, Credential Manager on Windows, Android Keystore / iOS Keychain on mobile), HTML emails are sanitized with AngleSharp (`HtmlSanitizer`), and remote images are blocked by default.

### Calendar, Contacts & Desktop Integration
- **Calendar:** Synchronizes Fastmail CalDAV and Google Calendar with Month / Week / Day / Agenda views, event deduplication, and inline `.ics` invite RSVP support.
- **Contacts:** Synchronizes Fastmail CardDAV and Google People address books with search, editing, and compose recipient autocomplete.
- **Live Omarchy Theming & D-Bus:** Follows Omarchy theme updates live, handles `mailto:` links, sends desktop notifications, and supports `--background` headless sync & JMAP SSE push mode.
- **Built-in F12 DevTools:** Press `F12` at runtime (or launch with `--devtools`) to inspect AwAUI layout and styles directly inside the desktop app.

### Malleable Workspaces, Lenses & Starter Packs
- **Tier A — Declarative Runtime (AOT / Mobile-Safe):** Responsive desktop + mobile `WorkspaceSpec` YAML/JSON layouts, perspectives, keymaps, declarative rules, regex Lenses, 13 dynamic widgets, card templates, and MCP tool exports.
- **Tier B — Sandboxed Lua Runtime (`Lua-CSharp`):** Zero-JIT, AOT/mobile-safe Lua scripting with a strict AST allowlist, read-only metatable-protected host proxies, uncatchable instruction/time/stack budgets (even across `pcall`/`xpcall`), 100 ms regex timeouts, mechanical capability inference, and a read-only Inbox Simulator.
- **Built-in Starter Packs (`packs/`):**
  - `classic-omamail` — Keyboard-first 3-pane desktop layout with single-pane mobile adaptation and live Omarchy theming
  - `hey-screener` — New-sender Screener queue, The Feed for newsletters, and Paper Trail for receipts
  - `dev-triage` — GitHub PRs, CI noise, and production outage alerts with custom Lua rules and MCP exports
  - `finance-receipts` — Extracts vendors, invoice numbers, and totals into a table next to the reader
  - `auto-label-inbox` — Keeps mail in Inbox and classifies unlabeled messages into your existing Gmail & Fastmail labels

### Scam Shield (Local Heuristics + BYOK or Self-Hosted AI)
- **Local-First Phishing Detection:** Inspects sender/contact mismatches, display-name lookalikes, SPF/DKIM/DMARC authentication, and domain intelligence locally at zero cost.
- **Hot-Swappable BYOK AI:** Configure your own API key (Gemini, OpenAI, OpenRouter, Anthropic, or local Ollama) in **Settings (`Ctrl+,`)** for AI-assisted scam triage and workspace sculpting — or route through your self-hosted backend.

### Built-in MCP Server (Local Stdio & Hosted Remote HTTP)
Mailien ships a JSON-RPC 2.0 Model Context Protocol (MCP) server exposing **31 core tools**, **4 workspace sculpting tools**, and any **dynamic tools exported by your active `WorkspaceSpec`** — covering mail, drafts, calendar, contacts, scam inspection, and live workspace customization.

- **Local Stdio Transport (Recommended for Antigravity, Claude Desktop, Claude Code, Cursor, T3 Code):**
  ```json
  {
    "mcpServers": {
      "mailien": {
        "command": "mailien",
        "args": ["--mcp"]
      }
    }
  }
  ```
  Diagnostics and audit output go strictly to `stderr`; `stdout` carries only JSON-RPC frames. Least-privilege policy flags (`mcp_allow_send`, `mcp_allow_permanent_delete`) default to `false`. Try it safely against fictional sample data with `mailien --mcp --demo`.
- **Hosted Remote Streamable HTTP (`/mcp`):** Self-hosted servers expose `POST /mcp` authenticated with scoped `mlm_` bearer tokens (managed via `/v1/mcp/tokens`) and metadata-only audit logging (`/v1/mcp/audit`).

---

## Self-Hosting (Docker Compose)

Run your own private **Mailien Cloud** backend (`Mailien.Server` on .NET 11 + PostgreSQL 16) with Docker Compose for **end-to-end encrypted cross-device sync**, **always-on server automations & scheduled jobs**, **hosted remote MCP (`/mcp`)**, optional **server-side AI** (Scam Shield & Workspace Sculptor), and an optional **Web UI** — with no Stripe account, no SaaS dependency, and **zero email credentials or plaintext email bodies stored on the server**.

### Prerequisites

- **Docker Engine** and **Docker Compose v2** (`docker compose version`)
- **Git** (to clone this repository and build the server image from `deploy/Dockerfile`)
- *(Optional, for multi-device sync)* A reverse proxy for HTTPS such as **Tailscale Serve**, **Caddy**, or **Traefik**

### 1. Clone & Configure `.env`

```sh
git clone https://github.com/rheckart/malleable-mailen.git
cd malleable-mailen/deploy
cp .env.selfhost.example .env
chmod 600 .env
```

Edit `deploy/.env` and set the two required values:

- **`POSTGRES_PASSWORD`** — Use a long random secret (for example, `openssl rand -hex 24`).
- **`ALLOWED_EMAILS`** — Comma-separated list of email addresses permitted to sign in (for example, `you@example.com` or `you@example.com,partner@example.com`).

> [!NOTE]
> To allow open registration on a private network instead of maintaining an allowlist, set `ALLOW_OPEN_REGISTRATION=true` in `.env` (keep at least your own email in `ALLOWED_EMAILS`, or remove the `:?` requirement on `ALLOWED_EMAILS` in [`deploy/docker-compose.selfhost.yml`](deploy/docker-compose.selfhost.yml)).

### 2. Build & Start the Stack

From the `deploy/` directory:

```sh
docker compose -f docker-compose.selfhost.yml up -d --build
```

Verify both containers are running and healthy:

```sh
docker compose -f docker-compose.selfhost.yml ps
curl http://127.0.0.1:8080/healthz
# {"ok":true,"self_hosted":true}
curl http://127.0.0.1:8080/readyz
# {"ok":true,"db":"up"}
```

On first startup, `mailien-api` automatically:
1. Connects to PostgreSQL (`mailien_cloud`) and applies idempotent schema migrations.
2. Generates and persists an Ed25519 JWT signing key at `/data/jwt_ed25519.pem` inside the `mailien_data` Docker volume (unless you supply `JWT_ED25519_PRIVATE_KEY_B64`).
3. Enables self-hosted mode (`SELF_HOSTED=true`), disabling all Stripe billing endpoints (`501 billing_disabled`) and granting active self-hosted access to addresses in `ALLOWED_EMAILS`.
4. Runs hardened container defaults (`read_only: true`, `no-new-privileges`, `cap_drop: [ALL]`, non-root UID `10001`, 384 MiB memory limit, bound to `127.0.0.1:8080`).

### 3. Get Your 6-Digit Sign-In Code (OTP)

When `SMTP_HOST` is unset, `SMTP_MODE` defaults to `log` and writes 6-digit passwordless sign-in codes directly to the container's JSON logs instead of sending email.

Tail the server logs while signing in from Mailien Desktop:

```sh
docker compose -f docker-compose.selfhost.yml logs -f mailien-api
```

Look for the `"Mailien self-hosted sign-in challenge created."` log line containing `Email`, `Code`, and `ChallengeId`. Codes expire after 10 minutes.

### 4. Connect Mailien Desktop & Enable E2EE Sync

1. Open Mailien Desktop and press **`Ctrl+,`** to open **Settings**, then switch to the **Cloud & Sync** tab.
2. Under **Cloud Sync Server URL**, enter your server URL (e.g., `http://127.0.0.1:8080` locally, or your HTTPS URL from Step 5 for multi-device sync) and click **Save URL**.
3. Under **Account Sign-In**, enter an email address listed in `ALLOWED_EMAILS` and click **Send Sign-In Code**.
4. Copy the 6-digit code from `docker compose logs` (or your inbox if SMTP is configured), paste it into **6-Digit Verification Code**, and click **Verify & Sign In**.
5. Enter an **E2EE Vault Passphrase** (stored strictly in your OS keyring — never sent to the server) and click **Sync Vault Now**.
6. On every other desktop or mobile device, enter the same **Cloud Sync Server URL**, sign in with the same email, and enter the **same E2EE Vault Passphrase** — the KDF salt syncs automatically. Once configured, the top-bar **Sync** button keeps your encrypted vault, workspace specs, custom packs, trusted senders, and preferences in sync across devices.

> [!IMPORTANT]
> **Zero-Knowledge Encryption:** Sync payloads are encrypted client-side with `Argon2id` + `HKDF-SHA256` + `XChaCha20-Poly1305` before leaving your device. The server only stores opaque ciphertext and cannot recover a lost passphrase — save yours in a password manager.

### 5. Expose Over HTTPS for Multi-Device Sync

`docker-compose.selfhost.yml` binds to `127.0.0.1:8080` by default so your instance is never exposed unencrypted on a public interface. Pick one of the options below for HTTPS access across your devices:

#### Option A: Tailscale Serve (Private Tailnet, Zero Open Ports)

```sh
tailscale serve --bg 8080
```

Set `APP_BASE_URL` and `WEB_BASE_URL` in `deploy/.env` to your `https://<node>.<tailnet>.ts.net` URL, restart the stack, and point every Tailnet device at that URL:

```sh
docker compose -f docker-compose.selfhost.yml up -d
```

#### Option B: Caddy (Automatic Let's Encrypt)

Point DNS for `mail.example.com` at your server and add to `/etc/caddy/Caddyfile`:

```caddyfile
mail.example.com {
    reverse_proxy 127.0.0.1:8080
}
```

Reload Caddy (`sudo systemctl reload caddy`), set `APP_BASE_URL=https://mail.example.com` and `WEB_BASE_URL=https://mail.example.com` in `deploy/.env`, and run `docker compose -f docker-compose.selfhost.yml up -d`.

#### Option C: Traefik

See [`deploy/docker-compose.yml`](deploy/docker-compose.yml) for reference Traefik v3 TLS + security header + rate-limit labels, or add a `docker-compose.override.yml` attaching `mailien-api` to your external Traefik network targeting port `8080` and set `APP_BASE_URL=https://mail.example.com` in `deploy/.env`.

### 6. Optional Self-Hosted Features

#### Sync-Only Mode (Default) vs. Server-Side AI Proxy

Leaving `GEMINI_*` and `OPENROUTER_*` unset runs the server in **Sync-Only Mode** (`/v1/ai/scam-check` returns `503`, while Mailien Desktop continues using local Scam Shield heuristics and your own local BYOK AI settings).

To enable server-side AI for both **Scam Shield (`/v1/ai/scam-check`)** and the **AI Workspace Sculptor (`/v1/ai/sculpt`)**, add one or more providers to `deploy/.env` and run `docker compose -f docker-compose.selfhost.yml up -d`:

- **Google Gemini:**
  ```dotenv
  GEMINI_API_KEY=AIza...
  GEMINI_MODEL=gemini-2.5-flash
  ```
- **OpenRouter (also used as automatic fallback when both Gemini and OpenRouter are set):**
  ```dotenv
  OPENROUTER_API_KEY=sk-or-...
  OPENROUTER_MODEL=google/gemini-2.5-flash
  ```
- **Local Ollama / OpenAI-Compatible Server** (`docker-compose.selfhost.yml` maps `host.docker.internal` to the host gateway on Linux):
  ```dotenv
  OPENROUTER_BASE_URL=http://host.docker.internal:11434/v1
  OPENROUTER_MODEL=llama3.2
  # OPENROUTER_API_KEY=   # leave empty for local Ollama; set if your proxy requires a Bearer token
  ```

`AI_MONTHLY_QUOTA_PRO` defaults to `100000` in self-hosted mode.

#### Outbound SMTP for Login Codes

To email 6-digit OTP sign-in codes instead of reading `docker compose logs`, configure SMTP in `deploy/.env`:

```dotenv
SMTP_MODE=smtp
SMTP_HOST=smtp.example.com
SMTP_PORT=587
SMTP_USER=your-user
SMTP_PASS=your-password
SMTP_FROM=Mailien <auth@example.com>
```

When `SMTP_HOST` is non-empty, `SMTP_MODE` defaults to `smtp`. Leave `SMTP_USER` and `SMTP_PASS` empty for an unauthenticated local relay; port `465` automatically uses implicit TLS (`SslOnConnect`) and port `587` uses STARTTLS.

#### Optional Hosted Web UI

To serve the interactive Blazor Server `MalleableShell` at `/` alongside the JSON API, add this to `deploy/.env` and restart:

```dotenv
ENABLE_WEB_UI=true
```

#### Hosted Remote MCP (`/mcp`)

Once authenticated with an Ed25519 JWT from `/v1/auth/verify`, you can mint scoped `mlm_` bearer tokens via `POST /v1/mcp/tokens`, review metadata-only audit events via `GET /v1/mcp/audit`, and connect remote MCP clients to `POST https://mail.example.com/mcp`.

#### Key Self-Hosted Environment Variables

| Variable | Required | Default | Purpose |
| --- | --- | --- | --- |
| `POSTGRES_PASSWORD` | Yes | — | Password for the bundled PostgreSQL 16 database |
| `ALLOWED_EMAILS` | Yes* | — | Comma-separated email allowlist (*unless `ALLOW_OPEN_REGISTRATION=true`) |
| `ALLOW_OPEN_REGISTRATION` | No | `false` | Permit any email to sign in on a private network |
| `MAILIEN_BIND_ADDR` / `MAILIEN_PORT` | No | `127.0.0.1` / `8080` | Host interface and port bound by Docker Compose |
| `APP_BASE_URL` / `WEB_BASE_URL` | No | `http://localhost:8080` | Public HTTPS URLs used for JWT issuer and verification links |
| `ENABLE_WEB_UI` | No | `false` | Serve the interactive Blazor Server `MalleableShell` at `/` |
| `JWT_ED25519_PRIVATE_KEY_B64` | No | Auto-generated | Explicit base64 Ed25519 PEM key (auto-created in `/data/jwt_ed25519.pem` if omitted) |
| `SMTP_MODE` / `SMTP_HOST` / `SMTP_PORT` / `SMTP_FROM` | No | `log` | Switch from container-log OTP codes to outbound SMTP email |
| `GEMINI_API_KEY` / `OPENROUTER_API_KEY` / `OPENROUTER_BASE_URL` | No | Unset | Enable server-side AI proxy (Gemini, OpenRouter, or local Ollama) |
| `AI_MONTHLY_QUOTA_PRO` | No | `100000` | Monthly server AI request cap per user in self-hosted mode |
| `LOG_LEVEL` | No | `info` | Structured JSON log level (`debug`, `info`, `warn`, `error`) |

### 7. Updating, Backups & Restore

#### Updating

```sh
cd malleable-mailen
git pull
cd deploy
docker compose -f docker-compose.selfhost.yml up -d --build
```

#### Backing Up

The `mailien_pgdata` volume stores users, sessions, automations, scheduled jobs, packs, and encrypted sync blobs. The `mailien_data` volume stores the auto-generated `/data/jwt_ed25519.pem` signing key.

```sh
cd malleable-mailen/deploy

# Dump PostgreSQL database
docker compose -f docker-compose.selfhost.yml exec -T postgres \
  pg_dump -U mailien -Fc mailien_cloud > "mailien-$(date -u +%F).dump"

# Optional: back up the auto-generated JWT key (if lost, a new key is generated and devices just re-verify via OTP)
docker compose -f docker-compose.selfhost.yml cp mailien-api:/data/jwt_ed25519.pem ./jwt_ed25519.pem
chmod 600 ./jwt_ed25519.pem
```

#### Restoring

```sh
cd malleable-mailen/deploy
docker compose -f docker-compose.selfhost.yml exec -T postgres \
  pg_restore -U mailien -d mailien_cloud --clean --if-exists < mailien-YYYY-MM-DD.dump
```

<details>
<summary><strong>Server API Endpoints Reference</strong></summary>

Wire-compatible with Mailien Desktop v0.7.x:
- `GET /healthz`, `GET /readyz` (plus `--healthcheck` CLI probe)
- `POST /v1/auth/start`, `POST /v1/auth/verify`, `POST /v1/auth/refresh`, `POST /v1/auth/logout`, `GET /v1/auth/me`
- `POST /v1/billing/checkout`, `POST /v1/billing/portal`, `POST /v1/webhooks/stripe` (`501 billing_disabled` when `SELF_HOSTED=true`)
- `POST /v1/ai/scam-check` (16 KB cap, 24h verdict dedupe cache, monthly quota, Gemini → OpenRouter fallback)
- `GET /v1/sync`, `POST /v1/sync`, `DELETE /v1/sync` (XChaCha20-Poly1305 E2EE snapshot + delta sync, schema v1 & v2)

Malleable & Phase 4 endpoints:
- `POST /v1/ai/sculpt` — zero-email-content workspace spec sculpting with Lua sandbox self-healing loop
- `GET /v1/packs`, `GET /v1/packs/{slug}`, `POST /v1/packs`, `DELETE /v1/packs/{slug}` — pack registry with verified capability manifests
- `GET /v1/automations/spec`, `PUT /v1/automations/spec`, `POST /v1/automations/evaluate` — sandboxed `run_on: server` automations
- `POST /v1/jobs/schedule`, `GET /v1/jobs`, `DELETE /v1/jobs/{id}` — scheduled sends, snooze wakeups, and cron digests
- `POST /v1/mcp/tokens`, `GET /v1/mcp/tokens`, `DELETE /v1/mcp/tokens/{id}`, `GET /v1/mcp/audit` — scoped `mlm_` tokens and metadata-only audit log
- `POST /mcp` — hosted Streamable HTTP MCP endpoint (accepts `mlm_` token or Ed25519 JWT)

</details>

---

## Keyboard Shortcuts

Defaults from `classic-omamail` and built-in shell bindings (fully customizable via `WorkspaceSpec.keymaps`):

| Key | Action |
| --- | --- |
| `Ctrl+1` / `Ctrl+2` / `Ctrl+3` | Switch between Mail, Calendar, and Contacts (or `Ctrl+1`..`9` for custom perspectives) |
| `j` / `k` | Next / previous conversation |
| `PgUp` / `PgDn` / `Home` / `End` | Scroll active list or email by page / jump to top or bottom |
| `e` | Archive conversation (keeps custom labels) |
| `#` | Move to Trash |
| `s` / `u` | Toggle star / toggle unread |
| `c` | Compose new message |
| `Ctrl+K` | Open AI Workspace Sculptor |
| `Ctrl+Z` / `Ctrl+Shift+Z` (`Ctrl+Y`) | Spec Time-Machine Undo / Redo |
| `Ctrl+,` | Open Settings (Accounts, AI, Cloud & Sync, Workspace YAML, MCP) |
| `F12` | Toggle AwAUI DevTools panel |

---

## Build, Test & Package from Source

Requires **.NET SDK 11** (`global.json`).

```sh
dotnet build Mailien.slnx -c Release
dotnet test Mailien.slnx -c Release --no-build --logger "console;verbosity=minimal"
```

### Desktop, Background & MCP CLI

```sh
# Launch AwAUI desktop shell seeded with fictional demo mail/calendar/contacts/scam data
dotnet run --project src/Mailien.Desktop -- --demo

# Launch with built-in AwAUI F12 DevTools open (pass --software for CPU rendering or --gpu to force GPU)
dotnet run --project src/Mailien.Desktop -- --demo --devtools

# Run headless background sync & JMAP SSE push loop
dotnet run --project src/Mailien.Desktop -- --background

# Run stdio JSON-RPC 2.0 MCP server (31 core + 4 sculpting + dynamic WorkspaceSpec exports)
dotnet run --project src/Mailien.Desktop -- --mcp --demo
```

### Linux & Windows Packaging (`DotnetPackaging`)

Requires [`DotnetPackaging.Tool`](https://github.com/SuperJMN/DotnetPackaging) (`dotnet tool install --global DotnetPackaging.Tool`):

```sh
# Build all Linux (Arch/Omarchy, Debian/Ubuntu, Fedora/RPM, AppImage) and Windows (setup .exe + portable .zip) packages
# (NativeAOT on native host OS; cross-packaging Windows from Linux falls back to trimmed single-file ReadyToRun)
./scripts/package-distros.sh
# Optional flags: --arch arm64, --version 0.8.13, --targets arch,deb,rpm,appimage,win-exe,win-zip

# Arch / Omarchy only
./scripts/package-arch.sh
```

### Mobile Build (`Mailien.Mobile`)

`Mailien.Mobile` is intentionally excluded from `Mailien.slnx` so Linux CI builds do not require Android/iOS workloads. It shares the SQLite store (`FileSystem.AppDataDirectory/mailien.db`), `.NET MAUI` `SecureStorage` (Android Keystore / iOS Keychain), mail/calendar/contacts providers, and E2EE cloud sync.

On a machine with `.NET MAUI` workloads and JDK 21–25:

```sh
dotnet workload install maui-android

# Build signed Release APK (or pass --debug / --install / --launch)
./scripts/build-android.sh
./scripts/build-android.sh --install --launch

# Or invoke dotnet directly (requires JDK 21-25 and Android SDK API 37)
dotnet build src/Mailien.Mobile/Mailien.Mobile.csproj -f net11.0-android -c Release

# iOS (macOS with Xcode required)
dotnet build src/Mailien.Mobile/Mailien.Mobile.csproj -f net11.0-ios -c Release
```

<details>
<summary><strong>Solution Layout</strong></summary>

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
│   ├── Mailien.Desktop/       # AwAUI self-drawn cross-platform desktop host (Wayland/X11/Win32/macOS, Shadcn, F12 DevTools)
│   ├── Mailien.Server/        # ASP.NET Core (.NET 11) cloud API, Phase 4 automations/jobs/MCP, optional Web UI
│   └── Mailien.Mobile/        # .NET MAUI Blazor Hybrid mobile app (net11.0-android;net11.0-ios; excluded from .slnx)
├── packs/                     # Starter packs (classic-omamail, hey-screener, dev-triage, finance-receipts, auto-label-inbox)
├── deploy/                    # Multi-stage Dockerfile, Traefik & self-hosted Compose files
├── scripts/                   # NativeAOT distro packaging & Android APK build scripts
└── tests/                     # Specs, Scripting, Data, Providers, Mcp, UI, Desktop, Server & Phase 4 test suites
```

</details>

---

## Hat Tip & Acknowledgements

A huge hat tip to the [**AwAUI**](https://github.com/AwAUI/AwAUI) repository and crew ([awaui.com](https://awaui.com))! Mailien's cross-platform desktop app is powered by AwAUI's pure-C#, self-drawn rendering engine, `.awaui` declarative markup, Tailwind v4 + Shadcn New York component stack, NativeAOT friendliness, and built-in `F12` DevTools. Building a fast, native-feeling desktop client across Linux, Windows, and macOS without shipping a web browser engine wouldn't be the same without the work the AwAUI team and contributors put into it.

Thanks as well to the maintainers of [`Lua-CSharp`](https://github.com/nuskey8/Lua-CSharp), [`DotnetPackaging`](https://github.com/SuperJMN/DotnetPackaging), [`MailKit`](https://github.com/jstedfast/MailKit), and the original Omarchy / [Mailien](https://github.com/rheckart/mailien) prototype that inspired the flat, keyboard-first design.

## License

MIT License.
