# QuickSwitch

A small Windows tray app that switches your primary display and sound devices, with a click or a hotkey.

- **Switch** the primary display, sound output and microphone from the tray menu.
- **Profiles** change displays and sound together. Anything that already matches is left alone, so profiles that use the
  same screen only change the sound.
- **Screens per profile:** choose which screens are on, where they stand and their refresh rate. You can try a setup for
  10 seconds before you use it.
- **Hotkeys** for profiles and for single devices.
- **Desktop icons** can go back to their places after a switch and sync between monitor changes for example 1920x1080 to 3840x2160. See [Desktop icons](docs/desktop-icons.md).
- **Ignore TVs and monitors turning on or off:** Windows can change your sound and screens when a TV starts. Turn this on in
  the menu, and QuickSwitch puts them back. Changes you make yourself are left alone. TV and monitor sound that isn't in
  use is also disabled in Windows, so choose it in QuickSwitch instead. It is enabled again when you exit QuickSwitch.
- **Your own names** for screens and sound devices, and you can hide the ones you don't use.

## Install

Download one of these from the Releases page:

| File | For |
|---|---|
| `QuickSwitch-Setup.exe` | A normal install, with a Start menu shortcut. Doesn't need administrator rights. |
| `QuickSwitch-portable.zip` | No install. Unzip it anywhere and run `QuickSwitch.exe`. |

The files aren't signed, so Windows may show a "Windows protected your PC" warning the first time. If you downloaded the
file from this project's Releases page, choose **More info**, then **Run anyway**. You can also [build it yourself](#build).

**Update:** choose **Check for updates...** in the menu. If there is a new version, QuickSwitch can download it, install it and
start again. This works for the portable version too, and your settings are kept. Version 1.0.0 doesn't have this yet, so
run the new setup once, or replace `QuickSwitch.exe` in the portable folder after closing it.

## Use

Click the QuickSwitch icon by the clock. It may be behind the small arrow. Choose **Edit profiles...** to make your first
profile and give it a hotkey.

If a hotkey can't be used, Windows or another program already has it. Choose another one.

## Remove

- **Installed:** open **Settings > Apps > Installed apps** in Windows, find QuickSwitch and choose **Uninstall**. You can
  choose whether to delete your settings too.
- **Portable:** first turn off **Start with Windows** and **Tighter icon grid** in the menu, if you use them. Then choose
  **Exit** and delete the folder.

## Good to know

- Needs 64-bit Windows 10 or 11 and .NET Framework 4.8. Windows 11 includes it, and so do newer versions of Windows 10.
  It has been tested on Windows 11 only.
- Settings are text files next to `QuickSwitch.exe`, or in `%APPDATA%\QuickSwitch` if that folder can't be written to. They
  contain device names and the names of the items on your desktop, so check them before you share them.
- QuickSwitch only connects to the internet when you choose **Check for updates...**. It then asks GitHub for the newest
  release and checks the download against the checksum GitHub lists.
- Windows has no official way for programs to change the default sound device, so a future Windows update could break
  that part.

## Build (For devs)

Everything needed is included in Windows. In PowerShell, in this folder:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

This makes `QuickSwitch.exe`. Close QuickSwitch first if it runs from this folder. `release.ps1` makes the setup and the
portable zip in `dist`.

The setup is the same program under another name: when the file name contains "Setup", it installs itself. For scripts,
it accepts `--quiet`, with `--startup` and `--desktop` if you want those.

## License

[MIT](LICENSE)
