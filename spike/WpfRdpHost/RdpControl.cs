using System.Windows.Forms;

namespace WpfRdpHost;

/// <summary>MsRdpClient10（非脚本化版本），按 CLSID 直接宿主，不需要类型库或 AxImp。</summary>
internal sealed class RdpControl : AxHost
{
    private const string Clsid = "A0C63C30-F08D-4AB4-907C-34905D770C7D";

    public RdpControl() : base(Clsid)
    {
    }

    public object? Ocx => GetOcx();
}
