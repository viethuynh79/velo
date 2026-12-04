using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppNotifications;
using Olaz.Core.Runtime;
using Windows.ApplicationModel.DataTransfer;

namespace Olaz.App.Host;

/// <summary>
/// Windows 11 native platform integrations: WinRT Clipboard, Windows 11 AppNotification toasts,
/// taskbar/window title badge, and File Explorer reveal/open.
/// </summary>
public sealed class WindowsPlatformServices : IPlatformServices
{
    private readonly DispatcherQueue _dispatcher;
    private readonly ConcurrentDictionary<string, (Action OnClick, Action OnClose)> _notis = new();
    private bool _notificationsRegistered;

    public event Action<int>? OnBadgeUpdated;
    public event Action<string, string>? OnInAppToastFallback;

    public WindowsPlatformServices(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        TryRegisterAppNotifications();
    }

    private void TryRegisterAppNotifications()
    {
        try
        {
            var mgr = AppNotificationManager.Default;
            mgr.NotificationInvoked += (_, args) =>
            {
                if (args.Arguments.TryGetValue("olazId", out var id) && _notis.TryRemove(id, out var cb))
                    _dispatcher.TryEnqueue(() => cb.OnClick());
            };
            mgr.Register();
            _notificationsRegistered = true;
        }
        catch (Exception ex)
        {
            EngineLog.Shared.Write($"notifier: Windows AppNotification registration unavailable ({ex.Message})");
        }
    }

    public string GetClipboardText()
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.TryEnqueue(async () =>
        {
            try
            {
                var content = Clipboard.GetContent();
                if (content.Contains(StandardDataFormats.Text))
                    tcs.TrySetResult(await content.GetTextAsync());
                else
                    tcs.TrySetResult("");
            }
            catch { tcs.TrySetResult(""); }
        });
        return tcs.Task.Wait(1500) ? tcs.Task.Result : "";
    }

    public void SetClipboardText(string text)
    {
        _dispatcher.TryEnqueue(() =>
        {
            try
            {
                var pkg = new DataPackage();
                pkg.SetText(text);
                Clipboard.SetContent(pkg);
                Clipboard.Flush();
            }
            catch { }
        });
    }

    public List<string> GetClipboardFormats()
    {
        var tcs = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.TryEnqueue(() =>
        {
            try
            {
                var content = Clipboard.GetContent();
                var list = new List<string>();
                if (content.Contains(StandardDataFormats.Text)) list.Add("text/plain");
                if (content.Contains(StandardDataFormats.Html)) list.Add("text/html");
                if (content.Contains(StandardDataFormats.Bitmap)) list.Add("image/png");
                if (content.Contains(StandardDataFormats.StorageItems)) list.Add("text/uri-list");
                tcs.TrySetResult(list);
            }
            catch { tcs.TrySetResult([]); }
        });
        return tcs.Task.Wait(1500) ? tcs.Task.Result : [];
    }

    public void UpdateBadge(int count)
    {
        _dispatcher.TryEnqueue(() => OnBadgeUpdated?.Invoke(count));
    }

    public void ShowNotification(
        string id,
        string title,
        string body,
        string? icon,
        string? tag,
        bool silent,
        Action onClick,
        Action onClose)
    {
        _notis[id] = (onClick, onClose);
        if (_notificationsRegistered)
        {
            try
            {
                var escTitle = SecurityElement.Escape(title) ?? "";
                var escBody = SecurityElement.Escape(body) ?? "";
                var escId = SecurityElement.Escape(id) ?? "";
                var audioXml = silent ? "<audio silent=\"true\" />" : "";
                var xml = $"<toast launch=\"olazId={escId}\"><visual><binding template=\"ToastGeneric\"><text>{escTitle}</text><text>{escBody}</text></binding></visual>{audioXml}</toast>";
                var toast = new AppNotification(xml) { Tag = string.IsNullOrEmpty(tag) ? id[..Math.Min(16, id.Length)] : tag[..Math.Min(16, tag.Length)] };
                AppNotificationManager.Default.Show(toast);
                return;
            }
            catch (Exception ex)
            {
                EngineLog.Shared.Write($"notifier: toast show failed ({ex.Message})");
            }
        }
        _dispatcher.TryEnqueue(() => OnInAppToastFallback?.Invoke(title, body));
    }

    public void CloseNotification(string id)
    {
        if (_notis.TryRemove(id, out var cb))
            _dispatcher.TryEnqueue(() => cb.OnClose());
        if (_notificationsRegistered)
        {
            try { _ = AppNotificationManager.Default.RemoveByTagAsync(id[..Math.Min(16, id.Length)]); } catch { }
        }
    }

    public void OpenPath(string path, bool revealInExplorer)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (revealInExplorer)
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            else
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            EngineLog.Shared.Write($"shell: OpenPath failed ({ex.Message})");
        }
    }
}
