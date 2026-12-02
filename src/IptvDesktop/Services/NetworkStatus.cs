using System.Net.NetworkInformation;

namespace IptvDesktop.Services;

/// <summary>
/// 统一的网络可用性状态。系统通知先在线程池合并去重，再由订阅方自行切回 UI 线程。
/// </summary>
public static class NetworkStatus
{
    private const int Online = 1;
    private const int Offline = 0;

    private static int _state;
    private static int _refreshScheduled;

    public static bool IsOnline => Volatile.Read(ref _state) == Online;

    public static event EventHandler? Changed;

    static NetworkStatus()
    {
        _state = Probe() ? Online : Offline;
        try
        {
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        }
        catch
        {
            // 某些精简环境不提供网络通知；仍可通过 Refresh() 主动探测。
        }
    }

    public static void Refresh()
    {
        var isOnline = Probe();
        var next = isOnline ? Online : Offline;
        var previous = Interlocked.Exchange(ref _state, next);
        if (previous != next)
            Changed?.Invoke(null, EventArgs.Empty);
    }

    private static bool Probe()
    {
        try
        {
            return NetworkInterface.GetIsNetworkAvailable();
        }
        catch
        {
            return false;
        }
    }

    private static void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (Interlocked.Exchange(ref _refreshScheduled, 1) != 0)
            return;

        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            try
            {
                Thread.Sleep(150);
                Refresh();
            }
            finally
            {
                Volatile.Write(ref _refreshScheduled, 0);
            }
        }, null);
    }
}
