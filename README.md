# VNC

A VNC viewer and host for Windows and Linux (Hyprland first), written in C# on .NET 8 with no
third-party packages.

**Windows:** download the installer from the
[latest release](https://github.com/Bebbesi/VncClient/releases/latest). Linux is built from source,
see below.

## Windows

    dotnet publish src/Vnc.App -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
    publish\VncSuite.exe

The first time you share on the network, Windows Firewall asks for permission; allow it on private
networks only.

Requires the .NET 8 Desktop Runtime. Add `--self-contained true` to bundle it.

### Installer

    powershell -ExecutionPolicy Bypass -File installer\build.ps1

Writes `installer\out\VNC-Setup-1.0.0.exe`, which carries the .NET runtime, installs for the current
user without administrator rights and adds "VNC" to the Start menu. Running a newer setup upgrades in
place; uninstalling keeps your settings. Building it needs Inno Setup 6.7 or later.

### Command line

| Command | Effect |
| --- | --- |
| `VncSuite.exe` | Open the app |
| `VncSuite.exe --share` | Open on the sharing page |
| `VncSuite.exe --connect host::5900 [--view-only]` | Connect straight away |
| `VncSuite.exe --serve [--port 5900] [--screen 1] [--view-only] [--local]` | Share without a window |

Pass the password with `--password`, or set `VNC_PASSWORD` to keep it out of the process list.
`--serve` needs a password unless `--local` is given. Stop it by ending the process.

## Linux (Hyprland)

Needs GTK 4 for the app (on Arch: `sudo pacman -S gtk4`). The .NET runtime is inside the program.

Build on any system, copy the `publish-linux` folder to the Linux machine, then run
`sh install.sh` there. That puts the program in `~/.local/bin` and adds "VNC" to your launcher
(`sh install.sh --remove` undoes it):

    dotnet publish src/Vnc.Linux -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o publish-linux

Check the machine first. Both commands run inside the Hyprland session:

    ./vncsuite --selftest    # prints ok/FAIL per feature and saves a picture of each screen
    ./vncsuite --typetest    # types sample text into the focused editor

| Command | Effect |
| --- | --- |
| `./vncsuite` | Open the app |
| `./vncsuite --share` | Open on the sharing page |
| `./vncsuite --connect host::5900 [--view-only]` | Connect straight away |
| `./vncsuite --serve [--port 5900] [--output DP-1] [--view-only] [--local]` | Share without a window |
| `./vncsuite --outputs` | List the screens that can be shared |

`--serve` needs no GTK and also works from an SSH login. To start it with Hyprland, set
`VNC_PASSWORD` in the environment and add to `hyprland.conf`:

    exec-once = ~/.local/bin/vncsuite --serve

Notes:

- Hosting uses the wlroots protocols for screen capture, virtual input and clipboard. Hyprland has
  them; Sway and other wlroots compositors should too. GNOME and KDE do not, so only the viewer
  works there.
- If Hyprland enforces permissions (`ecosystem:enforce_permissions`), allow screen capture for
  `vncsuite`, or viewers get no picture.
- One screen is shared at a time, chosen by name.
- If your configuration makes windows translucent, exempt the class `vncsuite`, or the remote
  picture is blended with your wallpaper.
- In the viewer, "System keys" (on by default) passes Hyprland shortcuts to the remote computer while
  the window has focus. `Ctrl+Alt+Enter` leaves full screen; turn the button off to get your binds back.
- Open the port in your firewall (`ufw allow 5900/tcp`) if you use one.
- Settings live in `~/.config/VncSuite`.

## Several screens

When the host has more than one screen, the viewer's toolbar shows a button for each, and
Windows key + 1 to 9 (Super on Linux) switches between them. Screens are numbered from left to
right. Switching changes what every connected viewer sees, and the screen chosen on the host is only
where viewers start. A Windows host also offers "All" to show them together.

The shortcuts need "System keys" to be on and are not available when viewing only; the toolbar
buttons always work. With other VNC software there is nothing to switch: it sees plain RFB.

## Protocol

RFB 3.3, 3.7 and 3.8. Authentication: none or VNC password. Encodings: ZRLE, Hextile, Raw
(both directions), CopyRect (viewer), and desktop resize. Clipboard text is shared both ways.

Screen switching is a private extension: pseudo-encoding `0x564E4353` carries the list of screens,
and client message 200 selects one. Neither is sent to software that has not asked for it.

## Shortcuts

`Ctrl+Alt+Enter` toggles full screen. In full screen, move the pointer to the top edge for the toolbar.

## Limits

- **Traffic is not encrypted**, and VNC passwords are at most 8 characters. Use a trusted network,
  a VPN or an SSH tunnel; do not expose the port to the internet.
- The host cannot capture or control UAC prompts, the lock screen or other secure desktops, cannot
  send Ctrl+Alt+Del to itself, and cannot control programs running as administrator unless it is
  started as administrator too.
- Clipboard text is limited to Latin-1, as the base protocol defines; other characters become `?`.
- Passwords are never saved. Settings live in `%APPDATA%\VncSuite`.

## Test

Run on Windows. The Wayland code is tested against a stand-in compositor, not a real one.

    dotnet run -c Release --project tests/Vnc.SelfTest            # protocol and server, synthetic screen
    dotnet run -c Release --project tests/Vnc.SelfTest -- --real  # real capture and input injection
    dotnet run -c Release --project tests/Vnc.SelfTest -- --real-screens  # switching between real monitors
