using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Sonolocal.Core;

/// <summary>
/// The Authenticode check of a downloaded installer: Windows verifies that
/// the file is intact and signed by a certificate whose chain it trusts
/// (<see cref="WindowsSignerOf"/>); the signer is then compared with the
/// publisher the app expects (<see cref="IsPythonSoftwareFoundation"/>).
/// </summary>
public static class Authenticode
{
    /// <summary>Reads the signer of a file's Authenticode signature (Windows: <see cref="WindowsSignerOf"/>): the name of the signing certificate, or <see langword="null"/> when the file is not intactly signed by a trusted certificate.</summary>
    public delegate string? SignerOf(string path);

    /// <summary>The signer of python.org's installers (the certificate's name).</summary>
    public const string PythonSoftwareFoundation = "Python Software Foundation";

    /// <summary>
    /// Whether a signer names the Python Software Foundation exactly: either
    /// as the bare certificate name Windows reports, or as the value of one
    /// of the certificate subject's entries ("CN=Python Software Foundation").
    /// </summary>
    public static bool IsPythonSoftwareFoundation(string? signer) =>
        signer?.Split(',').Any(part =>
            part.Trim() is PythonSoftwareFoundation
            || part.Trim().EndsWith("=" + PythonSoftwareFoundation, StringComparison.Ordinal)) == true;

    /// <summary>
    /// The name of the file's signer when its Authenticode signature is
    /// intact and chains to a trusted root, otherwise <see langword="null"/>.
    /// No dialog is shown and revocation is not checked (the Python Software
    /// Foundation signs with short-lived certificates under a trusted
    /// timestamp).
    /// </summary>
    [ExcludeFromCodeCoverage] // OS seam: WinVerifyTrust; the decision is tested via injected signers
    public static string? WindowsSignerOf(string path)
    {
        var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
        var fileInfo = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = path,
        };
        var fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = WTD_UI_NONE,
                fdwRevocationChecks = WTD_REVOKE_NONE,
                dwUnionChoice = WTD_CHOICE_FILE,
                pFile = fileInfoPtr,
                dwStateAction = WTD_STATEACTION_VERIFY,
            };
            try
            {
                if (WinVerifyTrust(IntPtr.Zero, ref action, ref data) != 0)
                {
                    return null;
                }

                // the signer's name from the verification's state data (released by the close below)
                var providerData = WTHelperProvDataFromStateData(data.hWVTStateData);
                var signer = providerData == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvSignerFromChain(providerData, 0, false, 0);
                // WTHelperGetProvCertFromChain yields the provider's certificate record, whose pCert is the certificate
                var record = WTHelperGetProvCertFromChain(signer, 0);
                var certificate = record == IntPtr.Zero ? IntPtr.Zero : Marshal.PtrToStructure<CRYPT_PROVIDER_CERT>(record).pCert;
                if (certificate == IntPtr.Zero)
                {
                    return null;
                }

                var size = CertGetNameStringW(certificate, CERT_NAME_SIMPLE_DISPLAY_TYPE, 0, IntPtr.Zero, null, 0);
                if (size <= 1)
                {
                    return null;
                }

                var name = new char[size];
                var written = CertGetNameStringW(certificate, CERT_NAME_SIMPLE_DISPLAY_TYPE, 0, IntPtr.Zero, name, size);
                return written > 1 ? new string(name, 0, (int)written - 1) : null;
            }
            finally
            {
                // releases the state data the verification allocated
                data.dwStateAction = WTD_STATEACTION_CLOSE;
                _ = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            }
        }
        finally
        {
            Marshal.DestroyStructure<WINTRUST_FILE_INFO>(fileInfoPtr);
            Marshal.FreeHGlobal(fileInfoPtr);
        }
    }

    private const uint WTD_UI_NONE = 2;
    private const uint WTD_REVOKE_NONE = 0;
    private const uint WTD_CHOICE_FILE = 1;
    private const uint WTD_STATEACTION_VERIFY = 1;
    private const uint WTD_STATEACTION_CLOSE = 2;
    private const uint CERT_NAME_SIMPLE_DISPLAY_TYPE = 4;

    /// <summary>The head of wintrust's CRYPT_PROVIDER_CERT record (only the field read here is declared).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct CRYPT_PROVIDER_CERT
    {
        public uint cbStruct;
        public IntPtr pCert;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_DATA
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

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid actionId, ref WINTRUST_DATA data);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr hStateData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr pProvData, uint idxSigner, [MarshalAs(UnmanagedType.Bool)] bool fCounterSigner, uint idxCounterSigner);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr pSgnr, uint idxCert);

    [DllImport("crypt32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint CertGetNameStringW(IntPtr pCertContext, uint dwType, uint dwFlags, IntPtr pvTypePara, char[]? pszNameString, uint cchNameString);
}
