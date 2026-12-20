using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Tempo.Services.Elevation
{
    public sealed record AuthenticodeInspection(
        bool SignatureValid,
        string? Publisher,
        string? SubjectDistinguishedName,
        IReadOnlyList<string> EnhancedKeyUsageOids);

    /// <summary>
    /// Authenticode verification via WinVerifyTrust (cache-only revocation check,
    /// never accepting revoked or self-signed chains) and strict RDN publisher
    /// validation without substring matching.
    /// </summary>
    public static class AuthenticodeVerifier
    {
        public const string CodeSigningEkuOid = "1.3.6.1.5.5.7.3.3";

        private const string CommonNameOid = "2.5.4.3";
        private const string OrganizationOid = "2.5.4.10";

        public static AuthenticodeInspection VerifyFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return new AuthenticodeInspection(false, null, null, Array.Empty<string>());

            try
            {
                if (!WinVerifyTrustFile(filePath))
                    return new AuthenticodeInspection(false, null, null, Array.Empty<string>());

#pragma warning disable SYSLIB0057
                using var rawCert = X509Certificate.CreateFromSignedFile(filePath);
#pragma warning restore SYSLIB0057
                using var cert = new X509Certificate2(rawCert);

                string simpleName = cert.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
                string? publisher = string.IsNullOrWhiteSpace(simpleName) ? null : simpleName.Trim();

                var ekuOids = new List<string>();
                foreach (var ext in cert.Extensions)
                {
                    if (ext is X509EnhancedKeyUsageExtension eku)
                    {
                        foreach (var oid in eku.EnhancedKeyUsages)
                        {
                            if (!string.IsNullOrWhiteSpace(oid.Value))
                                ekuOids.Add(oid.Value);
                        }
                    }
                }

                return new AuthenticodeInspection(true, publisher, cert.Subject, ekuOids);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new AuthenticodeInspection(false, null, null, Array.Empty<string>());
            }
        }

        public static bool IsExactPublisherMatch(
            string? publisher,
            string? subjectDistinguishedName,
            string expectedPublisher)
        {
            if (string.IsNullOrWhiteSpace(expectedPublisher)
                || string.IsNullOrWhiteSpace(publisher))
                return false;

            string expected = expectedPublisher.Trim();
            if (!string.Equals(publisher.Trim(), expected, StringComparison.Ordinal))
                return false;

            if (string.IsNullOrWhiteSpace(subjectDistinguishedName))
                return true;

            try
            {
                var dn = new X500DistinguishedName(subjectDistinguishedName);
                bool hasExpectedEntity = false;
                foreach (var rdn in dn.EnumerateRelativeDistinguishedNames())
                {
                    string? oid = rdn.GetSingleElementType()?.Value;
                    if (oid != CommonNameOid && oid != OrganizationOid)
                        continue;

                    string? val = rdn.GetSingleElementValue()?.Trim();
                    if (string.IsNullOrEmpty(val))
                        return false;

                    if (!string.Equals(val, expected, StringComparison.Ordinal))
                        return false;

                    hasExpectedEntity = true;
                }
                return hasExpectedEntity;
            }
            catch (CryptographicException)
            {
                return false;
            }
        }

        private static bool WinVerifyTrustFile(string filePath)
        {
            var actionId = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
            IntPtr filePathPtr = Marshal.StringToCoTaskMemUni(filePath);
            IntPtr fileInfoPtr = IntPtr.Zero;
            try
            {
                var fileInfo = new WinTrustFileInfo
                {
                    cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
                    pcwszFilePath = filePathPtr,
                    hFile = IntPtr.Zero,
                    pgKnownSubject = IntPtr.Zero
                };
                fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WinTrustFileInfo>());
                Marshal.StructureToPtr(fileInfo, fileInfoPtr, fDeleteOld: false);

                int Verify(uint revocationChecks, uint provFlags)
                {
                    var data = new WinTrustData
                    {
                        cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                        dwUIChoice = 2, // WTD_UI_NONE
                        fdwRevocationChecks = revocationChecks,
                        dwUnionChoice = 1, // WTD_CHOICE_FILE
                        pFile = fileInfoPtr,
                        dwStateAction = 1, // WTD_STATEACTION_VERIFY
                        dwProvFlags = provFlags
                    };

                    try
                    {
                        return WinVerifyTrust(IntPtr.Zero, ref actionId, ref data);
                    }
                    finally
                    {
                        data.dwStateAction = 2; // WTD_STATEACTION_CLOSE
                        WinVerifyTrust(IntPtr.Zero, ref actionId, ref data);
                    }
                }

                const uint WtdRevokeWholeChain = 1;
                const uint WtdRevokeNone = 0;
                const uint WtdCacheOnlyUrlRetrieval = 0x00001000;
                const uint WtdRevocationCheckNone = 0x00000010;

                int result = Verify(WtdRevokeWholeChain, WtdCacheOnlyUrlRetrieval);
                if (result == unchecked((int)0x80092013)   // CRYPT_E_REVOCATION_OFFLINE
                    || result == unchecked((int)0x80092012)) // CRYPT_E_NO_REVOCATION_CHECK
                {
                    result = Verify(WtdRevokeNone,
                        WtdCacheOnlyUrlRetrieval | WtdRevocationCheckNone);
                }

                return result == 0;
            }
            finally
            {
                if (fileInfoPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fileInfoPtr);
                Marshal.FreeCoTaskMem(filePathPtr);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WinTrustFileInfo
        {
            public uint cbStruct;
            public IntPtr pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WinTrustData
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public IntPtr pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
            public IntPtr pSignatureSettings;
        }

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
        private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WinTrustData pWVTData);
    }
}
