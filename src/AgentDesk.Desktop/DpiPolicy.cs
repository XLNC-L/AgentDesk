namespace AgentDesk.Desktop;

internal static class DpiPolicy
{
    public static bool Matches(uint window, uint monitor) =>
        window == 0 || monitor == 0 || window == monitor;

    public static double ToDipScale(uint dpi) => dpi == 0 ? 1 : 96d / dpi;
}
