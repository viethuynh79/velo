using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Olaz.App.Helpers;
using Olaz.App.Host;
using Olaz.Core.Models;

namespace Olaz.App.Views;

public sealed partial class LoginView : UserControl
{
    private ZaloEngine? _engine;
    private byte[]? _lastQrBytes;

    public event Action? OpenDebugRequested;

    public LoginView()
    {
        InitializeComponent();
    }

    public void Bind(ZaloEngine engine)
    {
        _engine = engine;
        engine.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ZaloEngine.Login) or nameof(ZaloEngine.SignOutNotice) or nameof(ZaloEngine.ClientVersion))
                _ = RefreshAsync();
        };
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        if (_engine is null) return;
        VersionText.Text = string.IsNullOrEmpty(_engine.ClientVersion)
            ? ""
            : $"Zalo PC Runtime {_engine.ClientVersion} · WinUI 3";

        if (!string.IsNullOrEmpty(_engine.SignOutNotice))
        {
            NoticeBar.Message = _engine.SignOutNotice;
            NoticeBar.IsOpen = true;
        }
        else
        {
            NoticeBar.IsOpen = false;
        }

        var login = _engine.Login;
        SecondQrBadge.Visibility = login.IsSecondQr && login.Step == LoginStep.WaitingScan
            ? Visibility.Visible
            : Visibility.Collapsed;

        ErrorBar.IsOpen = login.Step == LoginStep.Failed;
        if (login.Step == LoginStep.Failed)
            ErrorBar.Message = login.ErrorMessage ?? "Đăng nhập thất bại. Hãy thử lại.";

        if (login.Step == LoginStep.WaitingConfirm)
        {
            QrContainer.Visibility = Visibility.Collapsed;
            InstructionText.Visibility = Visibility.Collapsed;
            ConfirmPanel.Visibility = Visibility.Visible;
            ConfirmName.Text = login.ConfirmDisplayName ?? "Tài khoản Zalo";
            ConfirmAvatar.DisplayName = ConfirmName.Text;
            ConfirmAvatar.ProfilePicture = await ImageCacheHelper.LoadUrlAsync(login.ConfirmAvatarUrl, _engine.MediaLoader);
            return;
        }

        ConfirmPanel.Visibility = Visibility.Collapsed;
        QrContainer.Visibility = Visibility.Visible;
        InstructionText.Visibility = Visibility.Visible;
        ExpiredOverlay.Visibility = login.Step == LoginStep.Expired ? Visibility.Visible : Visibility.Collapsed;

        if (login.QrImageBytes is { Length: > 0 } bytes)
        {
            LoadingRing.IsActive = false;
            LoadingRing.Visibility = Visibility.Collapsed;
            if (!ReferenceEquals(bytes, _lastQrBytes))
            {
                _lastQrBytes = bytes;
                QrImage.Source = await ImageCacheHelper.FromBytesAsync(bytes, login.IsQrSvg);
            }
        }
        else
        {
            QrImage.Source = null;
            _lastQrBytes = null;
            LoadingRing.IsActive = login.Step == LoginStep.Generating;
            LoadingRing.Visibility = login.Step == LoginStep.Generating ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => _engine?.RefreshQr();
    private void OnOpenDebugClick(object sender, RoutedEventArgs e) => OpenDebugRequested?.Invoke();
}
