using System.Diagnostics;

namespace AgentDesk.Core.Contract;

/// <summary>只借已注册的 AgentDesk 登录任务唤起 Host。信号只在调用方等待期间存在。</summary>
public static class HostWake
{
    private const string Signal = @"Local\AgentDesk.WakeHost";

    public static bool Requested
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                if (!EventWaitHandle.TryOpenExisting(Signal, out var request)) return false;
                using (request) return request.WaitOne(0);
            }
            catch (UnauthorizedAccessException) { return false; }
        }
    }

    public static bool Ensure(int timeoutMs = 15000)
    {
        if (IpcClient.IsHostRunning()) return true;
        if (!OperatingSystem.IsWindows()) return false;

        var deadline = Environment.TickCount64 + timeoutMs;
        // 已有控制台的任务是 IgnoreNew，再跑一次任务不会重启崩掉的 Host。
        // 在线的控制台通过轮询接收信号。只允许启动本应用的后台 Host，无可执行路径参数。
        try
        {
            using var signal = new EventWaitHandle(true, EventResetMode.ManualReset, Signal);
            var running = Process.GetProcessesByName("AgentDesk");
            foreach (var process in running) process.Dispose();
            if (running.Length != 0 && Wait(Math.Min(deadline, Environment.TickCount64 + 2300))) return true;
            var accepted = false;
            foreach (var task in new[] { "AgentDesk-Background", "AgentDesk-Elevated" })
            {
                if (Environment.TickCount64 >= deadline) break;
                if (!RunTask(task)) continue;
                accepted = true;
                if (Wait(Math.Min(deadline, Environment.TickCount64 + 6000))) return true;
            }
            return ((accepted || running.Length != 0) && Wait(deadline)) || IpcClient.IsHostRunning();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException)
        {
            return IpcClient.IsHostRunning();
        }
    }

    /// <summary>只在 AI 开始操作时恢复用户已启用的后台托盘。状态探测不打开界面。</summary>
    public static void RestoreBackgroundConsole()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var self = Process.GetCurrentProcess();
        var consoles = Process.GetProcessesByName("AgentDesk");
        try
        {
            if (!consoles.Any(p => p.SessionId == self.SessionId)) RunTask("AgentDesk-Background");
        }
        finally
        {
            foreach (var p in consoles) p.Dispose();
        }
    }

    private static bool Wait(long deadline)
    {
        while (Environment.TickCount64 < deadline)
        {
            if (IpcClient.IsHostRunning()) return true;
            Thread.Sleep(150);
        }
        return false;
    }

    private static bool RunTask(string task)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, "schtasks.exe"), $"/Run /TN {task}")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            });
            if (process == null) return false;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return process.WaitForExit(3000) && process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}
