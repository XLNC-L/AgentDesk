using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;

namespace AgentDesk.Agent;

internal static partial class AgentOps
{
    // ------------------------------------------------------------ 按控件找 / 点 / 等

    /// <summary>
    /// 按控件视图逐层走 UIA 树，带节点上限和时间预算。
    /// <para>
    /// 直接用 <c>FindAll(TreeScope.Descendants)</c> 在「服务」「控制面板」这类上千项的
    /// shell 视图上会把整个 UIA 通道拖死（实测 8 秒读超时、后续命令全部排队）。
    /// 这里到点就带着已经走到的节点返回，宁可少标几个，也不能把通道堵死。
    /// </para>
    /// </summary>
    private static (List<AutomationElement> Nodes, bool Truncated) WalkTree(
        AutomationElement root, int maxNodes, int budgetMs)
    {
        var nodes = new List<AutomationElement>();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var queue = new Queue<AutomationElement>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            if (nodes.Count >= maxNodes || watch.ElapsedMilliseconds > budgetMs)
            {
                return (nodes, true);
            }

            var parent = queue.Dequeue();
            AutomationElement? child;
            try
            {
                child = TreeWalker.ControlViewWalker.GetFirstChild(parent);
            }
            catch (Exception)
            {
                continue;
            }

            while (child is not null)
            {
                nodes.Add(child);
                queue.Enqueue(child);

                if (nodes.Count >= maxNodes || watch.ElapsedMilliseconds > budgetMs)
                {
                    return (nodes, true);
                }

                try
                {
                    child = TreeWalker.ControlViewWalker.GetNextSibling(child);
                }
                catch (Exception)
                {
                    break;
                }
            }
        }

