using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentDesk.Core;
using AgentDesk.Core.Contract;
using AgentDesk.Host.Agent;
using AgentDesk.Host.Safety;
using AgentDesk.Session;
using AgentDesk.Session.Interop;

namespace AgentDesk.Host.Ipc;

internal sealed partial class IpcServer
{
    /// <summary>
    /// 一段接管结束：算时长、比窗口与控件、抓尾帧、落报告、清状态，返回给调用方的回执。
    /// 手动 --release 和"停手到期自动收尾"必须走同一段代码——分两处写就会一处修了另一处忘。
    /// 没有进行中的接管时返回一句说明，不报错。
    /// </summary>
    private (string Receipt, string Id) FinishTakeover()
    {
        var since0 = Volatile.Read(ref _ownerSinceTicks);
        if (since0 == 0)
        {
            return ("现在没有进行中的接管，输入本来就是 agent 的。", string.Empty);
        }

        var since = Volatile.Read(ref _ownerSinceTicks);
        var endedAt = DateTime.UtcNow;

        // 座位交回 agent：把接管期间收起来的指示圈放开。
        MutePointer(false);

        // "你操作了多久"要从人最后一次动手算，不能从接管开始算：
        // 人滑两下就走开，座位还挂着等到期，按开始算会报成几百秒，谁看都觉得不对。
        // 一次都没动过手（lastTouch 还是接管那一刻的初值）就报 0 秒，
        // 不能凑个 1 秒——"操作了 1 秒"和"压根没动手"在交接记录里是两回事。
        var lastTouch = Volatile.Read(ref _ownerLastTouchTicks);
        var touched = Volatile.Read(ref _ownerTouched) != 0
                      && lastTouch > since
                      && lastTouch <= endedAt.Ticks;
        var heldFor = since > 0 && touched
            ? (int)Math.Max(1, (lastTouch - since) / TimeSpan.TicksPerSecond)
            : 0;
        var id = _takeoverId ?? DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var wasAuto = _ownerAuto;
        var holdReason = _ownerReason;

        // 1) 窗口增删：交接前后比标题集合。
        var beforeWindows = _ownerBeforeWindows;
        _ownerBeforeWindows = null;
        var opened = new List<string>();
        var closed = new List<string>();
        var windowNote = string.Empty;
        if (beforeWindows is not null)
        {
            var (afterWindows, afterFocus) = SnapshotWindows();
            opened = afterWindows.Except(beforeWindows).Take(6).ToList();
            closed = beforeWindows.Except(afterWindows).Take(6).ToList();
            var parts = new List<string>();
            if (opened.Count > 0)
            {
                parts.Add($"新开 {opened.Count} 个窗口（{string.Join("、", opened)}）");
            }

            if (closed.Count > 0)
            {
                parts.Add($"关掉 {closed.Count} 个（{string.Join("、", closed)}）");
            }

            windowNote = parts.Count == 0
                ? "窗口没有增删，可能只是改内容、填表单、勾选项。"
                : string.Join("；", parts) + "。";

            // 焦点变化单独说一句：窗口都没增删、但人换了窗口继续弄，是接管里最常见的情况。
            var beforeFocus = _ownerBeforeForeground;
            if (!string.IsNullOrWhiteSpace(beforeFocus)
                && !string.IsNullOrWhiteSpace(afterFocus)
                && !string.Equals(beforeFocus, afterFocus, StringComparison.Ordinal))
            {
                windowNote += $"焦点从「{Shorten(beforeFocus)}」挪到了「{Shorten(afterFocus)}」。";
            }
        }

        _ownerBeforeForeground = null;

        // 2) 控件值改动：接管前后各抓一次 UIA 值，只报变了的那几项。
        var beforeUia = _ownerBeforeUia;
        _ownerBeforeUia = null;
        var uiaChanges = new List<string>();
        var uiaNote = string.Empty;
        if (beforeUia is not null)
        {
            var afterUia = SnapshotUiaValues();
            foreach (var pair in afterUia)
            {
                if (beforeUia.TryGetValue(pair.Key, out var oldValue)
                    && !string.Equals(oldValue, pair.Value, StringComparison.Ordinal))
                {
                    var parts = pair.Key.Split('|');
                    var label = parts.Length >= 3 && parts[2].Length > 0
                        ? parts[2]
                        : parts.Length >= 2 && parts[1].Length > 0
                            ? parts[1]
                            : parts[0];
                    uiaChanges.Add($"{label}：「{Shorten(oldValue)}」→「{Shorten(pair.Value)}」");
                }
            }

            var appeared = afterUia.Keys.Except(beforeUia.Keys).Count();
            var vanished = beforeUia.Keys.Except(afterUia.Keys).Count();
            var bits = new List<string>();
            if (uiaChanges.Count > 0)
            {
                bits.Add($"{uiaChanges.Count} 处值改动（{string.Join("；", uiaChanges.Take(6))}）");
            }

            if (appeared > 0)
            {
                bits.Add($"出现 {appeared} 个新控件");
            }

            if (vanished > 0)
            {
                bits.Add($"消失 {vanished} 个");
            }

            uiaNote = bits.Count == 0 ? "控件值也没变。" : string.Join("；", bits) + "。";
        }

        // 3) 对照帧：接管开始那张 + 现在这张。
        var beforeShot = _ownerBeforeShot;
        _ownerBeforeShot = null;
        var frames = StopFrameSampling();
        var afterShot = SnapshotShot("takeover-after-" + id);

        // 4) 落盘，供事后 agentdesk-cli takeover report --id 查。
        var summary = string.Join(" ", new[] { windowNote, uiaNote }.Where(s => s.Length > 0));
        SaveTakeoverReport(new
        {
            id,
            startedAt = since > 0 ? new DateTime(since, DateTimeKind.Utc).ToString("o") : null,
            endedAt = endedAt.ToString("o"),
            heldSeconds = heldFor,
            auto = wasAuto,
            reason = holdReason,
            openedWindows = opened,
            closedWindows = closed,
            uiaChanges,
            beforeShot,
            afterShot,
            frames = frames.Select(f => new
            {
                seq = f.Seq,
                atSeconds = f.AtSeconds,
                path = f.Path,
            }).ToList(),
            frameCount = frames.Count,
            summary,
        });

        // 5) 留着给下一条 status：人在操作完就走开的情况下，agent 只能靠这里
        //    知道自己错过了什么——交还那一刻没有任何东西推得到它。
        Volatile.Write(ref _lastTakeoverEndedAtUnixMs, endedAt.ToUniversalTime()
            .Subtract(DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerMillisecond);
        _lastTakeoverId = id;
        _lastTakeoverSeconds = heldFor;
        _lastTakeoverAuto = wasAuto;
        _lastTakeoverNote = summary.Length > 300 ? summary[..300] + "…" : summary;

        Volatile.Write(ref _ownerUntilTicks, 0);
        Volatile.Write(ref _ownerSinceTicks, 0);
        Volatile.Write(ref _ownerLastTouchTicks, 0);
        Volatile.Write(ref _ownerTouched, 0);
        _ownerReason = null;
        _takeoverId = null;
        _ownerAuto = false;
        _log($"控制权已交回 agent（{id}）" + (heldFor > 0 ? $"，人工共操作 {heldFor} 秒" : "，人没动手"));

        var receipt = new StringBuilder();
        receipt.Append("已交回给 agent，输入命令恢复。")
            .Append(heldFor > 0 ? $"人工这次一共操作了 {heldFor} 秒" : "这次人没动手，座位只是挂着（自动接管误触发或人还没碰）")
            .Append(wasAuto ? "（桌面端检测到人动手，自动开的接管）。" : "。")
            .Append(windowNote)
            .Append(uiaNote);
        if (beforeShot is not null || afterShot is not null)
        {
            receipt.Append("对照截图：").Append(beforeShot ?? "（没抓到）").Append(" → ").Append(afterShot ?? "（没抓到）").Append('。');
        }

        if (frames.Count > 0)
        {
            var marks = string.Join("、", frames.Take(8).Select(f => f.AtSeconds + " 秒"));
            receipt.Append($"过程帧 {frames.Count} 张（")
                .Append(frames.Count > 8 ? marks + " 等" : marks)
                .Append("），要看细节直接打开 ")
                .Append(Path.Combine(_shotDirectory, "takeover"))
                .Append('。');
        }
        else
        {
            receipt.Append("这期间画面没变，没留过程帧。");
        }

        receipt.Append($"完整记录：agentdesk-cli takeover report --id {id}（MCP：agentdesk_takeover {{action:\"report\",id:\"{id}\"}}）。")
            .Append("接手前先用 agentdesk-cli windows 或 agentdesk-screenshot 看一眼现在的状态，别按交接前的旧画面继续点。");

        return (receipt.ToString(), id);
    }
    /// 每秒看一眼接管有没有到期。到期就按"人停手"收尾：落报告、写 lastTakeover、
    /// 停过程帧、清开始时刻——和手动 --release 走同一个 FinishTakeover。
    /// </summary>
    private void CheckOwnerExpiry()
    {
        try
        {
            if (Volatile.Read(ref _ownerSinceTicks) == 0)
            {
                return;
            }

            // until 还是 0 = 这一段刚开、到期时间还没写进去（开段时要先拍快照，几百毫秒）。
            // 这种时候必须当"还没到期"，否则定时器一撞上就把刚开的接管当场收掉。
            var until = Volatile.Read(ref _ownerUntilTicks);
            if (until == 0 || until > DateTime.UtcNow.Ticks)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _ownerFinishBusy, 1, 0) != 0)
            {
                return;
            }

            try
            {
                // 拿锁后再确认一次：这中间人可能又动了一下把到期时间推后了。
                var untilNow = Volatile.Read(ref _ownerUntilTicks);
                if (Volatile.Read(ref _ownerSinceTicks) == 0
                    || untilNow == 0
                    || untilNow > DateTime.UtcNow.Ticks)
                {
                    return;
                }

                var (receipt, id) = FinishTakeover();
                if (id.Length > 0)
                {
                    _log($"接管到期（停手够时长），已自动交回 agent（{id}）");
                    _ = receipt;
                }
            }
            finally
            {
                Interlocked.Exchange(ref _ownerFinishBusy, 0);
            }
        }
        catch (Exception ex)
        {
            _log("接管到期收尾失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 抓一次子会话顶层窗口标题（排掉空白），用于交接前后对比。
    /// 拿不到就返回空集合：窗口枚举失败不该让接管本身失败。
    /// </summary>
    private (HashSet<string> Titles, string? Focus) SnapshotWindows()
    {
        var titles = new HashSet<string>(StringComparer.Ordinal);
        string? focus = null;
        try
        {
            using var doc = JsonDocument.Parse(Forward(AgentCommands.Windows, null));
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data))
                root = data;
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var window in root.EnumerateArray())
                {
                    if (!window.TryGetProperty("title", out var title) ||
                        string.IsNullOrWhiteSpace(title.GetString())) continue;
                    titles.Add(title.GetString()!);
                    if (window.TryGetProperty("foreground", out var fg) && fg.ValueKind == JsonValueKind.True)
                        focus = title.GetString();
                }
            }
        }
        catch (Exception ex)
        {
            _log("接管窗口快照失败：" + ex.Message);
        }
        return (titles, focus);
    }

    private static string TakeoverDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "takeover");

    /// <summary>
    /// 抓一份 UIA 值快照：控件键（类型/id/名字/位置）→ 值。
    /// <para>
    /// 只收"有值或有开关状态"的控件，别的对 diff 没意义。深度 3、上限 300：
    /// 再深就会在接管的那一刻卡住好几秒，人手已经放在鼠标上了。
    /// </para>
    /// </summary>
    private Dictionary<string, string> SnapshotUiaValues()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var raw = Forward(AgentCommands.Uia, new { depth = 3, max = 300, values = true });
            using var document = JsonDocument.Parse(raw);
            if (!document.RootElement.TryGetProperty("data", out var data)
                || !data.TryGetProperty("nodes", out var nodes)
                || nodes.ValueKind != JsonValueKind.Array)
            {
                return values;
            }

            foreach (var node in nodes.EnumerateArray())
            {
                var value = node.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String
                    ? v.GetString()
                    : null;
                var toggle = node.TryGetProperty("toggle", out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString()
                    : null;
                if (string.IsNullOrEmpty(value) && string.IsNullOrEmpty(toggle))
                {
                    continue;
                }

                var name = node.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                var type = node.TryGetProperty("type", out var ty) ? ty.GetString() ?? string.Empty : string.Empty;
                var id = node.TryGetProperty("id", out var i) ? i.GetString() ?? string.Empty : string.Empty;
                var x = node.TryGetProperty("x", out var px) ? px.GetInt32() : 0;
                var y = node.TryGetProperty("y", out var py) ? py.GetInt32() : 0;

                var key = $"{type}|{id}|{name}|{x},{y}";
                values[key] = string.IsNullOrEmpty(value) ? "toggle=" + toggle : value;
            }
        }
        catch (Exception ex)
        {
            _log("抓 UIA 值快照失败（不影响接管）：" + ex.Message);
        }

        return values;
    }

    /// <summary>抓一张图当接管前后的对照帧；抓不到就返回 null，不挡交接。</summary>
    private string? SnapshotShot(string name)
    {
        try
        {
            var path = Path.Combine(_shotDirectory, name + ".jpg");
            var raw = Forward(AgentCommands.Capture, new { path });
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
            {
                return null;
            }

            return File.Exists(path) ? path : null;
        }
        catch (Exception ex)
        {
            _log("抓接管对照帧失败（不影响接管）：" + ex.Message);
            return null;
        }
    }

    /// <summary>开始记过程帧。新一段接管才开始，续期不动它。</summary>
    private void StartFrameSampling(string id)
    {
        StopFrameSampling();
        lock (_frameLock)
        {
            _frames.Clear();
            _frameBytes = 0;
        }

        var folder = Path.Combine(_shotDirectory, "takeover");
        try
        {
            Directory.CreateDirectory(folder);
            var old = new DirectoryInfo(folder).GetFiles("*.jpg")
                .OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            for (var i = 600; i < old.Count; i++)
            {
                try { old[i].Delete(); } catch { }
            }
        }
        catch (Exception ex)
        {
            _log("过程帧目录准备失败（不影响接管）：" + ex.Message);
        }

        var cts = new CancellationTokenSource();
        _frameCts = cts;
        _frameTask = Task.Run(() => SampleFramesAsync(id, cts.Token));
        _log("过程帧采样开始（" + id + "，一秒一张，画面没变就不存）");
    }

    private async Task SampleFramesAsync(string id, CancellationToken token)
    {
        var startedAt = DateTime.UtcNow;
        var lastSavedAt = startedAt;
        byte[]? previous = null;
        var seq = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var elapsed = (int)(DateTime.UtcNow - startedAt).TotalSeconds;
            var name = Path.Combine("takeover", $"frame-{id}-{seq:D3}");
            var (path, finger) = CaptureFrame(name);
            if (path is null || finger is null)
            {
                continue;
            }

            // 跟"上一张留下的"比：慢慢变化的东西（窗口一点点拖开）单帧差都不大，
            // 攒到看得出来了才该留一张。任务栏时钟已经不在指纹里，静止不会刷帧。
            if (previous is not null)
            {
                var diff = Fingerprint.Compare(previous, finger);
                var same = diff.Ratio <= Fingerprint.ChangeRatio && diff.Mean <= Fingerprint.MeanDelta;
                var faint = diff.Mean <= Fingerprint.MeanDelta * 3
                            && DateTime.UtcNow - lastSavedAt < TimeSpan.FromSeconds(2);
                if (same || faint)
                {
                    try { File.Delete(path); } catch { }
                    continue;
                }
            }

            previous = finger;
            lastSavedAt = DateTime.UtcNow;
            lock (_frameLock)
            {
                _frames.Add(new TakeoverFrame(seq, elapsed, path, new FileInfo(path).Length));
                _frameBytes += _frames[^1].Bytes;
                if (_frames.Count >= MaxFramesPerTakeover || _frameBytes >= MaxFrameBytesPerTakeover)
                {
                    _log($"过程帧到上限（{_frames.Count} 张 / {_frameBytes / 1024 / 1024} MB），这轮不再采样");
                    break;
                }
            }

            seq++;
        }
    }

    /// <summary>抓一帧，同时带回来画面指纹（64×36 灰度）。</summary>
    private (string? Path, byte[]? Finger) CaptureFrame(string name)
    {
        try
        {
            var path = Path.Combine(_shotDirectory, name + ".jpg");
            var raw = Forward(AgentCommands.Capture, new { path, fingerprint = true });
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
            {
                return (null, null);
            }

            byte[]? finger = null;
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("fingerprint", out var fingerValue)
                && fingerValue.ValueKind == JsonValueKind.String
                && fingerValue.GetString() is { Length: > 0 } base64)
            {
                try { finger = Convert.FromBase64String(base64); } catch { }
            }

            return (File.Exists(path) ? path : null, finger);
        }
        catch (Exception ex)
        {
            _log("抓过程帧失败（不影响接管）：" + ex.Message);
            return (null, null);
        }
    }

    /// <summary>收工：停采样，把这一轮留下的帧交出去。</summary>
    private List<TakeoverFrame> StopFrameSampling()
    {
        var cts = _frameCts;
        _frameCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            try { _frameTask?.Wait(TimeSpan.FromSeconds(4)); } catch { }
            cts.Dispose();
        }

        _frameTask = null;
        lock (_frameLock)
        {
            return _frames.ToList();
        }
    }

    /// <summary>把一次接管写成 JSON，留在 takeover 目录里给 agent 事后查。</summary>
    private void SaveTakeoverReport(object report)
    {
        try
        {
            Directory.CreateDirectory(TakeoverDirectory);
            var name = (_takeoverId is { Length: > 0 } id ? id : DateTime.Now.ToString("yyyyMMdd-HHmmss")) + ".json";
            var path = Path.Combine(TakeoverDirectory, name);
            File.WriteAllText(path, JsonSerializer.Serialize(report, JsonOptions), new UTF8Encoding(false));
            PruneTakeoverReports();
        }
        catch (Exception ex)
        {
            _log("接管报告写盘失败：" + ex.Message);
        }
    }

    /// <summary>报告只留最近 60 份：一天接手几次，一年也就一千来个小文件。</summary>
    private void PruneTakeoverReports()
    {
        try
        {
            var files = new DirectoryInfo(TakeoverDirectory).GetFiles("*.json");
            if (files.Length <= 60)
            {
                return;
            }

            foreach (var file in files.OrderByDescending(f => f.LastWriteTimeUtc).Skip(60))
            {
                file.Delete();
            }
        }
        catch (Exception)
        {
            // 清理失败不影响写报告。
        }
    }

    /// <summary>
    /// 报告这类"给人看的长文本"用它序列化：中文不转成 \uXXXX、缩进排好，
    /// 免得 agent 拿到的是一坨转义字符还得自己解。
    /// </summary>
    private static readonly JsonSerializerOptions ReadableJsonOptions = new(JsonOptions)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    /// <summary>
    /// 读接管历史：不带 id 列最近若干次，带 id 返回那一份的完整内容。
    /// </summary>
    private string ReadTakeoverReports(string? id, int limit)
    {
        try
        {
            var directory = new DirectoryInfo(TakeoverDirectory);
            if (!directory.Exists)
            {
                return JsonSerializer.Serialize(new ResponseDto(true,
                    "还没有接管记录。人工接手一次之后，这里会留下时长、窗口增删、控件改动和两张截图。"), JsonOptions);
            }

            if (!string.IsNullOrWhiteSpace(id))
            {
                var safe = Path.GetFileName(id.Trim());
                var path = Path.Combine(TakeoverDirectory, safe.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? safe : safe + ".json");
                if (!File.Exists(path))
                {
                    return JsonSerializer.Serialize(new ResponseDto(false,
                        $"没有编号为 {id} 的接管记录。用 agentdesk-cli takeover report 看有哪些。"), JsonOptions);
                }

                var raw = File.ReadAllText(path);
                try
                {
                    // 缩进 + 不转义，agent 一眼就能读。
                    using var document = JsonDocument.Parse(raw);
                    raw = JsonSerializer.Serialize(document.RootElement, ReadableJsonOptions);
                }
                catch (Exception)
                {
                    // 手改坏了就照原样给，至少内容还在。
                }

                // 外层必须是单行：传输层按行读，WriteIndented 会把回执拆成多行、CLI 拿到的只有一个「{」。
                // 缩进只作用在 message 里面那段报告正文上。
                return JsonSerializer.Serialize(new ResponseDto(true, raw), JsonOptions);
            }

            var files = directory.GetFiles("*.json")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(Math.Clamp(limit, 1, 60))
                .ToList();
            if (files.Count == 0)
            {
                return JsonSerializer.Serialize(new ResponseDto(true, "接管目录是空的。"), JsonOptions);
            }

            var lines = new List<string> { $"接管记录  {TakeoverDirectory}（最近 {files.Count} 次）" };
            foreach (var file in files)
            {
                lines.Add("  " + SummarizeTakeoverFile(file));
            }

            return JsonSerializer.Serialize(new ResponseDto(true, string.Join('\n', lines)), JsonOptions);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new ResponseDto(false, "读接管记录失败：" + ex.Message), JsonOptions);
        }
    }

    /// <summary>把一份报告压成一行：时间 · 这次是谁开的 · 几分钟 · 一句变化。</summary>
    private static string SummarizeTakeoverFile(FileInfo file)
    {
        var id = Path.GetFileNameWithoutExtension(file.Name);
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file.FullName));
            var root = document.RootElement;
            var start = root.TryGetProperty("startedAt", out var s) ? s.GetString() : null;
            var seconds = root.TryGetProperty("heldSeconds", out var h) ? h.GetInt32() : 0;
            var auto = root.TryGetProperty("auto", out var a) && a.ValueKind == JsonValueKind.True;
            var summary = root.TryGetProperty("summary", out var sum) ? sum.GetString() : null;
            var when = DateTime.TryParse(start, out var parsed) ? parsed.ToString("MM-dd HH:mm:ss") : id;
            return $"{when}  {(auto ? "自动" : "手动")}  {seconds} 秒  {summary}";
        }
        catch (Exception)
        {
            return id + "  （读不出来，文件可能被改过）";
        }
    }

    /// <summary>把一段值截到几十字：diff 里只留一眼能看懂的部分，别把整段 JSON 塞回执。</summary>
    private static string Shorten(string value, int max = 40)
    {
        var text = value.Replace('\r', ' ').Replace('\n', ' ');
        return text.Length <= max ? text : text[..max] + "…";
    }
}
