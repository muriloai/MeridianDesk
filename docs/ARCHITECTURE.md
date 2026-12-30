# Architecture

*English · [Português (Brasil)](pt-BR/ARCHITECTURE.md) · [Docs Index](README.md)*

Meridian Desk is a Windows desktop application built with WPF on .NET 10. It follows Clean Architecture with Ports & Adapters and MVVM so domain logic stays independent of UI, database drivers, and external APIs.

## How the projects depend on each other

```mermaid
flowchart LR
    App["MeridianDesk.App\nWPF · Shell · Features\nViewModels · Tray · Dock"]
    Infra["MeridianDesk.Infrastructure\nEF Core · SQLCipher VFS\nVault · Deployment · Services"]
    Google["MeridianDesk.Integrations.Google\nOAuth PKCE · REST · Private Vault\nTransfers · Compatibility Probe"]
    Core["MeridianDesk.Core\nDomain · Pure Rules\nVaultCrypto · MdVaultHeader · Ports"]

    App --> Infra
    App --> Google
    App --> Core
    Google --> Infra
    Google --> Core
    Infra --> Core
```

| Project | Responsibility |
| :--- | :--- |
| `src/MeridianDesk.Core` | Domain entities, pure calculators (cents, billing cycles, recurrences, phone normalization), `VaultCrypto`, `MdVaultHeader`, `.resx` strings, and integration ports. No WPF or EF Core references. |
| `src/MeridianDesk.Infrastructure` | SQLCipher + EF Core persistence (`MdVaultVfs`), `VaultSessionService`, `VaultInspector`, `VaultRecordComparisonService`, `AppDeploymentEnvironment`, and domain services (`Today`, `Alerts`, `Finance`, `Focus`, `Notes`, `People`, `Subscriptions`, `Accounts`, `Sync`). |
| `src/MeridianDesk.Integrations.Google` | Google provider wired through `IAccountProviderIntegration`: loopback OAuth 2.0 PKCE, REST sync, conflict audit, cross-account transfers, Drive private vault, and remote compatibility probing. |
| `src/MeridianDesk.App` | Composition root (`App.xaml.cs`), windows in `Shell/`, modular features in `Features/`, ViewModels, domain-split converters, tray/idle services, and background alert worker. |
| `tests/MeridianDesk.Core.Tests` | Pure unit tests on `net10.0` with no WPF or native DLL dependency. |
| `tests/MeridianDesk.Tests` | Integration, real SQLCipher, concurrency, vault portability/comparison, provider decoupling, focus dock, and ViewModel tests on `net10.0-windows`. |

## How `.mdvault` stores and protects data

Each vault is a single file (default `vaults\vault.v1.0.mdvault`). The first 4 KB hold a mirrored dual-slot header readable before login, and the encrypted SQLCipher database starts at byte offset `4096` through the native `mdvault` VFS (`MdVaultVfs`).

![Inside a .mdvault file](images/mdvault-structure.png)

```mermaid
flowchart LR
    subgraph File["Single .mdvault File"]
        direction LR
        H["4 KB Dual-Slot Header\nSchemaVersion · SeriesLabel\nMinAppVersion · VaultId\nUiLanguage · DialCode\nLastDataWriteAtUtc"]
        DB["SQLCipher Database (+4096 bytes)\nNative 'mdvault' VFS · WAL FULL\nEF Core Tables · VaultSettings (CurrencyCode) · _vault_schema_history"]
    end

    Pwd["Password or Recovery Key"] --> KDF["Argon2id (64 MiB)"]
    KDF --> KEK["KEK (AES-256-GCM)"]
    KEK -->|Unwraps| MK["32-byte Master Key"]
    MK -->|PRAGMA key| DB
```

`VaultCrypto` generates a random 32-byte Master Key at vault creation and wraps it separately for your password and your 160-bit recovery key. Changing your password only rewraps the password envelope without re-encrypting the database.

If a vault's header reports a newer `SchemaVersion` than the running app supports, or an unsupported format, the app refuses to open it without modifying the file and keeps the pre-login comparative backup restore screen available.

When running from a portable folder or USB drive, `AppDeploymentEnvironment` selects the portable mode. The app suppresses automatic diagnostic log files, skips Windows startup registration, and keeps the default vault directory beside the app. Settings and About show the detected deployment mode.

![Portable mode vs user-profile installation](images/portable-vs-installed.png)

