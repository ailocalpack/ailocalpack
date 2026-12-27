using CommunityToolkit.Mvvm.Input;

namespace AiLocalPack.Desktop.Dialogs;

/// <summary>A picture to look at: its name and its file on this machine.</summary>
public sealed record ScreenshotRequest(string Name, string Path);

/// <summary>A screenshot full size (at most the window's), opened from its thumbnail. Esc and Close close it.</summary>
public sealed class ScreenshotDialogViewModel : DialogViewModel
{
    public ScreenshotDialogViewModel(ScreenshotRequest request, IDialogService dialogs)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(dialogs);
        Name = request.Name;
        Path = request.Path;
        CloseCommand = new RelayCommand(() => dialogs.Close(this));
    }

    public string Name { get; }

    public string Path { get; }

    public IRelayCommand CloseCommand { get; }
}
