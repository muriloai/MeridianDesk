# Security Policy

Meridian Desk stores sensitive personal and financial records locally. This document explains how the vault protects data, how to verify binaries, and how to report a vulnerability safely.

## Security model

- **Local encryption:** vaults are stored in a single `.mdvault` file combining a readable 4 KB dual-slot header (version, language, currency, default phone country code, last write timestamp) with a SQLCipher database encrypted using a random 32-byte Master Key.
- **Key wrapping:** the Master Key is wrapped independently for your password and your 160-bit recovery key using Argon2id (64 MiB, 3 iterations, parallelism 4) and AES-256-GCM.
- **No backend server:** Google sync communicates directly from your PC using OAuth 2.0 loopback PKCE with your own Google Cloud Desktop App credentials.
- **Portable execution:** automatic diagnostic log files are disabled, and the app does not register itself for Windows startup. The default vault directory remains beside the portable app folder.

## Verifying releases and `e_sqlcipher.dll`

Every release ZIP ships with a `.sha256` checksum file. You can verify the download in PowerShell before running it:

```powershell
Get-FileHash .\MeridianDesk-<version>-win-x64.zip -Algorithm SHA256
```

The native SQLCipher binary (`native/sqlcipher/win-x64/e_sqlcipher.dll`) is pinned to an expected hash in `native/sqlcipher/win-x64/e_sqlcipher.dll.sha256` and can be rebuilt from pinned upstream commits using `native/sqlcipher/build-sqlcipher.ps1`.

## Reporting a vulnerability

If you find a cryptographic flaw, secret leak, vault corruption bug, or OAuth issue, **do not open a public GitHub issue**.

Use GitHub's **Private Vulnerability Reporting** (under the repository's **Security** tab) and include:
1. Affected version or commit hash.
2. Minimal steps to reproduce with synthetic data.
3. Expected vs. actual behavior and security impact.

We will acknowledge reports and coordinate a fix before public disclosure.
