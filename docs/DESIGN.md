# Visual System and Brand

*English · [Português (Brasil)](pt-BR/DESIGN.md) · [Docs Index](README.md)*

All shared WPF styles and color tokens live in `src/MeridianDesk.App/Resources/Theme.xaml`. New screens should reuse those roles and override only what differs.

## How styles are organized

```mermaid
flowchart TB
    Theme["Resources/Theme.xaml"] --> Typo["Typography\nAppFontFamily (Segoe UI Variable Text)\nPageTitle · SectionTitle · CardTitle · FormLabel"]
    Theme --> Surface["Surfaces\nSurfaceBorderStyle\nCardCornerRadius (10) · WorkspacePadding"]
    Theme --> Controls["Controls\nButtonBaseStyle · InputBaseStyle\nControlCornerRadius (7)"]
    Theme --> Nav["Dark Sidebar (#17243B)\nNavButtonStyle · SidebarAuditButtonStyle\nSidebarUtilityButtonStyle"]
```

## Color tokens and window bounds

![Meridian Desk design tokens](images/design-system-board.png)

| Role | Value | Where it is used |
| :--- | :--- | :--- |
| **Brand Purple (`PrimaryColor`)** | `#7B2FD3` | Primary buttons and active selection accents. |
| **Sidebar (`SidebarColor`)** | `#17243B` | Left navigation rail with light active highlight (`#F0E7FB`), Lock (`Ctrl+Shift+L`) near the emblem, and Sync & Audit anchored at the bottom. |
| **Canvas & Cards** | `#F7F8FC` / `#FFFFFF` | Main background and bordered surfaces (`#E2E7F0`). |
| **Semantic Status** | `#18745B` · `#B45309` · `#DC2626` | Success, warning/pending, and error/conflict states only. |
| **Window Size** | `1340 × 860` (min `1040 × 680`) | Long lists and the sidebar remain scrollable at minimum height. |

## Brand assets

The approved vector mark is `src/MeridianDesk.App/Assets/meridian.svg`. Every symbol is stored as raw vector paths with no font dependency. `Resources/Brand.xaml` exposes `MeridianBrandEmblem` for in-app rendering, while `Assets/meridian.ico` (16 to 256 px) is shared by the executable, window chrome, and system tray.

## Visual verification checklist

1. Run `dotnet test MeridianDesk.slnx`.
2. Check every module at both `1340 × 860` and `1040 × 680` using a separate synthetic test vault.
3. Verify the pre-login gate, modal dialogs, keyboard focus rings, disabled buttons, and scroll behavior.
