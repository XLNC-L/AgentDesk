namespace AgentDesk.Core.Contract;

public enum PreviewAction { Keep, Show, Close }

/// <summary>每个分身只自动弹出一次。手动收起后，等下一轮会话再自动显示。</summary>
public sealed class PreviewPolicy
{
    private int _offered;

    public PreviewAction Update(StatusDto? status, bool enabled, bool visible)
    {
        // 只在 Host 已确认注销时关闭。短暂离线、等待重新连接和注销进行中都保留窗口。
        if (status is { State: "LoggedOff", ChildSessionId: 0 })
        {
            _offered = 0;
            return PreviewAction.Close;
        }
        if (status is not { State: "Running", ChildSessionId: > 0 } ||
            _offered == status.ChildSessionId) return PreviewAction.Keep;
        if (visible)
        {
            _offered = status.ChildSessionId;
            return PreviewAction.Keep;
        }
        if (!enabled || !status.AgentActive) return PreviewAction.Keep;
        _offered = status.ChildSessionId;
        return PreviewAction.Show;
    }

    public void Dismiss(int sessionId)
    {
        if (sessionId > 0) _offered = sessionId;
    }
}
