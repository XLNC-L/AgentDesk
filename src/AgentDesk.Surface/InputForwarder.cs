using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AgentDesk.Core.Contract;

namespace AgentDesk.Surface;

/// <summary>
/// 鼠标输入转发器：一条长连接 + 一个后台线程。
/// <para>
/// 旧实现是在窗口过程里同步 <c>new IpcClient().Send()</c>——每条鼠标移动都要新建 TCP、
/// 等 Host 转发到 Agent 再等回执，整条 RDP 绘制线程都被卡住，手感就是"一卡一卡"。
/// 现在改成：UI 线程只往这里丢一个坐标，转发全部在后台做，且移动指令只保留最新的
/// 一条（旧坐标没有价值），链路再慢也不会堆积。
/// </para>
/// </summary>
internal sealed class InputForwarder : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly object _gate = new();
    private readonly Queue<(string Command, object Arguments)> _queue = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly Thread _worker;

    private bool _moveDirty;
    private int _moveX;
    private int _moveY;
    private volatile bool _stopping;

    // 只在后台线程上访问。
    private TcpClient? _client;
    private StreamWriter? _writer;
    private string _token = string.Empty;

    public InputForwarder()
    {
        _worker = new Thread(Loop)
        {
            IsBackground = true,
            Name = "AgentDesk.InputForwarder",
            Priority = ThreadPriority.AboveNormal,
        };
        _worker.Start();
    }

    /// <summary>记录最新指针位置；连续多次只发最后一条。</summary>
    public void Move(int x, int y)
    {
        lock (_gate)
        {
            _moveX = x;
            _moveY = y;
            _moveDirty = true;
        }

        _signal.Set();
    }

    /// <summary>点击/滚轮这类不能丢的事件，排队逐条发。</summary>
    public void Send(string command, object arguments)
    {
        lock (_gate)
        {
            _queue.Enqueue((command, arguments));
        }

        _signal.Set();
    }

    public void Dispose()
    {
        _stopping = true;
        Reset();
        _signal.Set();

        try
        {
            _worker.Join(500);
        }
        catch (Exception)
        {
            // 退出路径上的失败不重要。
        }

        _signal.Dispose();
    }

    private void Loop()
    {
        while (!_stopping)
        {
            // 点击类事件优先，保证"按下"不会排在一堆移动后面。
            (string Command, object Arguments)? item = null;
            var hasMove = false;
            var x = 0;
            var y = 0;

            lock (_gate)
            {
                if (_queue.Count > 0)
                {
                    item = _queue.Dequeue();
                }
                else if (_moveDirty)
                {
                    hasMove = true;
                    _moveDirty = false;
                    x = _moveX;
                    y = _moveY;
                }
            }

            if (item is { } command)
            {
                Post(command.Command, command.Arguments);
                continue;
            }

            if (hasMove)
            {
                Post("agentMove", new { x, y });
                continue;
            }

            _signal.WaitOne(6);
        }

        Reset();
    }

    private void Post(string command, object arguments)
    {
        var payload = JsonSerializer.Serialize(
            new { token = _token, command, arguments, noReply = true },
            JsonOptions) + "\n";

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                EnsureConnected();
                _writer!.Write(payload);
                _writer.Flush();
                return;
            }
            catch (Exception exception)
            {
                Reset();
                if (attempt == 0)
                {
                    continue;
                }

                Program.Log($"{command} 发送失败：{exception.GetBaseException().Message}");
            }
        }
    }

    private void EnsureConnected()
    {
        if (_writer is not null)
        {
            return;
        }

        var endpoint = IpcEndpointStore.Load()
                       ?? throw new InvalidOperationException("Host 未运行（找不到端点文件）。");

        var client = new TcpClient { NoDelay = true };
        client.Connect(IPAddress.Loopback, endpoint.Port);
        var stream = client.GetStream();
        _client = client;
        _token = endpoint.Token;
        _writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
    }

    /// <summary>丢弃当前连接。</summary>
    private void Reset()
    {
        var client = Interlocked.Exchange(ref _client, null);
        _writer = null;
        if (client is null)
        {
            return;
        }

        try
        {
            client.Dispose();
        }
        catch (Exception)
        {
            // 忽略。
        }
    }
}
