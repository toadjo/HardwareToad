# Vendor Dependencies

This folder contains the minimal checked-in third-party artifacts required to build HWInfo Monitor from source.

## LibreHardwareMonitor

- `LibreHardwareMonitor/LibreHardwareMonitorLib.dll`
- `LibreHardwareMonitor/RAMSPDToolkit-NDD.dll`
- `LibreHardwareMonitor/DiskInfoToolkit.dll`
- `LibreHardwareMonitor/HidSharp.dll`
- `LibreHardwareMonitor/BlackSharp.Core.dll`
- Used by `LHMBridge/LHMBridge.csproj`
- `LibreHardwareMonitorLib.dll` is **0.9.6** (win-x64 build from the official `LibreHardwareMonitorLib` NuGet package); keep it in sync with the `PackageReference` version in `LHMBridge.csproj`.
- 0.9.5+ uses the **PawnIO** driver instead of WinRing0 — see `PawnIO/README.md`.
- The bridge needs the sidecar DLLs at runtime; stripping them breaks sensor initialization.
