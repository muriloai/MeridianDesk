# Manual Release Guide

*English · [Português (Brasil)](pt-BR/RELEASING.md) · [Docs Index](README.md)*

Meridian Desk releases are cut and published **manually** from a clean local Windows x64 machine. This keeps release timing deliberate, avoids empty automated releases after routine commits, and lets you inspect the exact ZIP before publishing it on GitHub Releases.

## Release pipeline at a glance

```mermaid
flowchart LR
    Bump["1. Update Version\nDirectory.Build.props"] --> Build["2. Run publish-win-x64.ps1\nLocked Restore · Release Tests\nHash Check · ZIP · --smoke"]
    Build --> Inspect["3. Verify Output\ndist/MeridianDesk-X.Y.Z-win-x64.zip\n+ .sha256"]
    Inspect --> Tag["4. Tag & GitHub Release\nUpload ZIP + .sha256\nWrite Release Notes"]
    Tag --> Clean["5. Clean Workspace\nclean-workspace.ps1"]
```

## Prerequisites

- Clean `git status` on the commit you intend to release.
- Windows 10/11 x64 with the .NET 10 SDK matching [global.json](../global.json).
- Verified `native/sqlcipher/win-x64/e_sqlcipher.dll` matching `e_sqlcipher.dll.sha256`.

## Step 1 — Set the release version

Update `<Version>`, `<AssemblyVersion>`, and `<FileVersion>` in [Directory.Build.props](../Directory.Build.props) using SemVer (for example `1.0.2`), then commit the version bump.

## Step 2 — Build, test, package, and smoke-validate locally

Run the packaging script from the repository root:

```powershell
.\scripts\publish-win-x64.ps1
```

What the script enforces automatically before creating the final output:
1. Validates `LICENSE`, `THIRD-PARTY-NOTICES.txt`, and the SHA-256 hash of `native/sqlcipher/win-x64/e_sqlcipher.dll`.
2. Runs `dotnet restore MeridianDesk.slnx --locked-mode` and `dotnet test MeridianDesk.slnx -c Release --no-restore`.
3. Publishes a self-contained `win-x64` build into an isolated temporary staging folder.
4. Verifies `MeridianDesk.exe` version metadata, `e_sqlcipher.dll` hash, and zero forbidden files (no `.ps1`, `.log`, credentials, or vault files).
5. Builds `dist\MeridianDesk-<version>-win-x64.zip` and `dist\MeridianDesk-<version>-win-x64.zip.sha256`.
6. Extracts the ZIP to a separate temp folder and runs `MeridianDesk.exe --smoke`, confirming exit code `0` and zero leftover files.

*(If you need to overwrite an existing local output for the same version, pass `-Force`.)*

## Step 3 — Verify checksums and publish on GitHub Releases

1. Confirm the generated files exist in `dist/`:
   - `MeridianDesk-<version>-win-x64.zip`
   - `MeridianDesk-<version>-win-x64.zip.sha256`
2. Tag the release commit and push the tag:
   ```powershell
   git tag -a v<version> -m "Release v<version>"
   git push origin v<version>
   ```
3. On GitHub, go to **Releases → Draft a new release**, select tag `v<version>`, write a clear summary of user-facing changes, and attach both the `.zip` and `.zip.sha256` files.
4. Include a short checksum verification snippet in the release notes so users can verify the download (and know why Windows SmartScreen may appear on unsigned community binaries):
   ```powershell
   Get-FileHash .\MeridianDesk-<version>-win-x64.zip -Algorithm SHA256
   ```

## Step 4 — Clean up local build artifacts

Once the release is live, remove `dist/` and any temporary test logs:

```powershell
.\scripts\clean-workspace.ps1
```
