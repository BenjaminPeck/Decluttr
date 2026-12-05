# Decluttr

Modern Windows app manager: find, uninstall and clean up apps and leftovers.

Decluttr finds everything installed on your PC (desktop apps, Microsoft Store apps and command-line installs), shows how much space each one really uses, and removes any selection of them completely, including leftover files, folders and registry entries. It also cleans temp files, update downloads, crash reports, caches and the Recycle Bin.

## Features

- **Everything installed, in one list**: desktop apps, Microsoft Store apps (including built-in ones), winget, Scoop, Chocolatey, npm, pip and .NET tools, with real measured sizes.
- **Complete removal**: runs each app's own uninstaller one at a time, then finds leftover folders, shortcuts and registry keys for you to review before anything is deleted. Store apps are removed for every account.
- **Microsoft Edge**: can be removed outside the EEA too. The WebView2 runtime other apps need is kept.
- **Protected items**: Windows parts, drivers and runtimes other apps need can't be selected, and you can protect anything else yourself.
- **Home dashboard**: drive space, installed apps by type, the biggest apps, and how much space Decluttr has freed.
- **Storage Cleaner**: your and Windows' temp files, Windows Update downloads, crash dumps, the Recycle Bin, Explorer's thumbnail cache and browser caches (never history, cookies or passwords).
- **History**: every removal and clean-up, with what it freed and its restore point.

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

Download `Decluttr-Setup-<version>-x64.exe` from the latest build's artifacts on the [Actions page](https://github.com/BenjaminPeck/Decluttr/actions) and run it. It isn't code-signed yet, so Windows SmartScreen may say "unknown publisher": choose **More info**, then **Run anyway**.

Uninstalling Decluttr (Settings > Apps > Installed apps) removes it and all its data: settings, logs, History, the protected list and registry backups.

### Building the installer

Install [Inno Setup 6](https://jrsoftware.org/isinfo.php) (`winget install JRSoftware.InnoSetup`), then:

```powershell
./tools/Build-Installer.ps1
```

The installer is written to `artifacts/installer/`. The version comes from `Directory.Build.props`.

### Keyboard shortcuts

| Keys | Where | What |
| --- | --- | --- |
| Ctrl+F | Apps | Search |
| F5 | Apps, Storage Cleaner | Scan again |
| Shift+F10 or the menu key | Apps | Actions for the selected app |

## License

[MIT](LICENSE)
