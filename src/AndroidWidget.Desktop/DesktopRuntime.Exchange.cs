using AndroidWidget.CompanionHost;
using Avalonia.Threading;

namespace AndroidWidget.Desktop;

internal sealed partial class DesktopRuntime
{
    private readonly HashSet<ExchangeWindow> _incomingWindows = [];

    private void StopExchange()
    {
        Host.ShareRequested -= ShareRequested;
        foreach (var window in _incomingWindows.ToArray()) window.Close();
    }

    private void ShareRequested(object? sender, CompanionShareRequest request)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (request.Lifetime.IsCancellationRequested) return;
            foreach (var receipt in _incomingWindows.Where(window => window.IsReceiptFor(request)).ToArray())
                receipt.Close();

            if (_stopping || _incomingWindows.Count >= 4)
            {
                _ = request.RejectAsync();
                return;
            }

            try
            {
                var window = new ExchangeWindow(this, request) { Topmost = Settings.Current.Topmost };
                window.Closed += (_, _) => _incomingWindows.Remove(window);
                _incomingWindows.Add(window);
                try { window.Show(); }
                catch
                {
                    _incomingWindows.Remove(window);
                    window.Close();
                    throw;
                }
            }
            catch (Exception)
            {
                _ = request.RejectAsync();
            }
        });
    }

    internal CompanionDeviceState? ShareDestination(PortableAdbDevice device)
    {
        var matches = Host.Devices.Where(d => d.IsConnected && d.SupportsSharing &&
            BelongsTo(device, d.ClientTag)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
}
