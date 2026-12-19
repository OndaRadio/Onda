# Security Policy

## Supported Versions

Only the latest stable release of ONDA receives security updates:

| Version | Supported |
|---|---|
| `1.0.0.60` (latest) | Yes |
| `< 1.0.0.60` | No (upgrade to `1.0.0.60`) |

## Scope

This repository covers the **open-source Windows WPF desktop launcher** (`RadioMixer`, `Personal`, `Updates`, and `AccessPage`), licensed under the MIT License.

Proprietary native components bundled in official `ONDA-Windows-x64.zip` releases and hosted ONDA backend services are maintained separately as closed-source components. Security reports affecting either the open-source launcher or official releases / hosted services are welcome through the private reporting channel below.

## Reporting a Vulnerability

**Please do not report security vulnerabilities through public GitHub issues, discussions, or pull requests.**

Instead, report vulnerabilities privately using **GitHub Security Advisories** ("Report a vulnerability" under the repository's **Security** tab).

Please include:

- Affected version (for example `1.0.0.60`, open-source build or official `ONDA-Windows-x64.zip` release)
- Affected component (desktop launcher, local OAuth flow, updater, native component, or service endpoint)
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

- Exit code `0` confirms the installation passes integrity and runtime initialization checks.
- Non-zero exit codes indicate missing, corrupted, or incompatible files.

### 3. Update & Local Storage Security

- **Signed updates:** Official releases verify update manifests with a compile-time pinned **ECDSA P-256** public key, enforce strict monotonic version upgrades (`remote > current`), verify exact SHA-256 digests and sizes before replacing files, and apply updates inside a DPAPI-protected atomic transaction with automatic rollback on failure.
- **Server-side authority:** Authentication, session binding, rate limiting, and access controls are enforced on the server rather than relying solely on client-side checks.
- **Encrypted local storage:** OAuth refresh tokens and session data are encrypted at rest with Windows DPAPI (`CurrentUser` scope) under `%LOCALAPPDATA%\OndaRadio`.