        return (nodes, false);
    }

    /// <summary>按名字、自动化 id、类型找控件。名字先精确、再前缀、再包含，避免"保存"命中"另存为"。</summary>
    /// <param name="includeOffscreen">
    /// 把当前滚出可视区的元素也算进来。只有 uia-set 的 --scroll-into-view 需要开：
    /// 别的动作对屏外的元素没法点，而"先滚进可视区"本来就是要处理屏外的那些。
    /// </param>
    private static List<AutomationElement> FindElements(string? name, string? automationId, string? window,
        string? type, int limit, bool includeOffscreen = false)
    {
        var root = string.IsNullOrWhiteSpace(window)
            ? AutomationElement.RootElement
            : FindTopWindow(window!) ?? AutomationElement.RootElement;

        var hits = new List<AutomationElement>();
        var loose = new List<AutomationElement>();
        var wantedType = type?.Replace("ControlType.", string.Empty);

        var (found, _) = WalkTree(root, 1500, 3000);

        var scanned = 0;
        foreach (var element in found)
        {
            if (++scanned > 4000 || hits.Count >= limit)
            {
                break;
            }

            string currentName;
            string currentId;
            string currentType;
            try
            {
                var current = element.Current;
                currentName = current.Name ?? string.Empty;
                currentId = current.AutomationId ?? string.Empty;
                currentType = (current.ControlType?.ProgrammaticName ?? string.Empty).Replace("ControlType.", string.Empty);
                if (current.IsOffscreen && !includeOffscreen)
                {
                    continue;
                }
            }
            catch (Exception)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(automationId)
                && !string.Equals(currentId, automationId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(wantedType)
                && !string.Equals(currentType, wantedType, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(name))
            {
                if (string.Equals(currentName, name, StringComparison.Ordinal))
                {
                    hits.Add(element);
                }
                else if (currentName.Contains(name, StringComparison.OrdinalIgnoreCase))
                {
                    loose.Add(element);
                }
            }
            else
            {
                hits.Add(element);
            }
        }

        foreach (var element in loose)
        {
            if (hits.Count >= limit)
            {
                break;
            }

            hits.Add(element);
        }

        return hits;
    }

    private static object DescribeHit(AutomationElement element, int number)
    {
        IsActionable(element, out var name, out var type, out var id,
            out var x, out var y, out var width, out var height, out var actions);
        return new
        {
            n = number,
            name,
            type,
            id,
            x,
            y,
            width,
            height,
            actions,
        };
    }

    /// <summary>
    /// 按控件点：优先用 UIA 自己的 invoke / toggle / select（不依赖坐标、不怕窗口被挪），
    /// 都不支持才退回点矩形中心。<c>action</c> 为空是"能用模式就用模式"。
    /// </summary>
    public static (bool Ok, string Message, object? Data) UiaClick(
        string? name, string? automationId, string? window, string? type, int index, string? action)
    {
        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(automationId))
        {
            return (false, "uia-click 至少要给 name 或 automation-id。", null);
        }

        var hits = FindElements(name, automationId, window, type, 20);
        if (hits.Count == 0)
        {
            return (false, $"没找到控件（name={name ?? "—"} id={automationId ?? "—"} window={window ?? "整个桌面"}）。"
                           + "先 uia 看一遍当前界面里到底有什么名字。", null);
        }

        if (index < 0 || index >= hits.Count)
        {
            return (false, $"找到 {hits.Count} 个匹配，index={index} 越界（从 0 开始）。", null);
        }

        var element = hits[index];
        var described = DescribeHit(element, index);
        var wanted = string.IsNullOrWhiteSpace(action) ? "auto" : action!.ToLowerInvariant();

        try
        {
            if (wanted is "auto" or "invoke")
            {
                if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke))
                {
                    var (outcome, failure) = InvokeWithDeadline((InvokePattern)invoke, 2500);
                    if (outcome == InvokeOutcome.Timeout)
                    {
                        // 一按就把窗口关掉的那种按钮（"确定""关闭""退出"），UIA 的 invoke 常常等不到回执。
                        // 点击大概率已经生效，所以不报失败，但要告诉调用方别指望回执。
                        return (true, $"已发出点击，但 {Text(element)} 2.5 秒内没回执——多半是它一按就把窗口关了。"
                                      + "后面用 windows / uia 看一下现状，别等这条回执。", described);
                    }

                    if (outcome == InvokeOutcome.Failed)
                    {
                        throw failure!;
                    }

                    return (true, $"已按控件 invoke（不走坐标）：{Text(element)}", described);
                }

                if (wanted == "invoke")
                {
                    return (false, $"{Text(element)} 不支持 invoke。用 --action click 按坐标点，或 --action toggle。", described);
                }
            }

            if (wanted is "auto" or "toggle")
            {
                if (element.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle))
                {
                    var pattern = (TogglePattern)toggle;
                    var before = pattern.Current.ToggleState;
                    pattern.Toggle();
                    return (true, $"已切换 {Text(element)}：{before} → 现在 {pattern.Current.ToggleState}", described);
                }

                if (wanted == "toggle")
                {
                    return (false, $"{Text(element)} 不支持 toggle。", described);
                }
            }

            if (wanted is "auto" or "select")
            {
                if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var select))
                {
                    ((SelectionItemPattern)select).Select();
                    return (true, $"已选中 {Text(element)}", described);
                }

                if (wanted == "select")
                {
                    return (false, $"{Text(element)} 不支持 select。", described);
                }
            }

            if (wanted is "auto" or "collapse" or "expand")
            {
                if (element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expand))
                {
                    var pattern = (ExpandCollapsePattern)expand;
                    if (wanted == "collapse")
                    {
                        pattern.Collapse();
                    }
                    else
                    {
                        pattern.Expand();
                    }

                    return (true, $"已{(wanted == "collapse" ? "收起" : "展开")} {Text(element)}", described);
                }

                if (wanted is "expand" or "collapse")
                {
                    return (false, $"{Text(element)} 不支持展开/收起。", described);
                }
            }

            if (wanted is "auto" or "value")
            {
                if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var value))
                {
                    var pattern = (ValuePattern)value;
                    var text = pattern.Current.Value;
                    return (true, $"{Text(element)} 当前值是「{Clip(text ?? string.Empty, 200)}」。"
                                  + "要改它用 type 先点进去再打字。", described);
                }
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException)
        {
            return (false, $"控件在操作时消失了（界面刷新了？）：{ex.Message}", described);
        }

        // 退回坐标点击。
        IsActionable(element, out _, out _, out _, out var x, out var y, out var width, out var height, out _);
        if (width < 2 || height < 2)
        {
            return (false, $"{Text(element)} 没有可用矩形，也没法按坐标点。", described);
        }

        var centerX = x + width / 2;
        var centerY = y + height / 2;
        EnsureOnDesktop(centerX, centerY);
        NativeInput.Click(centerX, centerY, "left", 1);
        return (true, $"已点 {Text(element)} 的中心 ({centerX},{centerY})（它没有可用的 UIA 模式）", described);
    }

    private enum InvokeOutcome
    {
        Done,
        Timeout,
        Failed,
    }

    /// <summary>
    /// UIA 的 Invoke() 是同步调用，碰到"按完就把窗口关掉、顺手再拉一个进程起来"的按钮
    /// （运行框的确定、各种向导的完成）会一直等不到回执，把整个 Agent 拖死。
    /// 这里给它一个时限：到点就当已经发出去了。
    /// </summary>
    private static (InvokeOutcome Outcome, Exception? Failure) InvokeWithDeadline(InvokePattern pattern, int timeoutMs)
    {
        var task = Task.Run(() =>
        {
            pattern.Invoke();
            return true;
        });

        try
        {
            return task.Wait(timeoutMs)
                ? (InvokeOutcome.Done, null)
                : (InvokeOutcome.Timeout, null);
        }
        catch (AggregateException ex)
        {
            return (InvokeOutcome.Failed, ex.InnerException ?? ex);
        }
    }

    /// <summary>
    /// 往控件里写值：不靠坐标、不靠焦点，直接走控件的 UIA 模式。
    /// 写完回读——有些控件会把值收下再忽略，只看"调用没抛异常"会骗自己。
    /// </summary>
    public static (bool Ok, string Message, object? Data) UiaSet(
        string? name, string? automationId, string? window, string? type, int index,
        string? value, string? rangeValue, string? toggle, string? expand, bool scrollIntoView)
    {
        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(automationId))
        {
            return (false, "uia-set 至少要给 name 或 automation-id。", null);
        }

        var hits = FindElements(name, automationId, window, type, 20, includeOffscreen: scrollIntoView);
        if (hits.Count == 0)
        {
            return (false, $"没找到控件（name={name ?? "—"} id={automationId ?? "—"} window={window ?? "整个桌面"}）。"
                           + "先 uia 看一遍当前界面里到底有什么名字。", null);
        }

        if (index < 0 || index >= hits.Count)
        {
            return (false, $"找到 {hits.Count} 个匹配，index={index} 越界（从 0 开始）。", null);
        }

        var element = hits[index];
        var described = DescribeHit(element, index);
        var done = new List<string>();

        try
        {
            if (scrollIntoView)
            {
                if (!element.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var scrollItem))
                {
                    return (false, $"{Text(element)} 不支持滚进可视区（没有 ScrollItemPattern）。", described);
                }

                try
                {
                    ((ScrollItemPattern)scrollItem).ScrollIntoView();
                }
                catch (InvalidOperationException)
                {
                    return (false, $"{Text(element)} 嘴上说支持滚动，实际不给滚（Win32 下拉列表常见）。"
                                   + "先把它的列表展开（对下拉框用 --expand），或者直接 uia-click 选它。", described);
                }

                done.Add("已滚进可视区");
            }

            if (!string.IsNullOrWhiteSpace(expand))
            {
                if (!element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expandPattern))
                {
                    return (false, $"{Text(element)} 不支持展开/收起（没有 ExpandCollapsePattern）。", described);
                }

                var state = expand.Trim().ToLowerInvariant();
                var pattern = (ExpandCollapsePattern)expandPattern;
                if (state is "collapse" or "off" or "close")
                {
                    pattern.Collapse();
                    Thread.Sleep(150);
                    done.Add($"已收起（现在 {pattern.Current.ExpandCollapseState}）");
                }
                else
                {
                    pattern.Expand();
                    Thread.Sleep(150);
                    done.Add($"已展开（现在 {pattern.Current.ExpandCollapseState}）");
                }
            }

            if (!string.IsNullOrWhiteSpace(toggle))
            {
                if (!element.TryGetCurrentPattern(TogglePattern.Pattern, out var togglePattern))
                {
                    return (false, $"{Text(element)} 不支持开关（没有 TogglePattern）。", described);
                }

                var pattern = (TogglePattern)togglePattern;
                var wanted = toggle.Trim().ToLowerInvariant();
                var before = pattern.Current.ToggleState;

                if (wanted is "on" or "off")
                {
                    var target = wanted == "on" ? ToggleState.On : ToggleState.Off;
                    for (var attempt = 0; attempt < 3 && pattern.Current.ToggleState != target; attempt++)
                    {
                        pattern.Toggle();
                        Thread.Sleep(120);
                    }

                    if (pattern.Current.ToggleState != target)
                    {
                        return (false, $"{Text(element)} 切不到 {wanted}（现在是 {pattern.Current.ToggleState}）。", described);
                    }

                    done.Add($"开关 {before} → {pattern.Current.ToggleState}");
                }
                else
                {
                    pattern.Toggle();
                    Thread.Sleep(120);
                    done.Add($"开关 {before} → {pattern.Current.ToggleState}");
                }
            }

            if (!string.IsNullOrWhiteSpace(rangeValue))
            {
                if (!element.TryGetCurrentPattern(RangeValuePattern.Pattern, out var rangePattern))
                {
                    return (false, $"{Text(element)} 不支持设范围值（没有 RangeValuePattern）。", described);
                }

                var pattern = (RangeValuePattern)rangePattern;
                if (pattern.Current.IsReadOnly)
                {
                    return (false, $"{Text(element)} 是只读的，改不了。", described);
                }

                if (!double.TryParse(rangeValue, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var number))
                {
                    return (false, $"range 要给数字，收到的是「{rangeValue}」。", described);
                }

                var clamped = Math.Clamp(number, pattern.Current.Minimum, pattern.Current.Maximum);
                pattern.SetValue(clamped);
                Thread.Sleep(150);
                var now = pattern.Current.Value;
                if (Math.Abs(now - clamped) > 0.001)
                {
                    return (false, $"写了但没生效：{Text(element)} 现在是 {now}（要的是 {clamped}）。", described);
                }

                done.Add($"范围值设为 {now}{(Math.Abs(clamped - number) > 0.001 ? $"（{number} 超出 {pattern.Current.Minimum}~{pattern.Current.Maximum}，已夹到边界）" : string.Empty)}");
            }

            if (value is not null)
            {
                if (!element.TryGetCurrentPattern(ValuePattern.Pattern, out var valuePattern))
                {
                    return (false, $"{Text(element)} 不支持直接写值（没有 ValuePattern）。先 click 点进去再 type。", described);
                }

                var pattern = (ValuePattern)valuePattern;
                if (pattern.Current.IsReadOnly)
                {
                    return (false, $"{Text(element)} 是只读的，写不进去。", described);
                }

                pattern.SetValue(value);
                // 有的多行编辑框会在末尾自动补换行，比对时把它剥掉，不算"没写进去"
                var wanted = value.TrimEnd('\r', '\n');
                string? readBack = null;
                for (var attempt = 0; attempt < 6; attempt++)
                {
                    Thread.Sleep(250);
                    readBack = pattern.Current.Value;
                    if (string.Equals((readBack ?? string.Empty).TrimEnd('\r', '\n'), wanted, StringComparison.Ordinal))
                    {
                        break;
                    }
                }

                if (!string.Equals((readBack ?? string.Empty).TrimEnd('\r', '\n'), wanted, StringComparison.Ordinal))
                {
                    return (false, $"写了但没生效：{Text(element)} 现在还是「{Clip(readBack ?? string.Empty, 80)}」"
                                   + "（有的控件收下值再忽略，这种只能点进去用 type 打）。", described);
                }

                NudgeTextChange(element);
                done.Add(string.Equals(readBack, value, StringComparison.Ordinal)
                    ? $"已写入「{Clip(value, 80)}」"
                    : $"已写入「{Clip(value, 80)}」（控件自己在末尾补了换行/空格）");
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException)
        {
            return (false, $"控件在操作时消失了（界面刷新了？）：{ex.Message}", described);
        }

        if (done.Count == 0)
        {
            return (false, "没给要做的动作：--value / --range / --toggle on|off / --expand / --collapse / --scroll-into-view。", described);
        }

        return (true, string.Join("；", done) + $" → {Text(element)}", described);
    }

    private const int WmCommand = 0x0111;
    private const int EmSetModify = 0x00B1;
    private const int EnChange = 0x0300;
    private const int CbnEditChange = 0x0005;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetDlgCtrlID(IntPtr hwnd);

    /// <summary>
    /// 老式 Win32 对话框（运行、属性页、各类设置框）靠 EN_CHANGE / CBN_EDITCHANGE 更新按钮状态，
    /// 而 UIA 的 SetValue 走 WM_SETTEXT，不触发这两条通知——值进去了，"确定"却一直是灰的。
    /// 这里补一条通知，让对话框自己把按钮点亮。尽力而为，失败也不影响"值已经写进去"。
    /// </summary>
    private static void NudgeTextChange(AutomationElement element)
    {
        try
        {
            var hwnd = new IntPtr(element.Current.NativeWindowHandle);
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var className = ClassNameOf(hwnd);
            var target = hwnd;
            var isComboChild = false;

            if (className.Equals("Edit", StringComparison.OrdinalIgnoreCase))
            {
                var parent = GetParent(hwnd);
                if (parent != IntPtr.Zero && ClassNameOf(parent).Equals("ComboBox", StringComparison.OrdinalIgnoreCase))
                {
                    target = parent;
                    isComboChild = true;
                }
            }
            else if (!className.Equals("ComboBox", StringComparison.OrdinalIgnoreCase))
            {
                return; // 不是 Win32 输入控件，现代应用自己会跟着刷新
            }

            SendMessage(hwnd, EmSetModify, new IntPtr(1), IntPtr.Zero);

            var dialog = GetParent(target);
            if (dialog == IntPtr.Zero)
            {
                return;
            }

            var id = GetDlgCtrlID(target);
            if (id == 0)
            {
                return;
            }

            var code = isComboChild ? CbnEditChange : EnChange;
            SendMessage(dialog, WmCommand, new IntPtr(((code & 0xFFFF) << 16) | (id & 0xFFFF)), target);
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException
                                       or DllNotFoundException or EntryPointNotFoundException)
        {
            // 补通知只是锦上添花，值本身已经写进去了
        }
    }

    private static string ClassNameOf(IntPtr hwnd)
    {
        var buffer = new StringBuilder(256);
        var length = GetClassName(hwnd, buffer, buffer.Capacity);
        return length > 0 ? buffer.ToString(0, length) : string.Empty;
    }

    private static string Text(AutomationElement element)
    {
        try
        {
            var current = element.Current;
            var name = string.IsNullOrWhiteSpace(current.Name) ? "（无名）" : current.Name;
            var type = (current.ControlType?.ProgrammaticName ?? "ControlType.Custom").Replace("ControlType.", string.Empty);
            return $"{name}「{type}」";
        }
        catch (Exception)
        {
            return "（控件）";
        }
    }

    /// <summary>等控件出现（或消失）。一次 IPC 调用内部轮询，省得 agent 自己 sleep 循环。</summary>
    public static (bool Ok, string Message, object? Data) WaitUia(
        string? name, string? automationId, string? window, string? type, int timeoutMs, int intervalMs, bool disappear)
    {
        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(automationId))
        {
            return (false, "wait --uia 至少要给名字或 automation-id。", null);
        }

        var timeout = Math.Clamp(timeoutMs, 200, 120_000);
        var every = Math.Clamp(intervalMs, 100, 3000);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var lastCount = -1;

        while (true)
        {
            var hits = FindElements(name, automationId, window, type, 5);
            lastCount = hits.Count;

            if (disappear ? hits.Count == 0 : hits.Count > 0)
            {
                var detail = hits.Count > 0 ? DescribeHit(hits[0], 0) : null;
                var verb = disappear ? "已经不在了" : "出现了";
                return (true, $"控件{verb}：{name ?? automationId}（等了 {watch.ElapsedMilliseconds} ms，匹配 {hits.Count} 个）", detail);
            }

            if (watch.ElapsedMilliseconds >= timeout)
            {
                break;
            }

            Thread.Sleep(every);
        }

        return (false, $"等了 {timeout} ms 也没等到控件{(disappear ? "消失" : "出现")}：{name ?? automationId}"
                       + $"（当前匹配 {Math.Max(0, lastCount)} 个）。"
                       + "先 uia 看一眼，名字可能不是你以为的那个（UIA 的 Name 和界面上显示的字不一定一样）。", null);
    }
}
