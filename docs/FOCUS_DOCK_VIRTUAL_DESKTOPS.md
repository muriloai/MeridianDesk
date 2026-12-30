# Focus Dock on Windows 11 Virtual Desktops

*English · [Português (Brasil)](pt-BR/FOCUS_DOCK_VIRTUAL_DESKTOPS.md) · [Focus Dock & Time Tracking](FOCUS_DOCK.md) · [Docs Index](README.md)*

Windows' public `IVirtualDesktopManager` API does not let an app pin a single window across all virtual desktops. To keep Focus Dock visible without dragging the main window along, `VirtualDesktopWindowScope` calls internal Windows Shell COM interfaces (`IApplicationViewCollection` and `IVirtualDesktopPinnedApps`) targeting **only** `FocusDockWindow`.

## How pinning is applied and verified

![Focus Dock across Windows 11 virtual desktops](images/focus-dock-desktops.png)

```mermaid
flowchart LR
    Dock["FocusDockWindow\n(Topmost · Borderless · No Taskbar)"] --> Delay["Wait Loaded + 1s\n(Shell registers HWND)"]
    Delay --> Scope["VirtualDesktopWindowScope\nPin / Unpin via Shell COM"]
    Scope --> Check{"Windows confirms\nIsViewPinned?"}
    Check -->|Yes| OK["Applied to Dock window only"]
    Check -->|No| Warn["Show error notice on Dock\n(No silent failure)"]
```

The proof was validated on Windows 11 26H2 (build `26300.10075`). Because internal Shell interfaces can change across Windows feature updates, repeat the visual check below after major Windows updates.

## Visual validation steps

1. Unlock a vault and open the dock via **Settings → Open dock** or the tray icon.
2. Create **3 virtual desktops** (`Win + Tab`). With **Show dock on all virtual desktops** enabled, switch across all three (`Win + Ctrl + Left/Right`) and confirm the same dock window follows you.
3. Disable the option from the tray or Settings, switch desktops, and confirm the dock stays only on the desktop where it was opened. Turn it back on.
4. Confirm the dock does **not** appear in the taskbar or `Alt + Tab`.
5. Close, reopen, and restart the app to verify the preference persists and no duplicate dock windows appear.

If a future Windows update breaks this integration, disable the toggle in Settings until the internal COM interface definitions are updated.

## References

- [Microsoft Learn: `IVirtualDesktopManager`](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nn-shobjidl_core-ivirtualdesktopmanager)
- [Reference implementation: `VirtualDesktop11-24H2.cs`](https://github.com/MScholtes/VirtualDesktop/blob/master/VirtualDesktop11-24H2.cs)
