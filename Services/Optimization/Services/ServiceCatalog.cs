using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;

namespace Tempo.Services.Optimization.Services
{
    public enum ServiceTier
    {
        Core,
        Conditional
    }

    /// <summary>Only these four startup types may ever be written.
    /// Boot/System are never offered, applied, or restored.</summary>
    public enum ServiceStartupType
    {
        Automatic,
        AutomaticDelayed,
        Manual,
        Disabled
    }

    public enum ServiceStateKind
    {
        Applicable,
        AlreadyManual,
        NotInstalled,
        NotEligible,
        Unknown
    }

    public sealed record CatalogService(
        string Name,
        ServiceTier Tier,
        string TitleKey,
        string DescKey);

    public sealed record ServiceSnapshot(
        string Name,
        bool Exists,
        ServiceStartupType? StartupType,
        bool IsRunning,
        IReadOnlyList<string> RunningDependents)
    {
        public static ServiceSnapshot Missing(string name)
            => new ServiceSnapshot(name, false, null, false,
                Array.Empty<string>());
    }

    public sealed record ServiceState(
        CatalogService Service,
        ServiceStateKind Kind,
        ServiceSnapshot Snapshot)
    {
        public bool CanApply => Kind == ServiceStateKind.Applicable;
    }

    /// <summary>Device facts read from this machine. SysMain is
    /// eligible only when the system drive is proven SSD/NVMe and
    /// RAM is at least 16 GB; HDD or unknown fails closed.</summary>
    public sealed record DeviceFacts(bool? SystemDriveIsSsd,
        ulong TotalRamBytes)
    {
        public const ulong SixteenGb = 16UL * 1024 * 1024 * 1024;

        public bool SysMainEligible => SystemDriveIsSsd == true
            && TotalRamBytes >= SixteenGb;
    }

    public interface IDeviceProbe
    {
        DeviceFacts Read();
    }

    /// <summary>Service seam so tests use a fake store and never
    /// touch the real Service Control Manager.</summary>
    public interface IServiceStore
    {
        ServiceSnapshot Read(string serviceName);
        void SetStartupType(string serviceName,
            ServiceStartupType startupType);
    }

    public static class ServiceStartupWire
    {
        public static string ToWire(ServiceStartupType type) => type switch
        {
            ServiceStartupType.Automatic => "automatic",
            ServiceStartupType.AutomaticDelayed => "automatic-delayed",
            ServiceStartupType.Manual => "manual",
            ServiceStartupType.Disabled => "disabled",
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };

