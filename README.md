# ComposableShell

ComposableShell is an experimental C# / UWP prototype that recreates the Windows 10 / Andromeda OS (Windows Core OS) Start experience on a Windows desktop: a tiled Start board, All apps, notifications, a top status bar, and a Control Center. It runs as a packaged UWP app and does not replace `explorer.exe` or the system shell.

## Highlights

- **Tile board** — Small / Medium / Wide / Large tiles on a 6-column grid, with groups, free placement, drag-to-reorder, context menus, hover reveal, press feedback, pinning, unpinning, and uninstall.
- **Apps** — All apps pane, alphabetical jump view, Recently added list, and launching apps from pinned tiles.
- **Notification center** — reads Windows notifications (with user permission), groups them by app, opens the source app, and clears individual or all notifications. Falls back to demo data when access is unavailable.
- **Control Center (Action Center)** — Wi-Fi scanning and connection, Bluetooth, cellular, mobile hotspot, brightness, volume/mute, Focus Assist UI, and shortcuts for settings, camera, screen clipping, VPN, and projection. The pane takes the right half of the window and fills the app window when the window width is 380 DIP or less.
- **Status bar** — battery, clock/date, network and SIM indicators; click to open Control Center.
- **Windowed or fullscreen** — starts in a normal window; `Ctrl+Shift+F` toggles fullscreen.
- **Persistence** — pins, groups, layout, icon cache, and recent-app state are stored per user.

![Start](https://github.com/Liiziip/AOS-ComposableShell/blob/main/pic/2026_12_18_09_40_04_657.png)

![NotificationCenter](https://github.com/Liiziip/AOS-ComposableShell/blob/main/pic/2026_12_18_09_48_47_125.png)

![ActionCenter](https://github.com/Liiziip/AOS-ComposableShell/blob/main/pic/2026_12_18_09_49_00_637.png)


## Status

Work in progress. The project builds for `Debug | x86`, but has no automated tests, and some runtime behavior depends on the Windows version and granted capabilities. Some quick actions are UI-only (for example Focus Assist), and real live tiles, search, and several other features are not implemented. 

## Requirements

- Windows 10 version 1709 (build 16299) or later; development targets SDK 10.0.19041.0
- Visual Studio 2019 with the UWP workload and Windows 10 SDK 10.0.19041.0
- Developer Mode or sideloading enabled for local deployment

Some features use restricted capabilities declared in `Package.appxmanifest` (such as `packageManagement`, `wiFiControl`, `userNotificationListener`, and `systemManagement`) and may require a suitably provisioned Windows environment.

## Build

Open `ComposableShell.sln` in Visual Studio 2019, select `Debug | x86`, then build or deploy. From a Visual Studio developer prompt:

```powershell
msbuild ComposableShell.sln /p:Configuration=Debug /p:Platform=x86
```

Command-line builds compile only; deploying and launching are done from Visual Studio or by sideloading the generated package.

## Repository layout

- `ComposableShell/` — the UWP app (XAML and C#): `MainPage.xaml(.cs)` plus partial classes for tiles, notifications, and Control Center.
- `ComposableShell/Controls/` — tile, reveal-surface, and context-menu controls.

## Notes

This is a visual-fidelity experiment informed by reverse engineering of Andromeda UI resources. It is not affiliated with or endorsed by Microsoft. 
