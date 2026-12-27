using System.Diagnostics;
using System.Text.Json;
using AgentDesk.Core;
using AgentDesk.Session.Interop;

namespace AgentDesk.Session;

/// <summary>同一 Windows 用户的单实例托盘应用可能被分身登录时的自启动带走。</summary>
internal sealed class TrayAppRecovery
{
    private static readonly (string Name, string AppId)[] Apps =
    [
        ("EarTrumpet", "40459File-New-Project.EarTrumpet_1sdd7yawvg6ne!EarTrumpet"),
        ("TranslucentTB", "28017CharlesMilette.TranslucentTB_v826wp6bftszj!TranslucentTB"),
    ];

    private readonly Func<uint, string, bool> _isRunning;
    private readonly Action<string> _launch;
    private readonly HashSet<string> _original = new();
    private readonly HashSet<string> _seenInChild = new();
    private uint _mainId;

    private readonly string? _file;
    private uint _childId;

    public TrayAppRecovery() : this(ChildSessionApi.HasProcess, LaunchPackage, ChildSessionMarker.FilePath + ".tray") { }

    internal TrayAppRecovery(Func<uint, string, bool> isRunning, Action<string> launch, string? file = null)
    {
        _isRunning = isRunning;
        _launch = launch;
        _file = file;
    }

    public void RememberMainDesktop()
    {
        using var host = Process.GetCurrentProcess();
        lock (_original)
        {
            _mainId = (uint)host.SessionId;
            _childId = 0;
            _original.Clear();
            _seenInChild.Clear();
            foreach (var (name, _) in Apps)
            {
                if (_isRunning(_mainId, name))
                {
                    _original.Add(name);
                }
            }
        }
    }

    // Host 被强制重启后，主桌面上可能已经找不到原来的进程。
    private sealed record Snapshot(uint Main, uint Child, string[] Original, string[] Seen);

    public void Bind(uint child, bool resume, Action<string> log)
    {
        lock (_original)
        {
            _childId = child;
            if (resume && _file != null && File.Exists(_file))
            {
                try
                {
                    var saved = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(_file));
                    if (saved?.Child == child && saved.Main == _mainId)
                    {
                        foreach (var (name, _) in Apps)
                        {
                            if (saved.Original?.Contains(name) != true) continue;
                            _original.Add(name);
                            if (saved.Seen?.Contains(name) == true) _seenInChild.Add(name);
                        }
                    }
                }
                catch (Exception ex) { log("读取托盘恢复记录失败：" + ex.Message); }
            }
            Save();
        }
        ObserveChild(child);
    }

    private void Save()
    {
        if (_file == null || _childId == 0) return;
        try
        {
            File.WriteAllText(_file, JsonSerializer.Serialize(
                new Snapshot(_mainId, _childId, _original.ToArray(), _seenInChild.ToArray())));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // 有时分身里的实例先退，有时同名进程短暂重叠，不能只在注销前取一次快照。
    public void ObserveChild(uint childId)
    {
        lock (_original)
        {
            foreach (var name in _original)
            {
                if (!_seenInChild.Contains(name) && _isRunning(childId, name))
                {
                    _seenInChild.Add(name);
                    Save();
                }
            }
        }
    }

    private static void LaunchPackage(string appId)
    {
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        using var process = Process.Start(new ProcessStartInfo(explorer, @"shell:AppsFolder\" + appId)
        {
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        });
    }

    public void Restore(Action<string> log)
    {
        string[] displaced;
        lock (_original)
        {
            displaced = _seenInChild.ToArray();
            _childId = 0;
            try { if (_file != null) File.Delete(_file); }
            catch (Exception ex) { log("清理托盘恢复记录失败：" + ex.Message); }
            _childId = 0;
            _original.Clear();
            _seenInChild.Clear();
        }

        foreach (var (name, appId) in Apps)
        {
            if (!displaced.Contains(name) || _isRunning(_mainId, name))
            {
                continue;
            }

            try
            {
                _launch(appId);
                log($"分身已注销，已请求主桌面恢复 {name}");
            }
            catch (Exception ex)
            {
                log($"主桌面恢复 {name} 失败：{ex.Message}");
            }
        }
    }
}
