using System.Runtime.InteropServices;
using System.Text;

namespace AgentDesk.Core;

/// <summary>
/// 用 Windows 自带的 DPAPI（CryptProtectData）加解密一段字符串，作用域是当前用户。
/// <para>
/// 只用来存"子会话登录密码"——那个密码不存就得每次手输，存明文又太糙。
/// DPAPI 的密钥绑在本机当前用户的登录凭据上：换个用户、换台机器都解不开，
/// 拷走 ui.json 也拿不到明文。
/// </para>
/// <para>
/// 放在 Core 里是因为两个进程都要用：控制台读出来送进自己的 RDP 控件，
/// Host 读出来送进它自己那个后台 RDP 控件。同一个用户的 DPAPI 密钥，两边解得开同一份密文。
/// </para>
/// </summary>
public static class Secret
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt,
        int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt,
        int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);

    /// <summary>明文 → base64 密文。空串原样返回。</summary>
    public static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain))
        {
            return string.Empty;
        }

        var bytes = Encoding.UTF8.GetBytes(plain);
        var input = new DataBlob { Size = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
        try
        {
            Marshal.Copy(bytes, 0, input.Data, bytes.Length);
            if (!CryptProtectData(ref input, "AgentDesk", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var output))
            {
                return string.Empty;
            }

            try
            {
                var buffer = new byte[output.Size];
                Marshal.Copy(output.Data, buffer, 0, output.Size);
                return Convert.ToBase64String(buffer);
            }
            finally
            {
                LocalFree(output.Data);
            }
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            Marshal.FreeHGlobal(input.Data);
        }
    }

    /// <summary>base64 密文 → 明文。解不开就当没存过。</summary>
    public static string Unprotect(string cipher)
    {
        if (string.IsNullOrEmpty(cipher))
        {
            return string.Empty;
        }

        try
        {
            var bytes = Convert.FromBase64String(cipher);
            var input = new DataBlob { Size = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
            try
            {
                Marshal.Copy(bytes, 0, input.Data, bytes.Length);
                if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var output))
                {
                    return string.Empty;
                }

                try
                {
                    var buffer = new byte[output.Size];
                    Marshal.Copy(output.Data, buffer, 0, output.Size);
                    return Encoding.UTF8.GetString(buffer);
                }
                finally
                {
                    LocalFree(output.Data);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(input.Data);
            }
        }
        catch
        {
            return string.Empty;
        }
    }
}
