# Third-Party Notices

Tempo-owned code is MIT (see LICENSE). The installer also ships
third-party components under their own licenses; they are **not**
signed as Tempo binaries and their license texts ship with their
NuGet packages:

| Component | Source | Notes |
|---|---|---|
| LibreHardwareMonitorLib 0.9.6 | NuGet | MPL-2.0; sensor access |
| DiskInfoToolkit, HidSharp, RAMSPDToolkit-NDD, BlackSharp.Core, Mono.Posix.NETStandard | NuGet (transitive) | licenses as shipped in each package |
| System.Management, System.Diagnostics.EventLog, System.IO.Ports | Microsoft NuGet | MIT |
| Inno Setup | installer compiler | Inno Setup license; compiler only, not shipped code |
| .NET 10 Desktop Runtime | Microsoft | detected, not bundled |
