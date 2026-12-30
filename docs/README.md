# Documentation

*English · [Português (Brasil)](pt-BR/README.md) · [Back to README](../README.md)*

Use this index to find user setup guides, architecture notes, and release instructions for Meridian Desk.

```mermaid
flowchart TB
    Root["README.md"] --> Users["User Guides"]
    Root --> Eng["Architecture & Operations"]

    Users --> U1["FOCUS_DOCK.md\nTask Focus & Time Tracking"]
    Users --> U2["GOOGLE_CLOUD_OAUTH.md\nOAuth 2.0 & Manual Sync"]
    Users --> U3["META_CONTACTS_IMPORT.md\nOffline JSON/ZIP Import"]

    Eng --> E1["ARCHITECTURE.md\nLayers, .mdvault & Flows"]
    Eng --> E2["DESIGN.md\nWPF Theme & Brand Assets"]
    Eng --> E3["FOCUS_DOCK_VIRTUAL_DESKTOPS.md\nWindows 11 Pinning Check"]
    Eng --> E4["RELEASING.md\nManual Local Release Guide"]
```

## User guides

| Guide | What you will accomplish |
| :--- | :--- |
| [Focus Dock & Time Tracking](FOCUS_DOCK.md) | Track worked time on local or Google tasks (one active at a time), handle interruptions without losing logged time, and recover sessions after crashes. |
| [Google Cloud OAuth Setup](GOOGLE_CLOUD_OAUTH.md) | Create your own Desktop App credentials, connect Google accounts, and resolve sync conflicts. |
| [Meta Contacts Import](META_CONTACTS_IMPORT.md) | Export Facebook and Instagram connections as JSON/ZIP and review duplicates offline. |

## Engineering and releases

| Document | What it covers |
| :--- | :--- |
| [Architecture](ARCHITECTURE.md) | Solution layers, `.mdvault` storage, unlock/backup flow, manual Google sync, and directory map. |
| [Visual System](DESIGN.md) | Theme tokens in `Theme.xaml`, semantic colors, window bounds, and vector brand assets. |
| [Focus Dock on Virtual Desktops](FOCUS_DOCK_VIRTUAL_DESKTOPS.md) | How `VirtualDesktopWindowScope` pins the dock window and how to validate it after Windows updates. |
| [Manual Release Guide](RELEASING.md) | How to bump the version, build and verify the `win-x64` package locally, and publish a GitHub Release. |
