using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace AgentDesk.Desktop;

/// <summary>
/// 远程桌面客户端许可缓存（<c>HKLM\SOFTWARE\Microsoft\MSLicensing</c>）。
/// <para>
/// 258「这台计算机没有远程桌面客户端访问许可证」有两个来源：一是这个缓存脏了，
/// 二是 <c>RCM\Licensing Core\LicensingMode</c> 被写成了非标准值。客户端版没有 CAL 服务器，
/// 许可只能靠首次连接协商出来的临时许可，缓存一坏就再也谈不下来。
/// </para>
/// <para>
/// 处理办法是先导出备份再删键，让客户端重新协商一次。实测多数情况下删完立刻能连。
/// 删之前一定备份：这个键里存着机器级的许可信息，删掉之后要能还回去。
/// </para>
/// </summary>
internal static class LicenseCache
{
    private const string KeyPath = @"SOFTWARE\Microsoft\MSLicensing";

    /// <summary>备份目录，和之前手工备份的 MSLicensing.reg 放一起。</summary>
    private static string BackupDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "backup");

    /// <summary>
    /// 清掉许可缓存。true = 确实删掉了，调用方可以立刻重试连接。
    /// </summary>
    public static bool TryClear(out string note)
    {
        try
        {
            using var microsoft = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft", writable: true);
            if (microsoft is null)
            {
                note = @"打不开 HKLM\SOFTWARE\Microsoft";
                return false;
            }

            using var licensing = microsoft.OpenSubKey("MSLicensing");
            if (licensing is null)
            {
                note = "许可缓存本来就不存在（系统走了另一条路径），不需要清";
                return false;
            }

            var backup = Backup();
            microsoft.DeleteSubKeyTree("MSLicensing", throwOnMissingSubKey: false);
            note = backup is null
                ? "已清掉许可缓存（备份失败，但键已删除）"
                : $"已清掉许可缓存，旧值备份在 {backup}";
            return true;
        }
        catch (Exception ex)
        {
            note = "清许可缓存失败：" + ex.GetBaseException().Message;
            return false;
        }
    }

    /// <summary>把当前缓存导出成 .reg。失败返回 null，不挡删除。</summary>
    private static string? Backup()
    {
        try
        {
            Directory.CreateDirectory(BackupDirectory);
            var path = Path.Combine(BackupDirectory, $"MSLicensing-{DateTime.Now:yyyyMMdd-HHmmss}.reg");

            var info = new ProcessStartInfo("reg.exe", $"export \"HKLM\\{KeyPath}\" \"{path}\" /y")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using var process = Process.Start(info);
            if (process is null)
            {
                return null;
            }

            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit(8000);

            return process.ExitCode == 0 && File.Exists(path) ? path : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}