        public static bool TryParse(string? wire,
            out ServiceStartupType type)
        {
            type = ServiceStartupType.Manual;
            switch (wire)
            {
                case "automatic":
                    type = ServiceStartupType.Automatic; return true;
                case "automatic-delayed":
                    type = ServiceStartupType.AutomaticDelayed; return true;
                case "manual":
                    type = ServiceStartupType.Manual; return true;
                case "disabled":
                    type = ServiceStartupType.Disabled; return true;
                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// Closed catalog of 12 services (Slice 6). Core services are set
    /// to Manual only — never Disabled, never stopped while running;
    /// the change takes effect after restart and the original type
    /// (including delayed-auto) is preserved for exact restore.
    /// Conditional services are explicit opt-in with warnings:
    /// SysMain only on proven SSD + RAM &gt;= 16 GB, Xbox services
    /// never in the Gaming profile (Game Pass), Spooler outside
    /// Balanced/Gaming (printing). WSearch stays out entirely, no
    /// per-user service templates, and nothing on the hardcoded
    /// red-list appears here.
    /// </summary>
    public static class ServiceCatalog
    {
        public const string SysMainName = "SysMain";
        public const string SpoolerName = "Spooler";

        public static readonly IReadOnlyList<CatalogService> All = new[]
        {
            Core("DiagTrack", "DiagTrack"),
            Core("dmwappushservice", "Dmwappush"),
            Core("MapsBroker", "MapsBroker"),
            Core("RetailDemo", "RetailDemo"),
            Core("RemoteRegistry", "RemoteRegistry"),
            Core("Fax", "Fax"),
            Core("WerSvc", "WerSvc"),
            Conditional(SysMainName, "SysMain"),
            Conditional("XblGameSave", "XblGameSave"),
            Conditional("XboxGipSvc", "XboxGipSvc"),
            Conditional("XboxNetApiSvc", "XboxNetApiSvc"),
            Conditional(SpoolerName, "Spooler")
        };

        private static CatalogService Core(string name, string key)
            => new CatalogService(name, ServiceTier.Core,
                "Service" + key + "Title", "Service" + key + "Desc");

        private static CatalogService Conditional(string name, string key)
            => new CatalogService(name, ServiceTier.Conditional,
                "Service" + key + "Title", "Service" + key + "Desc");

        public static CatalogService? Find(string? name)
            => All.FirstOrDefault(s => string.Equals(s.Name, name,
                StringComparison.Ordinal));

        public static ServiceState Classify(CatalogService service,
            ServiceSnapshot snapshot, DeviceFacts device)
        {
            ServiceStateKind kind;
            if (!snapshot.Exists)
            {
                kind = ServiceStateKind.NotInstalled;
            }
            else if (service.Name == SysMainName
                     && !device.SysMainEligible)
            {
                // Locked, not merely unselected: on HDD/unknown or
                // low RAM, Manual SysMain can hurt more than help.
                kind = ServiceStateKind.NotEligible;
            }
            else if (snapshot.StartupType == null)
            {
                kind = ServiceStateKind.Unknown;
            }
            else if (snapshot.StartupType == ServiceStartupType.Manual)
            {
                // No-op: never enters preview, transaction, or batch.
                kind = ServiceStateKind.AlreadyManual;
            }
            else
            {
                kind = ServiceStateKind.Applicable;
            }
            return new ServiceState(service, kind, snapshot);
        }
    }

    public sealed class WindowsDeviceProbe : IDeviceProbe
    {
        public DeviceFacts Read()
            => new DeviceFacts(ReadSystemDriveIsSsd(), ReadTotalRam());

        private static bool? ReadSystemDriveIsSsd()
        {
            try
            {
                string systemDir = Environment.SystemDirectory;
                if (systemDir.Length < 2 || systemDir[1] != ':'
                    || !char.IsAsciiLetter(systemDir[0]))
                    return null;
                string letter = char.ToUpperInvariant(systemDir[0])
                    .ToString();
                uint? diskNumber = null;
                using (var searcher = new ManagementObjectSearcher(
                           @"root\Microsoft\Windows\Storage",
                           "SELECT DiskNumber FROM MSFT_Partition "
                           + "WHERE DriveLetter = '" + letter + "'"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject partition in results)
                    {
                        using (partition)
                        {
                            if (partition["DiskNumber"] != null)
                                diskNumber = Convert.ToUInt32(
                                    partition["DiskNumber"]);
                        }
                    }
                }
                if (diskNumber == null)
                    return null;
                using var diskSearcher = new ManagementObjectSearcher(
                    @"root\Microsoft\Windows\Storage",
                    "SELECT MediaType FROM MSFT_PhysicalDisk "
                    + "WHERE DeviceId = '" + diskNumber.Value + "'");
                using var disks = diskSearcher.Get();
                foreach (ManagementObject disk in disks)
                {
                    using (disk)
                    {
                        if (disk["MediaType"] == null)
                            return null;
                        ushort media = Convert.ToUInt16(disk["MediaType"]);
                        // 4 = SSD, 5 = SCM/NVMe class, 3 = HDD.
                        if (media == 4 || media == 5)
                            return true;
                        if (media == 3)
                            return false;
                        return null;
                    }
                }
                return null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return null;
            }
        }

        private static ulong ReadTotalRam()
        {
            var status = new MemoryStatusEx
            {
                dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>()
            };
            return GlobalMemoryStatusEx(ref status)
                ? status.ullTotalPhys
                : 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(
            ref MemoryStatusEx buffer);
    }

    /// <summary>
    /// SCM access via advapi32 P/Invoke (no new NuGet). Reads use
    /// query-only access so a non-elevated scan works; writes open
    /// with change-config access inside the elevated helper. Only
    /// the startup type is ever changed — a running service is
    /// never stopped, so dependents keep working until restart.
    /// </summary>
    public sealed class WindowsServiceStore : IServiceStore
    {
        private const uint ScManagerConnect = 0x0001;
        private const uint ServiceQueryConfig = 0x0001;
        private const uint ServiceChangeConfig = 0x0002;
        private const uint ServiceQueryStatus = 0x0004;
        private const uint ServiceEnumerateDependents = 0x0008;
        private const uint ServiceNoChange = 0xFFFFFFFF;
        private const uint ServiceConfigDelayedAutoStartInfo = 3;
        private const uint ServiceStateAll = 0x00000003;
        private const uint ServiceRunning = 0x00000004;
        private const int ErrorServiceDoesNotExist = 1060;
        private const int ErrorMoreData = 234;

        public ServiceSnapshot Read(string serviceName)
        {
            IntPtr scm = OpenSCManager(null, null, ScManagerConnect);
            if (scm == IntPtr.Zero)
                throw Win32("OpenSCManager");
            try
            {
                IntPtr service = OpenService(scm, serviceName,
                    ServiceQueryConfig | ServiceQueryStatus
                    | ServiceEnumerateDependents);
                if (service == IntPtr.Zero)
                {
                    if (Marshal.GetLastWin32Error()
                        == ErrorServiceDoesNotExist)
                        return ServiceSnapshot.Missing(serviceName);
                    throw Win32("OpenService " + serviceName);
                }
                try
                {
                    var startup = ReadStartupType(service);
                    bool running = ReadIsRunning(service);
                    var dependents = ReadRunningDependents(service);
                    return new ServiceSnapshot(serviceName, true, startup,
                        running, dependents);
                }
                finally
                {
                    CloseServiceHandle(service);
                }
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        public void SetStartupType(string serviceName,
            ServiceStartupType startupType)
        {
            IntPtr scm = OpenSCManager(null, null, ScManagerConnect);
            if (scm == IntPtr.Zero)
                throw Win32("OpenSCManager");
            try
            {
                IntPtr service = OpenService(scm, serviceName,
                    ServiceChangeConfig | ServiceQueryConfig);
                if (service == IntPtr.Zero)
                    throw Win32("OpenService " + serviceName);
                try
                {
                    uint startType = startupType switch
                    {
                        ServiceStartupType.Automatic => 2,
                        ServiceStartupType.AutomaticDelayed => 2,
                        ServiceStartupType.Manual => 3,
                        ServiceStartupType.Disabled => 4,
                        _ => throw new ArgumentOutOfRangeException(
                            nameof(startupType))
                    };
                    if (!ChangeServiceConfig(service, ServiceNoChange,
                            startType, ServiceNoChange, null, null,
                            IntPtr.Zero, null, null, null, null))
                        throw Win32("ChangeServiceConfig " + serviceName);
                    var delayed = new DelayedAutoStartInfo
                    {
                        fDelayedAutostart =
                            startupType
                            == ServiceStartupType.AutomaticDelayed
                    };
                    if (!ChangeServiceConfig2(service,
                            ServiceConfigDelayedAutoStartInfo,
                            ref delayed))
                        throw Win32("ChangeServiceConfig2 "
                            + serviceName);
                }
                finally
                {
                    CloseServiceHandle(service);
                }
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        private static ServiceStartupType? ReadStartupType(IntPtr service)
        {
            uint needed = 0;
            QueryServiceConfig(service, IntPtr.Zero, 0, out needed);
            if (needed == 0)
                throw Win32("QueryServiceConfig size");
            IntPtr buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!QueryServiceConfig(service, buffer, needed,
                        out _))
                    throw Win32("QueryServiceConfig");
                var config = Marshal.PtrToStructure<QueryServiceConfigData>(
                    buffer);
                switch (config.dwStartType)
                {
                    case 2:
                        return ReadDelayedAutoStart(service)
                            ? ServiceStartupType.AutomaticDelayed
                            : ServiceStartupType.Automatic;
                    case 3:
                        return ServiceStartupType.Manual;
                    case 4:
                        return ServiceStartupType.Disabled;
                    default:
                        // Boot (0) / System (1) / unknown: never
                        // selectable, never written back.
                        return null;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static bool ReadDelayedAutoStart(IntPtr service)
        {
            uint needed = 0;
            QueryServiceConfig2(service,
                ServiceConfigDelayedAutoStartInfo, IntPtr.Zero, 0,
                out needed);
            if (needed == 0)
                return false;
            IntPtr buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!QueryServiceConfig2(service,
                        ServiceConfigDelayedAutoStartInfo, buffer,
                        needed, out _))
                    return false;
                return Marshal.PtrToStructure<DelayedAutoStartInfo>(
                    buffer).fDelayedAutostart;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static bool ReadIsRunning(IntPtr service)
        {
            var status = new ServiceStatusProcess();
            uint needed = 0;
            if (!QueryServiceStatusEx(service, 0, ref status,
                    (uint)Marshal.SizeOf<ServiceStatusProcess>(),
                    out needed))
                return false;
            return status.dwCurrentState == ServiceRunning;
        }

        private static IReadOnlyList<string> ReadRunningDependents(
            IntPtr service)
        {
            var names = new List<string>();
            uint needed = 0;
            uint count = 0;
            EnumDependentServices(service, ServiceStateAll, IntPtr.Zero,
                0, out needed, out count);
            if (needed == 0
                || Marshal.GetLastWin32Error() != ErrorMoreData)
                return names;
            IntPtr buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!EnumDependentServices(service, ServiceStateAll,
                        buffer, needed, out _, out count))
                    return names;
                int stride = Marshal.SizeOf<EnumServiceStatus>();
                for (uint i = 0; i < count; i++)
                {
                    var entry = Marshal.PtrToStructure<
                        EnumServiceStatus>(
                        IntPtr.Add(buffer, (int)(i * stride)));
                    if (entry.ServiceStatus.dwCurrentState
                        == ServiceRunning
                        && entry.lpServiceName != null)
                    {
                        names.Add(entry.lpServiceName);
                    }
                }
                return names;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static InvalidOperationException Win32(string operation)
            => new InvalidOperationException(operation + " failed: "
                + Marshal.GetLastWin32Error());

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct QueryServiceConfigData
        {
            public uint dwServiceType;
            public uint dwStartType;
            public uint dwErrorControl;
            public IntPtr lpBinaryPathName;
            public IntPtr lpLoadOrderGroup;
            public uint dwTagId;
            public IntPtr lpDependencies;
            public IntPtr lpServiceStartName;
            public IntPtr lpDisplayName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DelayedAutoStartInfo
        {
            [MarshalAs(UnmanagedType.Bool)]
            public bool fDelayedAutostart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ServiceStatusProcess
        {
            public uint dwServiceType;
            public uint dwCurrentState;
            public uint dwControlsAccepted;
            public uint dwWin32ExitCode;
            public uint dwServiceSpecificExitCode;
            public uint dwCheckPoint;
            public uint dwWaitHint;
            public uint dwProcessId;
            public uint dwServiceFlags;
        }

        // EnumDependentServices returns ENUM_SERVICE_STATUS, whose
        // embedded SERVICE_STATUS has seven DWORDs — not the
        // nine-DWORD SERVICE_STATUS_PROCESS that QueryServiceStatusEx
        // returns. Using the process variant here would stride past
        // every entry after the first and misread dependents.
        [StructLayout(LayoutKind.Sequential)]
        internal struct ServiceStatus
        {
            public uint dwServiceType;
            public uint dwCurrentState;
            public uint dwControlsAccepted;
            public uint dwWin32ExitCode;
            public uint dwServiceSpecificExitCode;
            public uint dwCheckPoint;
            public uint dwWaitHint;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct EnumServiceStatus
        {
            public string? lpServiceName;
            public string? lpDisplayName;
            public ServiceStatus ServiceStatus;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode,
            SetLastError = true)]
        private static extern IntPtr OpenSCManager(string? machineName,
            string? databaseName, uint desiredAccess);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode,
            SetLastError = true)]
        private static extern IntPtr OpenService(IntPtr scManager,
            string serviceName, uint desiredAccess);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseServiceHandle(IntPtr handle);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode,
            SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryServiceConfig(IntPtr service,
            IntPtr buffer, uint bufferSize, out uint bytesNeeded);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryServiceConfig2(IntPtr service,
            uint infoLevel, IntPtr buffer, uint bufferSize,
            out uint bytesNeeded);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryServiceStatusEx(IntPtr service,
            int infoLevel, ref ServiceStatusProcess buffer,
            uint bufferSize, out uint bytesNeeded);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode,
            SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumDependentServices(IntPtr service,
            uint serviceState, IntPtr buffer, uint bufferSize,
            out uint bytesNeeded, out uint servicesReturned);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode,
            SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ChangeServiceConfig(IntPtr service,
            uint serviceType, uint startType, uint errorControl,
            string? binaryPathName, string? loadOrderGroup,
            IntPtr tagId, string? dependencies,
            string? serviceStartName, string? password,
            string? displayName);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ChangeServiceConfig2(IntPtr service,
            uint infoLevel, ref DelayedAutoStartInfo info);
    }
}
