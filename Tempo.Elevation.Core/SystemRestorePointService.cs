using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Tempo.Services.Elevation
{
    /// <summary>
    /// BCL-only Windows System Restore Point service via srclient.dll
    /// SRSetRestorePointW (no WMI/COM package dependencies, zero unsafe blocks).
    /// </summary>
    public sealed class Win32RestorePointService : IRestorePointService
    {
        private const int BeginSystemChange = 100;
        private const int EndSystemChange = 101;
        private const int ApplicationInstall = 0;
        private const int CancelledOperation = 13;
        private const int MaxDescW = 256;
        private const int ErrorSuccess = 0;
        private const int ErrorServiceDisabled = 1058;
        private const int ErrorAlreadyExists = 183;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct RestorePointInfoW
        {
            public int dwEventType;
            public int dwRestorePtType;
            public long llSequenceNumber;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = MaxDescW)]
            public string szDescription;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StateMgrStatus
        {
            public int nStatus;
            public long llSequenceNumber;
        }

        [DllImport("srclient.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SRSetRestorePointW(
            ref RestorePointInfoW pRestorePtSpec,
            out StateMgrStatus pSMgrStatus);

        public RestorePointOutcome TryBegin(string description)
        {
            string safeDesc = string.IsNullOrWhiteSpace(description)
                ? "Tempo PC Optimizer"
                : description.Trim();
            if (safeDesc.Length >= MaxDescW)
                safeDesc = safeDesc.Substring(0, MaxDescW - 1);

            try
            {
                var info = new RestorePointInfoW
                {
                    dwEventType = BeginSystemChange,
                    dwRestorePtType = ApplicationInstall,
                    llSequenceNumber = 0,
                    szDescription = safeDesc
                };

                if (SRSetRestorePointW(ref info, out var status) && status.nStatus == ErrorSuccess)
                {
                    return new RestorePointOutcome(RestorePointStatus.CreatedOrRecent, status.llSequenceNumber);
                }

                int code = status.nStatus != 0 ? status.nStatus : Marshal.GetLastWin32Error();
                if (code == ErrorAlreadyExists)
                {
                    return new RestorePointOutcome(
                        RestorePointStatus.CreatedOrRecent,
                        status.llSequenceNumber,
                        "Windows reused a recent restore point within the 24-hour frequency window.");
                }
                if (code == ErrorServiceDisabled)
                {
                    return new RestorePointOutcome(
                        RestorePointStatus.SkippedDisabled,
                        null,
                        "Windows System Protection is disabled on the system drive.");
                }

                return new RestorePointOutcome(
                    RestorePointStatus.Failed,
                    null,
                    new Win32Exception(code).Message);
            }
            catch (DllNotFoundException ex)
            {
                return new RestorePointOutcome(RestorePointStatus.SkippedDisabled, null, ex.Message);
            }
            catch (EntryPointNotFoundException ex)
            {
                return new RestorePointOutcome(RestorePointStatus.SkippedDisabled, null, ex.Message);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new RestorePointOutcome(RestorePointStatus.Failed, null, ex.Message);
            }
        }

        public void TryEnd(long sequenceNumber)
        {
            if (sequenceNumber <= 0)
                return;

            try
            {
                var info = new RestorePointInfoW
                {
                    dwEventType = EndSystemChange,
                    dwRestorePtType = ApplicationInstall,
                    llSequenceNumber = sequenceNumber,
                    szDescription = string.Empty
                };
                SRSetRestorePointW(ref info, out _);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Best-effort close of the restore point window.
            }
        }
    }
}
