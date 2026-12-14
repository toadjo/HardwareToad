# PawnIO driver installer (optional, not checked in)

LibreHardwareMonitor 0.9.5+ no longer uses WinRing0 (it is on Windows'
vulnerable-driver blocklist). Low-level sensors — CPU temperature/clocks/power,
motherboard SuperIO temperatures, voltages and fans, and AMD RAM timings — are
read through the signed **PawnIO** driver instead.

To bundle it with the installer, download the official `PawnIO_setup.exe` from
https://pawnio.eu (source: https://github.com/namazso/PawnIO.Setup) and place it
in this folder before running `build_all.bat`. `installer.iss` picks it up and
runs `PawnIO_setup.exe -install -silent` only on PCs where the `PawnIO` service
is not already installed.

Without PawnIO the app still runs; GPU, RAM usage and storage sensors work, and
the UI tells the user that CPU/fan sensors need PawnIO.
