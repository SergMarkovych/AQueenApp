using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace AQueen.Helper
{
    // AB#862: DPAPI CurrentUser decryption (CryptUnprotectData), the read half of the host's
    // DpapiNativeMethods. Called directly rather than through the ProtectedData package, which
    // the solution does not reference. Blittable signatures only.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Interoperability", "SYSLIB1054:Use LibraryImportAttribute instead of DllImportAttribute",
        Justification = "LibraryImport needs AllowUnsafeBlocks; these signatures are blittable, so DllImport generates no marshalling stub either.")]
    internal static class HostSecretNativeMethods
    {
        private const int CryptProtectUiForbidden = 0x1;

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int Size;
            public IntPtr Data;
        }

        internal static byte[] Unprotect(byte[] blob, byte[] entropy)
        {
            ArgumentNullException.ThrowIfNull(blob);
            ArgumentNullException.ThrowIfNull(entropy);

            var inputHandle = GCHandle.Alloc(blob, GCHandleType.Pinned);
            var entropyHandle = GCHandle.Alloc(entropy, GCHandleType.Pinned);
            var output = default(DataBlob);
            try
            {
                var inputBlob = new DataBlob { Size = blob.Length, Data = inputHandle.AddrOfPinnedObject() };
                var entropyBlob = new DataBlob { Size = entropy.Length, Data = entropyHandle.AddrOfPinnedObject() };
                if (CryptUnprotectData(ref inputBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output) == 0)
                {
                    throw new CryptographicException(Marshal.GetLastPInvokeError());
                }

                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally
            {
                if (output.Data != IntPtr.Zero)
                {
                    Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size);
                    LocalFree(output.Data);
                }

                inputHandle.Free();
                entropyHandle.Free();
            }
        }

        [DllImport("crypt32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int CryptUnprotectData(ref DataBlob dataIn, IntPtr description, ref DataBlob optionalEntropy, IntPtr reserved, IntPtr promptStruct, int flags, out DataBlob dataOut);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr LocalFree(IntPtr memory);
    }
}
