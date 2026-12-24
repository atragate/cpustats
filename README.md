# CPUSTATS

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="CPUSTATS/Assets/Brand/cpustats-mono-white.svg">
  <img alt="CPUSTATS logo, a pulse trace inside a PC case" src="CPUSTATS/Assets/Brand/cpustats-dark.svg" width="80" height="80">
</picture>

**Monitor your PC, drive the darkFlash L280 case display, and use an Android phone as an optional live panel.**

CPUSTATS is an open-source desktop app for Windows and Linux. It shows available CPU, GPU, memory, disk, network, and app readings, controls the built-in display on the [darkFlash L280 ATX PC Case](https://darkflash.com/product/l280), and streams a separate panel to Android phones over USB or Wi-Fi debugging.

This is an independent community project, not an official darkFlash utility. Hardware readings depend on the sensors and drivers available on your PC.

## Features

- **Overview:** Live CPU and GPU models, temperatures and usage, plus memory usage.
- **Case display:** Show temperature in °C or °F, show usage, or alternate temperature and usage every 3–30 seconds.
- **Rigbeat:** Turn an Android phone into a live PC stats display. CPUSTATS installs or updates the bundled app on authorized phones, then streams readings to each enabled phone. Enable or disable phones individually, adjust brightness, and choose which sections appear.
- **Phone controls:** Optionally allow media keys, shortcuts, and PC power actions from the phone. Power actions are off by default. Phones can pause when the PC is idle.
- **Theme controls:** Choose system, Light, or Dark with the icon buttons at the top right. Navigation adapts to narrow and wide windows.
- **Help:** Find focused guides for USB debugging, Wi-Fi pairing, case and sensor readings, Rigbeat controls, and installation.

## Compatibility

| Platform | Requirements |
| --- | --- |
| Case display | darkFlash **L280 ATX PC Case** with its built-in USB display. Other cases and coolers, including the L280mini, are unverified. |
| Windows | Windows 10 or newer, x64. The installers include the sensor driver, Rigbeat APK, and Android platform-tools. |
| Linux | Linux x64 with a desktop session and read/write access to the case display's HID device. Install `adb` for Rigbeat; the APK is optional in Linux packages. |
| Rigbeat on Android | Android 8.0 or newer, with USB debugging authorized or a working ADB Wi-Fi connection. The case display is not required. |

The desktop app can show available readings without the case display or a phone connected. The case display shows CPU and GPU readings; Rigbeat can show additional PC details.

## Install

Published packages are on the [Releases page](https://github.com/atragate/cpustats/releases). Windows releases provide both the guided Setup executable and a direct MSI package.

### Windows installers

1. Run the Windows Setup executable or the MSI package and approve the administrator prompt. Both install CPUSTATS, its sensor service, and the hardware sensor driver.
   Both show the [license, privacy, and usage notice](packaging/windows/INSTALL-NOTICE.txt) before installation and install a copy with the app. The MSI also offers a desktop shortcut and starting CPUSTATS when it finishes.
2. Open **CPUSTATS** from the Start menu. The desktop app runs with your regular permissions.
3. Use the sidebar, or the compact navigation in a narrow window, to open **Overview**, **Case display**, **Rigbeat**, and **Help**. Press F1 for Help; use the icons at the top right to change the theme.

CPUSTATS starts in the notification area when you sign in. You can disable this in **Windows Settings → Apps → Startup**. Closing the window leaves CPUSTATS running; use the tray menu to reopen it or quit.

Running Setup again offers repair or removal. When an earlier version is installed, a newer installer upgrades it. Setup can show installation details and asks you to close conflicting display utilities before replacing files.

### Debian and Ubuntu

Download a Linux `.deb` from Releases and install it with APT so dependencies can be resolved:

```sh
sudo apt install ./cpustats_VERSION_amd64.deb
```

Reconnect the L280 display after installation. The package installs a udev rule for the active desktop session. Run CPUSTATS as your regular user. Install your distribution's `adb` package to connect phones. Linux packages include the Rigbeat APK only when it was supplied during packaging.

### Arch Linux

There is no Arch package on Releases, so build one from the release `.deb`. The recipe in [`packaging/linux/arch`](packaging/linux/arch) downloads it, checks its checksum, and adds a login autostart entry:

```sh
cd packaging/linux/arch
makepkg -si
```

CPUSTATS then starts hidden at every login (`cpustats --tray`) and keeps driving the case display. Run `cpustats` again to open its window. GNOME has no tray by default; install `gnome-shell-extension-appindicator` for a tray icon. For a newer release, change `pkgver` and the checksum in the `PKGBUILD` (from the release's `SHA256SUMS.txt`) and run `makepkg -si` again. Remove it with `sudo pacman -Rns cpustats-bin`.

## Use Rigbeat on a phone

1. On the phone, enable **Developer options → USB debugging**.
2. Connect the phone to the PC and accept the USB debugging prompt on the phone.
3. Open **Rigbeat** in CPUSTATS. When the phone is authorized, CPUSTATS installs or updates the bundled app if needed and opens the display automatically.

Use **Disable** or **Enable** on an individual phone to control whether CPUSTATS shows its panel. That choice persists across reconnects and restarts. **Show on phones** brings the panel to the front on enabled phones. The Wi-Fi section can connect a phone by address and, when needed, pairing code. A USB phone can also be switched to Wi-Fi from its device row.

Media and shortcut keys are enabled by default. PC power controls must be turned on explicitly. The optional **Lock as panel** action puts a suitable phone into dedicated kiosk mode; the phone must have no accounts. Use **Release** to return it to normal use.

## Use the case display

Open **Case display** to check its connection, reconnect it, choose **Show on case**, and set **Switch every** when alternating. The default is six seconds per view. Case display rotation does not change phone-panel screens or the desktop overview.

**Last updated** on Overview is the local time CPUSTATS last read the PC sensors. CPUSTATS normally reads them about once a second.

## Build from source

Install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) or a compatible newer SDK:

```sh
git clone https://github.com/atragate/cpustats.git
cd cpustats
dotnet build CPUSTATS.sln -c Release
dotnet test CPUSTATS.sln -c Release
dotnet run --project CPUSTATS/CPUSTATS.csproj -c Release
```

On Windows, a development build needs elevated access for some direct hardware readings; the installed build uses its sensor service. The Windows installer build requires WiX, Android platform-tools, and a Rigbeat APK. See the [build and publish notes](CPUSTATS/README.md).

On Linux, the logged-in user needs access to the L280 USB HID device. A systemd desktop can use this rule before its seat rules (for example, `/etc/udev/rules.d/70-l280-display.rules`):

```udev
SUBSYSTEM=="hidraw", ATTRS{idVendor}=="5131", ATTRS{idProduct}=="2007", TAG+="uaccess"
```

Reload the rules with `sudo udevadm control --reload-rules`, then reconnect the display. For Intel i915 systems where the driver does not expose GPU temperature, see the [optional Linux temperature bridge](linux/README.md).

## Troubleshooting

- **Case display disconnected:** Check USB, close other utilities that control the display, then choose **Case display → Reconnect**. On Linux, check HID permissions.
- **Phone not listed or marked unauthorized:** Open **Rigbeat → Help with debugging** for cable, authorization, and Wi-Fi steps.
- **Rigbeat did not install on a phone:** Check the device note in **Rigbeat**. A development build without a bundled APK cannot install it automatically.
- **A reading shows a dash:** That sensor has not supplied a value. Check your hardware drivers and the [Windows sensor notes](CPUSTATS/README.md#windows-temperatures).

See the [display protocol](docs/L280-PROTOCOL.md) for case display details.

## License and privacy

CPUSTATS is available under the [MIT License](LICENSE). The [installation notice](packaging/windows/INSTALL-NOTICE.txt) explains local settings and logs, Rigbeat connections, optional PC controls, and bundled components.
