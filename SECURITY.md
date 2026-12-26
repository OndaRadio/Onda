# Security Policy

## Supported Versions

Only the latest stable release of ONDA receives security updates:

| Version | Supported |
|---|---|
| `1.0.0.74` (latest) | Yes |
| `< 1.0.0.74` | No (upgrade to `1.0.0.74`) |

## Scope

This repository covers the **open-source Windows WPF desktop launcher** (`RadioMixer`, `Personal`, `Updates`, and `AccessPage`), licensed under the MIT License.

Official Windows releases (`ONDA-Windows-x64.zip`) bundle five signed/verified components (`ONDA.exe`, `Onda.Attest.dll`, `RadioPlugin.dll`, `OndaRadioLoader.dll`, and `RadioInjector.exe`). Proprietary native components and hosted ONDA backend services are maintained separately as closed-source components. Security reports affecting either the open-source launcher or official releases / hosted services are welcome through the private reporting channel below.

## Reporting a Vulnerability

**Please do not report security vulnerabilities through public GitHub issues, discussions, or pull requests.**

Instead, report vulnerabilities privately using **GitHub Security Advisories** ("Report a vulnerability" under the repository's **Security** tab).

Please include:

- Affected version (for example `1.0.0.74`, open-source build or official `ONDA-Windows-x64.zip` release)
- Affected component (desktop launcher, local OAuth flow, updater, named-pipe IPC, external playlist importer, native component, or service endpoint)
- Clear reproduction steps or a minimal proof of concept
- Assessed impact and any suggested mitigation

### Response Expectations

- **Initial acknowledgment:** within **72 hours** of receiving a report.
- **Triage & remediation:** we will confirm severity, coordinate a fix timeline, and request coordinated disclosure until a patched release is available.

## Verifying Official Releases

### 1. SHA-256 Archive Verification

Always verify downloaded archives (`ONDA-Windows-x64.zip` or `ONDA-Source-v<Version>.zip`) against the published `.sha256` checksum from the official GitHub Releases page before extracting or running:

```powershell
Get-FileHash .\ONDA-Windows-x64.zip -Algorithm SHA256
```

### 2. Installation Self-Check (`--verify-installation`)

Run the built-in offline verification check against `ONDA.exe`:

```powershell
.\ONDA.exe --verify-installation
```

- Exit code `0` confirms the installation passes integrity, companion binary SHA-256, and runtime initialization checks.
- Non-zero exit codes indicate missing, altered, quarantined, or mismatched files.

## Security Architecture

### 1. Client Attestation & Sender-Constrained Sessions (RFC 9449 DPoP)

- **Native attestation:** Official builds load `Onda.Attest.dll` strictly from the verified application directory (`LOAD_LIBRARY_SEARCH_APPLICATION_DIR`, reparse-point checks on directory ancestry) and verify host binary integrity before participating in challenge-response sign-in.
- **DPoP-bound tokens:** Official sessions bind bearer tokens to a non-exportable local keypair via RFC 9449 **DPoP** proofs with server-enforced nonces, replay protection, and version revocation (`HTTP 426 Upgrade Required`).
- **Server-side authority:** Authentication, session binding, rate limiting, and access controls are enforced on the server rather than relying solely on client-side checks.

### 2. Signed Updates via GitHub Releases (`latest-v2.json`)

- **Offline ECDSA P-256 verification:** The updater verifies the signed `latest-v2.json` manifest against a compile-time pinned **ECDSA P-256** public key and enforces strict monotonic upgrades (`remote > current`).
- **Strict download allowlist & archive hardening:** Release archives are downloaded exclusively from pinned GitHub Releases URLs (`github.com` / `objects.githubusercontent.com` / `release-assets.githubusercontent.com`) with raw-URI validation, exact byte-length and SHA-256 verification, zip-slip protection, and reparse-point rejection across staging and target paths.
- **Atomic transactional install & rollback:** All five release binaries are replaced inside a DPAPI-protected atomic transaction with automatic rollback if verification or swap fails, and updates are deferred whenever a supported game process is running.

### 3. Local Game IPC & Named-Pipe Trust

- **Host & module verification:** Named-pipe communication between `ONDA.exe` and the in-game plugin validates peer process identity, PE integrity, and exact installed `RadioPlugin.dll` identity, including kernel section (`SEC_IMAGE_NO_EXECUTE`) parity checks so NTFS folder renames cannot produce false mismatches or bypass path checks.
- **Safe loader architecture:** In-game integration uses an explicit loader (`OndaRadioLoader.dll`) that loads the verified `RadioPlugin.dll` from ONDA's registered install folder without requiring users to copy full launcher archives into game mod folders.

### 4. External Providers & SSRF Defenses

- **Local OAuth / Sign-In:** Google sign-in uses an ephemeral loopback listener with per-flow CSRF tokens, OIDC nonce binding, strict `Host`/`Origin`/`Sec-Fetch-Site` validation, and strict CSP (`frame-ancestors 'none'`). Spotify and TIDAL integrations use PKCE / device flows without embedding third-party password prompts.
- **Public Apple Music playlist import & sync:** Public playlist reads use zero user credentials or cookies, enforce a strict HTTPS host allowlist (`music.apple.com`, `amp-api.music.apple.com`, and `is[1-5]-ssl.mzstatic.com` for artwork), disable HTTP redirects (`AllowAutoRedirect = false`), enforce strict response size and pagination caps, and never write to Apple Music accounts.

### 5. Encrypted Local Storage & Bounded Footprint

- **Encrypted at rest:** OAuth refresh tokens, session keys, and sensitive local state are encrypted at rest with Windows **DPAPI** (`CurrentUser` scope) under `%LOCALAPPDATA%\OndaRadio`, with strict reparse-point checks on storage ancestry.
- **Automatic hygiene:** Startup and upgrade storage maintenance keeps artwork caches, logs, temporary staging files, and orphaned session files strictly bounded without removing user settings, playlists, or active sessions.
