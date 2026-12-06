using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace IptvDesktop.Services;

/// <summary>
/// 基于 Windows DPAPI（CurrentUser）的本地敏感配置加解密辅助：
/// 避免翻译 API Key 以明文形式落在 %LOCALAPPDATA% 配置文件中，同时兼容读取历史明文值。
/// </summary>
internal static class SecretProtector
{
    public const string Prefix = "dpapi:";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("IptvDesktop.TranslationApiKey.v1");

    public static bool IsProtected(string? value) =>
        !string.IsNullOrEmpty(value) && value.StartsWith(Prefix, StringComparison.Ordinal);

    public static string Protect(string? plainText)
    {
        if (string.IsNullOrWhiteSpace(plainText))
            return string.Empty;

        var trimmed = plainText.Trim();
        if (IsProtected(trimmed))
            return trimmed;

        try
        {
            var plainBytes = Encoding.UTF8.GetBytes(trimmed);
            try
            {
                var cipherBytes = CryptBytes(plainBytes, protect: true);
                return Prefix + Convert.ToBase64String(cipherBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Security] DPAPI 加密失败，已退回空值保护：{ex.Message}");
            return string.Empty;
        }
    }

    public static string Unprotect(string? storedValue)
    {
        if (string.IsNullOrWhiteSpace(storedValue))
            return string.Empty;

        var trimmed = storedValue.Trim();
        if (!IsProtected(trimmed))
            return trimmed;

        try
        {
            var cipherBytes = Convert.FromBase64String(trimmed[Prefix.Length..]);
            var plainBytes = CryptBytes(cipherBytes, protect: false);
            try
            {
                return Encoding.UTF8.GetString(plainBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Security] DPAPI 解密失败，请重新配置 API Key：{ex.Message}");
            return string.Empty;
        }
    }

    private const uint CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public nint pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        nint ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint hMem);

    private static byte[] CryptBytes(byte[] input, bool protect)
    {
        nint pIn = Marshal.AllocHGlobal(input.Length);
        nint pEntropy = Marshal.AllocHGlobal(Entropy.Length);
        var outBlob = default(DataBlob);
        try
        {
            Marshal.Copy(input, 0, pIn, input.Length);
            Marshal.Copy(Entropy, 0, pEntropy, Entropy.Length);

            var inBlob = new DataBlob { cbData = input.Length, pbData = pIn };
            var entropyBlob = new DataBlob { cbData = Entropy.Length, pbData = pEntropy };

            bool ok = protect
                ? CryptProtectData(ref inBlob, null, ref entropyBlob, nint.Zero, nint.Zero, CryptProtectUiForbidden, out outBlob)
                : CryptUnprotectData(ref inBlob, nint.Zero, ref entropyBlob, nint.Zero, nint.Zero, CryptProtectUiForbidden, out outBlob);

            if (!ok)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            if (pIn != nint.Zero)
                Marshal.FreeHGlobal(pIn);
            if (pEntropy != nint.Zero)
                Marshal.FreeHGlobal(pEntropy);
            if (outBlob.pbData != nint.Zero)
                LocalFree(outBlob.pbData);
        }
    }
}
