using System;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Tempo.Services.Optimization.Transactions
{
    /// <summary>
    /// System Restore Point via SRSetRestorePointW (SrClient.dll), loaded
    /// lazily by P/Invoke on first use. Creation requires elevation; the
    /// unelevated UI honestly reports SkippedNotElevated and the actual
    /// creation moves to the Batch Elevated Helper (Slice 2). Windows may
    /// skip creation when a point exists within 24 hours and still return
    /// success with the previous sequence number, hence CreatedOrRecent.
    /// We never write SystemRestorePointCreationFrequency.
    /// </summary>
    internal sealed class SystemRestorePointService : IRestorePointService
    {
        private const int BeginSystemChange = 100;
        private const int EndSystemChange = 101;
        private const int ModifySettings = 12;
        private const int ErrorServiceDisabled = 1058;
        private const int ErrorAccessDenied = 5;

        public RestorePointOutcome TryBegin(string description)
        {
            if (!IsAdministrator())
                return new RestorePointOutcome(RestorePointStatus.SkippedNotElevated,
                    Warning: "Restore point needs elevation; ledger-only rollback applies.");
            try
            {
                var info = new RestorePointInfo
                {
                    EventType = BeginSystemChange,
                    RestorePointType = ModifySettings,
                    SequenceNumber = 0,
                    Description = Truncate(description, 255)
                };
                bool ok = SRSetRestorePointW(ref info, out StateMgrStatus status);
                if (ok && status.Status == 0)
                    return new RestorePointOutcome(RestorePointStatus.CreatedOrRecent,
                        status.SequenceNumber,
                        "Windows may reuse a restore point from the last 24 hours.");
                return MapFailure(status.Status);
            }
            catch (DllNotFoundException)
            {
                return new RestorePointOutcome(RestorePointStatus.SkippedDisabled,
                    Warning: "System Restore is unavailable on this device.");
            }
            catch (EntryPointNotFoundException)
            {
                return new RestorePointOutcome(RestorePointStatus.SkippedDisabled,
                    Warning: "System Restore is unavailable on this device.");
            }
        }

        public void TryEnd(long sequenceNumber)
        {
            if (!IsAdministrator())
                return;
            try
            {
                var info = new RestorePointInfo
                {
                    EventType = EndSystemChange,
                    RestorePointType = ModifySettings,
                    SequenceNumber = sequenceNumber,
                    Description = string.Empty
                };
                SRSetRestorePointW(ref info, out _);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        private static RestorePointOutcome MapFailure(int status) => status switch
        {
            ErrorServiceDisabled => new RestorePointOutcome(
                RestorePointStatus.SkippedDisabled,
                Warning: "System Protection is turned off; ledger-only rollback applies."),
            ErrorAccessDenied => new RestorePointOutcome(
                RestorePointStatus.SkippedNotElevated,
                Warning: "Restore point needs elevation; ledger-only rollback applies."),
            _ => new RestorePointOutcome(RestorePointStatus.Failed,
                Warning: "Restore point creation failed (status " + status + ").")
        };

        private static bool IsAdministrator()
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity)
                .IsInRole(WindowsBuiltInRole.Administrator);
        }

        private static string Truncate(string value, int max)
            => value.Length <= max ? value : value.Substring(0, max);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct RestorePointInfo
        {
            public int EventType;
            public int RestorePointType;
            public long SequenceNumber;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string Description;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StateMgrStatus
        {
            public int Status;
            public long SequenceNumber;
        }

        [DllImport("SrClient.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SRSetRestorePointW(
            ref RestorePointInfo restorePointInfo, out StateMgrStatus status);
    }
}
