# <img src="img/logo.jpg" alt="coppercli logo" width="32" valign="middle"> coppercli

coppercli mills PCBs on GRBL machines. Control the mill from a terminal over USB, or from a
browser or terminal on your local network.

| Probing | Milling | Jogging from a phone |
|:-------:|:-------:|:--------------------:|
| <img src="img/probing.png" alt="Terminal showing a probe grid" width="300"> | <img src="img/milling-screen.png" alt="Terminal showing a milling job" width="300"> | <img src="img/web-jog.png" alt="Jog controls in a mobile browser" height="200"> |

## Features

- Probe the board and auto-level cuts.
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

## Tutorial

Follow a PCB from KiCad export through probing and milling. [PCB milling tutorial](https://thomer.com/pcb-nomad3)

## Server Mode

Run `coppercli --server` on the computer connected to the mill. On another device on the
same network, open the address printed at startup. For terminal access, select **Network**
in the connection menu and connect to the server on port `34000`.

Use server mode only on a trusted local network. Anyone on that network can control the mill
without a password. Keep the controlling device awake during milling.

### Windows Setup

Run these commands once in PowerShell as Administrator to allow terminal and browser access.

```powershell
netsh advfirewall firewall add rule name="coppercli-proxy" dir=in action=allow protocol=tcp localport=34000
netsh advfirewall firewall add rule name="coppercli-web" dir=in action=allow protocol=tcp localport=34001
netsh http add urlacl url=http://+:34001/ user=Everyone
```

## License and Credits

coppercli is based on OpenCNCPilot by Martin Pittermann. [MIT License](LICENSE) · [OpenCNCPilot](https://github.com/martin2250/OpenCNCPilot)

<a href="https://www.buymeacoffee.com/thomer"><img src="https://cdn.buymeacoffee.com/buttons/v2/default-yellow.png" alt="Buy me a coffee" width="170"></a>
