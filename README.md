Download Installer : https://github.com/iamgauravmishra/m1plus_ibasso_Control-Center/releases/download/v9.8.0/DAC-Control-Center-Setup-9.8.0.exe

# DAC Control Center

Windows desktop control application for supported USB DAC devices:

- iBasso DC07 Pro
- Shanling M1 Plus (USB DAC mode / SyncLink volume control)

The application provides device-specific controls, connection monitoring, volume handling, and Windows notification-area integration.

New in 9.10:

- **M1 Plus over Wi-Fi without the USB cable.** Press **Connect** (or **Find** to search the network) and you get volume, Now Playing, play controls, seek, play mode and favorite. Once connected over Wi-Fi the app reconnects by itself after a restart, trying the last address before searching; **Disconnect** stops that until you press Connect. Unplugging the USB cable no longer drops SyncLink. If another app (such as Eddict) takes the session over, the app waits for Connect instead of taking it back. Over Wi-Fi alone the volume keys stay with Windows; middle-click on the tray icon still mutes the M1 Plus.
- **Now Playing** for the M1 Plus: title, artist and album, the track's quality ("FLAC · 24-bit · 96 kHz · 3.2 Mbps") with a HI-RES or DSD tag, the place in the queue ("4 of 52"), previous, play/pause, next and a seek bar.
- **Music browser** (Browse music): All, Hi-res, Favorites and Recent, 50 songs at a time while scrolling. Click a song (or press Enter) to play it; the playing song is highlighted. **Search** by title, artist or album, in any order, ignoring accents and capitals. SyncLink has no search request, so a search loads the rest of the list and filters it.
- **New signal card:** the format in large type, a verdict pill (✓ Bit-perfect, ! Mixed, ! Altered, Shared, Idle), and the path the music takes, player → Windows mixer (diamond) or Exclusive (ring) → DAC. The path is in the accent colour while the bits are untouched and turns red from the mixer when they change, with the reason under it ("Mixing", "Soft volume 80%"). Pulses flow along it while music plays, faster at higher rates. Idle shows the card dimmed.
- The DC07 Pro **balance slider fills from the middle**: empty at center, growing left towards L10 or right towards R10, with a tick marking center.
- **M1 Plus balance** (new, untested on a real player): when the M1 Plus answers SyncLink's balance query, its card shows a balance slider from L12 to R12 that also fills from the middle. Each change is read back from the player. Players that don't answer keep the card as it was.
- **DC07 Pro balance stays put** on gain, S/PDIF and profile changes: those writes always send the balance you chose, every write is read back and re-sent up to 3 times, and a balance the DAC lost is put back. Each attempt is logged with the values before, sent and read back.

New in 9.9:

- **Signal check.** Each DAC tab shows how Windows feeds it: "✓ Exclusive · bit-perfect" when a player has the DAC to itself in WASAPI exclusive mode, or "Shared" with the format Windows converts everything to (for example 48 kHz · 24-bit) and what is in the way: other apps mixing in, app or Windows volume scaled in software, and audio enhancements.
- **Tray tooltip** with each DAC's format and volume, for example "DC07 Pro · 48 kHz · 24-bit · 45%". The tray icon can stay visible all the time (Settings > Startup and background).
- **Song progress**: a thin line on top of the status bar, and on the taskbar button, from any player that reports to Windows (Spotify, foobar2000, MusicBee, browsers and others), or from the M1 Plus's own player.
- **Safer gain changes.** Raising the DC07 Pro gain while the volume is above 0 asks first and offers to lower the volume by 10 per step. The volume is lowered and verified before the gain changes.
- **Profiles keep volume and S/PDIF.** Switching lowers the volume first, changes the settings, then eases the volume up. Pick or cycle profiles from the tray menu.
- **Mute** for both DACs, from the window, the tray menu, or a middle-click on the tray icon. The DC07 Pro has no hardware mute, so its volume is remembered and eased back in when you unmute.
- **Scroll over a volume slider** to change it by 1 (or 5 with Ctrl).
- **M1 Plus play mode and favorite** buttons, for when the M1 Plus plays from its own card.
- The balance slider no longer moves when a click meant for another control lands on it just after the layout shifts. Balance, gain and S/PDIF writes are logged to `%LOCALAPPDATA%\DAC Control Center\dc07-sets.log`.
- Uninstall from Settings, with a choice to keep or delete saved profiles and settings.

