using AiLocalPack.Desktop.Dialogs;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace AiLocalPack.Desktop.Views;

public sealed partial class ScreenshotDialogView : UserControl
{
    private Bitmap? _bitmap;
    private bool _shown;

    public ScreenshotDialogView() => InitializeComponent();

    // The picture is read at its full size only while the dialog shows it, off the UI thread.
    protected override async void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _shown = true;
        Dispatcher.UIThread.Post(() => ScreenshotClose.Focus());
        if (DataContext is not ScreenshotDialogViewModel { Path: var path })
        {
            return;
        }

        var bitmap = await Task.Run(() => Load(path));
        if (!_shown)
        {
            bitmap?.Dispose();
            return;
        }

        _bitmap = bitmap;
        ScreenshotImage.Source = bitmap;
        ScreenshotFailed.IsVisible = bitmap is null;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _shown = false;
        ScreenshotImage.Source = null;
        _bitmap?.Dispose();
        _bitmap = null;
    }

    private static Bitmap? Load(string path)
    {
        try
        {
            return new Bitmap(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }
}
