# <img src="img/logo.jpg" alt="coppercli logo" width="32" valign="middle"> coppercli · CNC PCB milling for GRBL

Run G-code with probe-based auto-leveling on macOS, Windows, or Linux. Control the mill
from a terminal over USB or through the web interface on your local network.

[Install](#install) · [Connect to your mill](#connect-to-your-mill) · [PCB milling tutorial](#tutorial)

| Probing | Milling | Jogging from a phone | Milled PCB |
|:-------:|:-------:|:--------------------:|:----------:|
| <img src="img/probing.png" alt="Terminal showing a probe grid" width="300"> | <img src="img/milling-screen.png" alt="Terminal showing a milling job" width="300"> | <img src="img/web-jog.png" alt="Jog controls in a mobile browser" height="200"> | <img src="img/milled-pcb.jpg" alt="Finished milled PCB" width="200"> |

<a href="https://www.buymeacoffee.com/thomer"><img src="https://cdn.buymeacoffee.com/buttons/v2/default-yellow.png" alt="Buy me a coffee" width="170"></a>

## Features

- Probe the board to build a height map and keep cuts at a consistent depth.
- Change tools mid-job, with or without a tool setter.
- Adjust feed rate during milling and re-mill selected sections with a depth adjustment.
- Resume interrupted probing and recover your job setup.

**coppercli is experimental and can damage your machine or tools.** Stay by the mill and
keep your hand on the emergency stop.

## Install

Use GRBL 1.1f. Later versions are untested. Update older firmware before use.

| Platform | Install |
|----------|---------|
| Windows | Run the installer from [Releases][releases]. |
| macOS | `brew tap thomergil/coppercli && brew install coppercli` |
| Linux | Extract the archive from [Releases][releases] and run `./coppercli`. |

To run from source, clone this repository and install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
Run `./run.sh` on macOS or Linux, or `run.bat` on Windows.

[releases]: https://github.com/thomergil/coppercli/releases/latest

## Connect to your mill

### USB serial

Connect the mill over USB and run `coppercli`. Use **Connection → Serial** to select the port.

### Web interface

Set up the USB serial connection first. Quit coppercli, then run `coppercli --server` on
the computer connected to the mill. On a phone or computer on the same network, open the
**Web** address shown at startup in a browser.

For terminal access over the network, choose **Connection → Network** and connect to the
server on port `34000`.

Use server mode only on a trusted local network. Anyone on that network can control the mill
without a password. Keep the controlling device awake during milling.

### Windows Setup

Run these commands once in PowerShell as Administrator to allow terminal and browser access.

```powershell
netsh advfirewall firewall add rule name="coppercli-proxy" dir=in action=allow protocol=tcp localport=34000
netsh advfirewall firewall add rule name="coppercli-web" dir=in action=allow protocol=tcp localport=34001
netsh http add urlacl url=http://+:34001/ user=Everyone
```

## Tutorial

Export your board from KiCad, generate G-code with pcb2gcode, then probe and mill it
with coppercli. [PCB milling tutorial for the Carbide 3D Nomad 3](https://thomer.com/pcb-nomad3)

## Terminal screenshots

| Main Menu                                 | File Browser                                 | Jog                                      |
| ----------------------------------------- | -------------------------------------------- | ---------------------------------------- |
| <img src="img/main-menu.png" width="200"> | <img src="img/file-browser.png" width="200"> | <img src="img/jog-menu.png" width="200"> |

| Probe Setup | Probing | Milling |
|-------------|---------|---------|
| <img src="img/probe-menu.png" width="200"> | <img src="img/probing.png" width="200"> | <img src="img/milling-screen.png" width="200"> |

| Settings | Proxy | Sections |
|----------|-------|----------|
| <img src="img/settings-menu.png" width="200"> | <img src="img/server.png" width="200"> | <img src="img/sections.png" width="200"> |

## Web screenshots

|                 Main Menu                 |                 File Browser                 |                   Jog                    |
| :---------------------------------------: | :------------------------------------------: | :--------------------------------------: |
| <img src="img/web-main.png" height="300"> | <img src="img/web-browser.png" height="300"> | <img src="img/web-jog.png" height="300"> |

|                   Probe Setup                   |                   Probing                    |                   Milling                    |
| :---------------------------------------------: | :------------------------------------------: | :------------------------------------------: |
| <img src="img/web-probesetup.png" height="300"> | <img src="img/web-probing.png" height="300"> | <img src="img/web-milling.png" height="300"> |

|                   Height  change                   |                   Tool change                   | Settings |
| :---------------------------------------------: | :------------------------------------------: | :-----: |
| <img src="img/web-premill.png" height="300"> | <img src="img/web-toolchange.png" height="300"> | <img src="img/web-settings.png" height="300"> |

## License

MIT License - see [LICENSE](LICENSE)

## Acknowledgments

- [OpenCNCPilot](https://github.com/martin2250/OpenCNCPilot) by [Martin Pittermann](https://github.com/martin2250) - the project coppercli is based on
- [Spectre.Console](https://spectreconsole.net/) - console UI library
