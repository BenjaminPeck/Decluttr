# Decluttr

Modern Windows app manager: find, uninstall and clean up apps and leftovers.

Decluttr finds everything installed on your PC (desktop apps, Microsoft Store apps and command-line installs), shows how much space each one really uses, and removes any selection of them completely, including leftover files, folders and registry entries. It also cleans storage: Downloads, the Recycle Bin, and Windows temp and cache files.

> **Status:** early development. Not ready for everyday use yet.

## Features

- **Installed items scanner**: Win32, Microsoft Store / MSIX, winget, Scoop, Chocolatey, npm, pip and dotnet tools in one list, with real measured sizes.
- **Complete removal**: runs the app's own uninstaller silently, then finds leftovers for you to review before anything is deleted.
- **Protected items**: Windows components that must stay can't be selected.
- **Storage dashboard**: drive usage, a breakdown by category, and the largest folders and files.
- **Storage cleaner**: Downloads, Recycle Bin, temp files, update caches, browser caches and developer junk.

## Safety

- Nothing happens automatically. Every deletion needs you to select items and confirm.
- You always see exactly what will be deleted (paths and sizes) first.
- A System Restore point is created before removals (on by default).
- Every action is logged to `%LocalAppData%\Decluttr\logs`.
- Symlinks and junctions are never followed, and a hard-coded guard blocks deleting system locations such as `C:\Windows`, `Program Files` and your user profile root.

## Requirements

- Windows 10 21H2 or later, or Windows 11 (x64)
- Administrator rights (needed to uninstall software and clean system folders)

## Building

You need the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on Windows 10/11 x64. Visual Studio is optional.

```powershell
dotnet build Decluttr.sln -c Release
dotnet test tests/Decluttr.Core.Tests -c Release
```

The app is at `src/Decluttr.App/bin/x64/Release/net8.0-windows10.0.19041.0/win-x64/Decluttr.exe`. It asks for administrator rights when it starts.

### Project layout

| Path | What it is |
| --- | --- |
| `src/Decluttr.App` | WinUI 3 app (views, view models, styles) |
| `src/Decluttr.Core` | Scanners, uninstallers, cleaners and the protected list. No UI code. |
| `tests/Decluttr.Core.Tests` | xUnit tests, run on every push |
| `installer/` | Inno Setup script |

## Installing

_Coming soon._

## Screenshots

_Coming soon._

## License

[MIT](LICENSE)
