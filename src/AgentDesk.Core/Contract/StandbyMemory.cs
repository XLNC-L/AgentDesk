using System.Runtime.InteropServices;

namespace AgentDesk.Core.Contract;

/// <summary>连续待命一段时间后回收一次。调用方在 UI 线程按现有心跳采样。</summary>
public sealed class StandbyMemory
{
    private long? _since;
    private bool _released;

    public bool ShouldRelease(bool idle, long now)
    {
        if (!idle)
        {
            _since = null;
            _released = false;
            return false;
        }

        _since ??= now;
        if (_released || now - _since.Value < 3000) return false;
        _released = true;
        return true;
    }

    public static void Release(Action<string> log)
    {
        try
        {
            // 控件已销毁，归还大对象堆和空闲堆段。不要在 UI 线程等 COM 终结器。
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            if (OperatingSystem.IsWindows() && !SetProcessWorkingSetSize(new IntPtr(-1), -1, -1))
                log($"回收待命工作集失败：{Marshal.GetLastWin32Error()}");
        }
        catch (Exception ex)
        {
            log("待命内存回收失败：" + ex.Message);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint minimum, nint maximum);
}
