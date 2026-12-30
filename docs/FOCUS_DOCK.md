# Focus Dock & Time Tracking

*English · [Português (Brasil)](pt-BR/FOCUS_DOCK.md) · [Docs Index](README.md)*

Focus Dock is Meridian Desk's compact focus and time-tracking bar, linked directly to your local and Google Tasks. It lets you focus on and log worked time for one task at a time, handle interruptions without losing track of where you were, adjust minutes when needed, and save confirmed time inside your `.mdvault`.

## How interruptions and recovery work

```mermaid
stateDiagram-v2
    [*] --> Idle
    Idle --> Running_A : Start task A
    Running_A --> Running_B : Start interrupting task B\n(saves A on stack)
    Running_B --> ResumePrompt : Complete B
    ResumePrompt --> Running_A : Click Resume A\n(never auto-starts)
    Running_A --> Paused : Pause / Windows sleep / Close dock
    Paused --> Running_A : Resume
    Running_A --> Idle : Complete A (Undo available)
```

Pin state, queue order, the single timer, interruption stack, and elapsed time stay strictly local in your vault and never create pending Google sync changes. Task title, notes, and completion still follow your normal task sync audit.

## Daily workflow

1. **Open the dock:** unlock your vault and select **Settings → Open dock** or use the tray menu.
2. **Build your queue:** add a quick task without a due date (choosing Local or a Google account) or pin an existing task from Schedule. Reorder items with the arrows.
3. **Handle interruptions:** starting another task pauses the current one, commits its elapsed time, and pushes it onto the interruption stack. When you finish the interruption, **Resume** offers to return to the previous task without auto-starting the clock. **Undo** restores the last completed task while the context is unchanged.
4. **Hide vs. Close:**
   - **Hide dock** keeps a small floating indicator if the timer is running (hover or click to preview); if idle, it hides until you click **Show dock** from the tray.
   - **Close dock** pauses and commits elapsed time (asking for confirmation if running). Reopening requires an unlocked vault. Locking only the main UI or Windows does not pause an already authorized dock session.
5. **Virtual desktops:** **Show dock on all virtual desktops** is enabled by default and can be toggled in Settings or the tray.

![Focus Dock across Windows 11 virtual desktops](images/focus-dock-desktops.png)

## Checkpoints and crash recovery

Focus Dock uses a monotonic clock and writes a checkpoint every 15 seconds, plus on pause, task switch, completion, and normal close. After a crash, it reopens paused at the last confirmed checkpoint without counting time while the app was closed. Windows sleep pauses the timer and requires manual resume.

Confirmed time remains in local history even if the task is later deleted from Schedule.

## Verification

Run `dotnet test MeridianDesk.slnx` to execute `FocusDockTests` (covering `A → B → C` interruptions, step-by-step resume, checkpoints, sleep, undo, and backup/session flows). For Windows 11 multi-desktop visual checks, see [Focus Dock on Virtual Desktops](FOCUS_DOCK_VIRTUAL_DESKTOPS.md).
