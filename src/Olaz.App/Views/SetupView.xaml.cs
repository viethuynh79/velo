using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Olaz.App.Host;
using Olaz.Core.Runtime;

namespace Olaz.App.Views;

public sealed partial class SetupView : UserControl
{
    private ZaloEngine? _engine;

    public SetupView()
    {
        InitializeComponent();
    }

    public void Bind(ZaloEngine engine)
    {
        _engine = engine;
        engine.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ZaloEngine.SetupProgress) or nameof(ZaloEngine.SetupError))
                Refresh();
        };
        Refresh();
    }

    private void Refresh()
    {
        if (_engine is null) return;
        var p = _engine.SetupProgress;
        StatusText.Text = p.Message;

        if (!string.IsNullOrEmpty(_engine.SetupError))
        {
            ProgressBar.Visibility = Visibility.Collapsed;
            ErrorBar.Message = _engine.SetupError;
            ErrorBar.IsOpen = true;
            RetryButton.Visibility = Visibility.Visible;
            return;
        }

        ErrorBar.IsOpen = false;
        RetryButton.Visibility = Visibility.Collapsed;
        ProgressBar.Visibility = Visibility.Visible;

        if (p.Step == RuntimeSetupStep.Downloading && p.TotalBytes is > 0)
        {
            ProgressBar.IsIndeterminate = false;
            ProgressBar.Value = Math.Clamp(100.0 * p.ReceivedBytes / p.TotalBytes.Value, 0, 100);
        }
        else
        {
            ProgressBar.IsIndeterminate = true;
        }
    }

    private async void OnRetryClick(object sender, RoutedEventArgs e)
    {
        if (_engine is not null)
            await _engine.RetrySetupAsync();
    }
}
