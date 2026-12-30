# Contributing to Meridian Desk

Thank you for your interest in contributing. Meridian Desk is a .NET 10 WPF desktop application structured around Clean Architecture and Ports & Adapters.

## Prerequisites

- Windows 10 or 11 (x64)
- .NET 10 SDK matching [global.json](global.json)

## Building and testing locally

```powershell
dotnet restore MeridianDesk.slnx --locked-mode
dotnet build MeridianDesk.slnx
dotnet test MeridianDesk.slnx
```

All tests must pass with zero warnings before opening a pull request. Never commit real user vaults, OAuth `client_secret` files, personal exports, or temporary diagnostic logs.

## Where code belongs

- `src/MeridianDesk.Core` — domain entities, pure calculation rules, vault crypto, `.mdvault` header, ports, and `.resx` localization strings. Keep it free of WPF and EF Core dependencies.
- `src/MeridianDesk.Infrastructure` — EF Core persistence, SQLCipher VFS, vault session and upgrade services, deployment, and domain services.
- `src/MeridianDesk.Integrations.Google` — Google OAuth, REST sync, transfers, private vault, and remote compatibility probe.
- `src/MeridianDesk.App` — WPF shell windows (`Shell/`), modular features (`Features/`), ViewModels, converters (`Converters/`), and theme resources.
- `tests/` — pure unit tests in `MeridianDesk.Core.Tests` and integration/SQLCipher/UI tests in `MeridianDesk.Tests`.

## Pull request guidelines

- Keep each PR focused on one clear change.
- Follow Conventional Commits (`feat(scope): ...`, `fix(scope): ...`, `refactor(scope): ...`, `docs: ...`).
- Use synthetic test data only.
- Update `docs/` (English) and `docs/pt-BR/` when changing user-facing behavior or architecture.