## Unlock, session, and locking flow

```mermaid
sequenceDiagram
    actor User
    participant Gate as VaultGateViewModel (Pre-Login)
    participant Vault as VaultSessionService
    participant App as MainViewModel (Unlocked)

    User->>Gate: Choose language or enter password
    Gate->>Vault: UnlockWithPasswordAsync(password)
    Vault->>Vault: Acquire lock + Argon2id + AES-GCM unwrap
    Vault-->>App: Active IUnlockedVaultSession
    App->>App: Load workspace and start IdleLockMonitor / Worker
    Note over App,Vault: Ctrl+Shift+L or idle clears sensitive UI state and returns to Gate
```

## Manual Google sync (Pull-before-Push)

Background workers only reconcile local alerts. Google sync runs strictly on demand when you trigger it.

```mermaid
flowchart LR
    Start["Click Sync"] --> Probe["GoogleCompatibilityProbe\nCheck remote manifest"]
    Probe --> Pull["1. Incremental Pull\n(syncToken / ETag)"]
    Pull --> Check{"Local edit +\nremote ETag changed?"}
    Check -->|Yes| Conflict["Block Push (NeedsAttention)\nSave 3-way conflict snapshot"]
    Conflict --> Resolve["Resolve in Audit view\nKeep Local · Use Cloud · Merge"]
    Check -->|No| Push["2. Push Outbox\nPending upserts / deletes"]
    Push --> Done["Update BaseSnapshot,\nETag & SyncToken"]
```

For private vault backups on Google Drive, `GooglePrivateVaultSyncService` uses an encrypted remote manifest (`meridian-remote-head.json`) and manages snapshots in `PrivateVaultDecisionEngine`.

## Data domains (`MeridianDeskDbContext`)

Entity Framework mappings are split by domain in `src/MeridianDesk.Infrastructure/Persistence/Configurations/`.

```mermaid
erDiagram
    Person ||--o{ PersonPhone : "phones"
    Person ||--o{ PersonEmail : "emails"
    Person ||--o{ PersonProvenance : "origin"

    ConnectedAccount ||--o{ CalendarSource : "calendars"
    ConnectedAccount ||--o{ TaskListSource : "task lists"
    ConnectedAccount ||--o{ SyncOutboxItem : "outbox"
    CalendarSource ||--o{ ScheduleEvent : "events"
    TaskListSource ||--o{ TodoTask : "tasks"

    PaymentAccount ||--o{ Purchase : "purchases"
    Purchase ||--o{ FinancialObligation : "installments"
    FinancialObligation ||--o{ SettlementEntry : "settlements"

    SubscriptionItem ||--o{ SubscriptionNote : "notes"
    NoteGroup ||--o{ NoteItem : "items"
    AlertItem ||--o{ AlertHistoryEntry : "history"
```

## Directory map

| Path | Responsibility |
| :--- | :--- |
| `src/MeridianDesk.Core/` | Domain models, pure calculators, `VaultCrypto`, `MdVaultHeader`, `Ports/`, `Resources/` (EN / PT-BR). |
| `src/MeridianDesk.Infrastructure/` | `Persistence/` (EF Core + `MdVaultVfs`), `Vault/`, `DataTransfer/` (CSV, `.xlsx`, JSON & Copy/Move), `Deployment/`, `Sync/`, `Accounts/`, `Alerts/`, `Finance/`, `Focus/`, `Notes/`, `People/` (incl. `Import/`), `Subscriptions/`, `Today/`. |
| `src/MeridianDesk.Integrations.Google/` | `Auth/`, `Rest/`, `Sync/`, `PrivateVault/`, `Transfers/`, `DependencyInjection/`. |
| `src/MeridianDesk.App/` | `Shell/` (`MainWindow`, `FocusDockWindow`, `FloatingBannerWindow`), `Features/` (`Finance/`, `VaultGate/`), `ViewModels/`, `Services/`, `Converters/`, `Resources/`, `Assets/`. |
| `native/sqlcipher/` | Reproducible C++ build script, `win-x64/e_sqlcipher.dll`, and `.sha256` checksum. |
| `scripts/` | `publish-win-x64.ps1` (build, tests, ZIP, smoke test) and `clean-workspace.ps1` (local maintenance cleanup). |
| `tests/` | `MeridianDesk.Core.Tests/`, `MeridianDesk.Tests/`, and `Fixtures/`. |
