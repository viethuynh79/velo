using Microsoft.UI.Xaml;
using Olaz.App.Helpers;
using Olaz.App.Host;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Olaz.App.Views;

public sealed partial class MediaViewerWindow : Window
{
    private readonly ZaloEngine _engine;
    private readonly string _source;
    private readonly string? _convId;
    private readonly string? _msgId;
    private string? _resolvedFilePath;

    public MediaViewerWindow(ZaloEngine engine, string sourceUrlOrPath, string title, string? convId = null, string? msgId = null)
    {
        InitializeComponent();
        _engine = engine;
        _source = sourceUrlOrPath;
        _convId = convId;
        _msgId = msgId;
        TitleText.Text = string.IsNullOrWhiteSpace(title) ? "Hình ảnh" : title;
        ExtendsContentIntoTitleBar = true;
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            var img = await ImageCacheHelper.LoadUrlAsync(_source, _engine.MediaLoader);
            if (img is null && !string.IsNullOrEmpty(_convId) && !string.IsNullOrEmpty(_msgId))
            {
                _resolvedFilePath = await _engine.ResolveMediaLocalPathAsync(_convId, _msgId, "photo");
                if (_resolvedFilePath is not null)
                    img = await ImageCacheHelper.LoadUrlAsync(_resolvedFilePath, _engine.MediaLoader);
            }
            FullImage.Source = img;
        }
        finally
        {
            LoadingRing.IsActive = false;
            LoadingRing.Visibility = Visibility.Collapsed;
        }
    }

    private void OnZoomIn(object sender, RoutedEventArgs e) =>
        ZoomScroller.ChangeView(null, null, Math.Min(5f, ZoomScroller.ZoomFactor + 0.35f));

    private void OnZoomOut(object sender, RoutedEventArgs e) =>
        ZoomScroller.ChangeView(null, null, Math.Max(0.5f, ZoomScroller.ZoomFactor - 0.35f));

    private void OnZoomReset(object sender, RoutedEventArgs e) =>
        ZoomScroller.ChangeView(null, null, 1.0f);

    private async void OnSaveAs(object sender, RoutedEventArgs e)
    {
        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
            SuggestedFileName = $"olaz-photo-{DateTime.Now:yyyyMMdd-HHmmss}"
        };
        picker.FileTypeChoices.Add("Ảnh JPEG", [".jpg"]);
        picker.FileTypeChoices.Add("Ảnh PNG", [".png"]);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        if (file is null) return;

        try
        {
            byte[]? bytes = null;
            if (_resolvedFilePath is not null && File.Exists(_resolvedFilePath))
                bytes = await File.ReadAllBytesAsync(_resolvedFilePath);
            else if (Path.IsPathRooted(_source) && File.Exists(_source))
                bytes = await File.ReadAllBytesAsync(_source);
            else if (Uri.TryCreate(_source, UriKind.Absolute, out var uri) && _engine.MediaLoader is not null)
                bytes = await _engine.MediaLoader.GetBytesAsync(uri);

            if (bytes is not null)
            {
                await File.WriteAllBytesAsync(file.Path, bytes);
                _engine.ShowToast($"Đã lưu ảnh vào {file.Name}");
            }
        }
        catch (Exception ex)
        {
            _engine.ShowToast($"Không lưu được ảnh: {ex.Message}");
        }
    }
}