New in 9.8:

- Named DC07 Pro headphone profiles (filter, HP filter, gain, balance and an optional app volume limit). Switching to a higher-gain profile lowers hardware volume to zero first, and the volume limit is held on the DAC itself, including after reconnects.
- DC07 Pro channel balance is remembered across restarts.
- Tray menu volume controls, a choice of which device the keyboard volume keys control, and "Copy diagnostics".
- Confirmed M1 Plus volume writes over SyncLink, Line Out detection, and a remembered player IP address.
- Only one copy runs at a time. Opening the app again brings the existing window forward, including from the tray.
- A smaller, Windows 11 style window with light and dark themes. The theme follows Windows by default and can be set in Settings > Appearance.

> **Status:** Version 9.10.0. This is a community project package. Hardware behaviour should be verified on each supported Windows/device configuration. The source archive intentionally excludes compiled binaries and installer output.

## Requirements

- Windows 10 version 2004 or later, or Windows 11, 64-bit
- .NET 10 SDK
- Inno Setup 6 (only needed to build the Windows installer)
- USB connection and any required vendor driver for the DAC

## Build and run from source

Open PowerShell in the repository root:

```powershell
dotnet restore .\DC07Pro.Wpf.csproj
dotnet run --project .\DC07Pro.Wpf.csproj
```

Open `DC07Pro.Wpf.csproj` in Visual Studio 2022 or newer with the .NET desktop development workload to edit the WPF/XAML UI.

## Build the installer

Install Inno Setup 6, then run from PowerShell:

```powershell
Set-ExecutionPolicy -Scope Process Bypass
.\Build-Installer.ps1
```

The script publishes a self-contained Windows x64 build and, when Inno Setup is installed, creates:

```text
installer\Output\DAC-Control-Center-Setup-9.10.0.exe
```

The installer is generated locally and is not committed to this source repository.

## Project layout

```text
App.xaml
App.xaml.cs
MainWindow.xaml
MainWindow.xaml.cs        window, tray and UI logic
AppSettings.cs            settings and headphone profiles
Dc07Controller.cs         DC07 Pro HID protocol
ShanlingClient.cs         M1 Plus SyncLink protocol
ShanlingDiscovery.cs      finds the M1 Plus on the network
LibraryItem.cs            music browser rows and search
SignalPath.cs             WASAPI shared/exclusive signal check
SignalCard.cs             the signal card and its path
MediaProgress.cs          Windows media session (song progress)
LowLevelKeyboardHook.cs   volume keys
TrayMenuRenderer.cs
VolumeOsdWindow.cs
ControlTheme.xaml
ThemeManager.cs
Themes/
  Dark.xaml
  Light.xaml
SmoothScrollViewer.cs
DC07Pro.Wpf.csproj
Assets/
  DAC-Control-Center.ico
installer/
  DAC-Control-Center.iss
Build-Installer.ps1
```

## Continuous integration

`.github/workflows/build.yml` builds every push and pull request on Windows: whitespace formatting check, a build with warnings as errors, a publish with the installer's settings, and a check that the installer version matches the project.

## Dependencies

NuGet dependencies are declared in `DC07Pro.Wpf.csproj` and restored by `dotnet restore`:

- HidSharp
- NAudio
- System.Management

## Device notes

- Shanling M1 Plus: SyncLink works with the USB cable (as a DAC) or over Wi-Fi alone. Finding the player uses a UDP probe on port 1751 and, if nothing answers, a scan of TCP port 1751 in each connected network (up to 4,094 addresses). Windows Firewall may ask once to allow the app on private networks. Starting a song from the music browser has not yet been confirmed on a real M1 Plus.
- The signal check finds each DAC's Windows sound output by its USB ID. To tell whether a player holds a DAC in exclusive mode, it briefly asks Windows for exclusive access (without playing anything) while media is playing and nothing plays on that DAC in shared mode. Windows does not tell other apps the format of an exclusive stream, so exclusive mode shows no rate or bit depth.
- Shanling connection status depends on the USB DAC endpoint and SyncLink communication.
- DAC volume ranges and supported controls are device-specific.

## Security and privacy

Review the source and installer script before installing or distributing builds. The installer requires administrator privileges to install under Program Files. Do not run builds from untrusted forks.

## License

Released under the MIT License. See [LICENSE.txt](LICENSE.txt).
