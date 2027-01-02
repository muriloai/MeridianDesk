<h1 align="center">
  <img src="src/MeridianDesk.App/Assets/meridian.svg" width="108" height="108" alt="">
  <br>
  Meridian Desk
</h1>

<p align="center">
  <strong>English</strong> · <a href="README.pt-BR.md">Português (Brasil)</a>
</p>

Meridian Desk is a local-first personal organizer for Windows. It keeps your contacts, schedule, tasks with focus & time tracking, finances, subscriptions, and notes inside a single encrypted `.mdvault` file on your machine, with no middleman server and no background cloud sync.

You can run it from a portable folder or USB drive, or install it in your Windows user profile.

![Meridian Desk Today dashboard](docs/images/meridian-desk-preview.jpg)

---

## How Meridian Desk fits together

```mermaid
flowchart LR
    User["You (Windows 10/11)"] --> App["Meridian Desk\nDesktop App · Focus Dock · Tray"]
    App --> Vault[("Single .mdvault File\nSQLCipher · Argon2id · AES-256-GCM")]
    App -.->|Manual sync only| Google["Google Cloud\nContacts · Calendar · Tasks · Private Vault"]
    App -.->|100% offline| Meta["Meta Export\n(.json / .zip)"]
```

Your data lives in one encrypted file. Google sync only runs when you click sync, using your own Google Cloud desktop credentials. Meta contact imports read the exported `.zip` or `.json` directly in memory on your PC.

![Meridian Desk local-first architecture](docs/images/hero-ecosystem.png)

## What you can manage

| Area                               | What it does                                                                                                                                                                                                                                                     |
| :--------------------------------- | :--------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Encrypted `.mdvault`**           | Unlocks with a password or 160-bit recovery key, locks on idle or Windows lock (`Ctrl+Shift+L`), creates verified `.bkp` backups, and refuses to open newer vault formats without altering the file.                                                                                           |
| **Today & Alerts**                 | Consolidates birthdays, events, tasks, bills, and renewals over a 7, 15, or 30-day horizon, with tray notifications, floating banners, and a restorable history.                                                                                                 |
| **Schedule & Tasks**               | Pairs a monthly calendar with custom task lists, stars, due dates, reminders, recurrence, and subtask checklists.                                                                                                                                                |
| **Focus Dock & Time Tracking**     | Tracks worked time directly on your local or Google tasks from a compact always-on-top bar (one active task at a time), stacking interruptions (`A → B → C`), saving checkpoints every 15 seconds, and optionally following you across Windows virtual desktops. |
| **Contacts & Meta Import**         | Stores people and companies with instant accent-insensitive search, direct WhatsApp links, offline Meta JSON/ZIP import, and guided duplicate merging.                                                                                                           |
| **Finance, Subscriptions & Notes** | Tracks cash, installment (exact cent distribution), and recurring expenses, billing cycles, daily cash-flow projection, renewals, grouped notes, and per-record "Keep only in this vault" sync exclusions.                                                       |
| **Batch Export & Import**          | Exports and imports all 7 domains offline in **CSV, Excel (`.xlsx`), and JSON** with separate files per owner, official EN/PT-BR templates, manual column mapping, formula-injection protection, intra-vault Copy/Move, and read-only export from another vault. |
| **Optional Google Sync**           | Connects via OAuth 2.0 PKCE with per-account service toggles, field-by-field diffing before upload, Git-style conflict blocking, cross-account transfers, read-only Drive preview, independent manual Drive backups, backup promotion, and verified full Drive deletion. |

---

## Download or build from source

**Prebuilt portable package:** download the latest `MeridianDesk-<version>-win-x64.zip` and its `.sha256` file from the **Releases** page, verify the checksum, unzip, and run `MeridianDesk.exe`.

> Windows Defender SmartScreen may warn on first launch because the community binary is unsigned. Verify the `.sha256` hash against the release before running it.

**Build from source (Windows 10/11 x64 + .NET 10 SDK):**

```powershell
dotnet build MeridianDesk.slnx
dotnet test MeridianDesk.slnx
```

To package a self-contained `win-x64` ZIP with automated tests and smoke verification:

```powershell
.\scripts\publish-win-x64.ps1
```

---

## Documentation

Browse the full [Documentation Index](docs/README.md) or jump straight to what you need:

- **Guides:** [Focus Dock & Time Tracking](docs/FOCUS_DOCK.md) · [Google Cloud OAuth Setup](docs/GOOGLE_CLOUD_OAUTH.md) · [Meta Contacts Import](docs/META_CONTACTS_IMPORT.md)
- **Engineering:** [Architecture](docs/ARCHITECTURE.md) · [Visual System](docs/DESIGN.md) · [Focus Dock on Virtual Desktops](docs/FOCUS_DOCK_VIRTUAL_DESKTOPS.md) · [Manual Release Guide](docs/RELEASING.md)
- **Project Policies:** [Security](SECURITY.md) · [Contributing](CONTRIBUTING.md)

---

## License

First-party code is licensed under the [MIT License](LICENSE). Third-party notices are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) and inside the app's **About** screen.

