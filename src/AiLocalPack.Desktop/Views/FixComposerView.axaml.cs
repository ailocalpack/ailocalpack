using AiLocalPack.Desktop.ViewModels.GamePage;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace AiLocalPack.Desktop.Views;

public sealed partial class FixComposerView : UserControl
{
    private bool _pastingText;

    public FixComposerView()
    {
        InitializeComponent();
        FixRequest.AddHandler(TextBox.PastingFromClipboardEvent, OnPasting);

        // Before the text box, which would take Enter as a new line.
        FixRequest.AddHandler(KeyDownEvent, OnRequestKeyDown, RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// Enter sends the request, as <c>Send</c> does (nothing while it is empty); Shift+Enter is left to the text box: a new
    /// line. Enter that confirms an input method's text comes as another key, so it doesn't send.
    /// </summary>
    private void OnRequestKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None || DataContext is not FixViewModel fix)
        {
            return;
        }

        e.Handled = true;
        if (fix.SendCommand.CanExecute(null))
        {
            fix.SendCommand.Execute(null);
        }
    }

    /// <summary>
    /// A paste into the request: an image on the clipboard is attached as a screenshot (<see cref="FixViewModel.PasteImageAsync"/>);
    /// anything else is pasted as text, by pasting again past this handler (the event comes before the text box reads the clipboard).
    /// </summary>
    private async void OnPasting(object? sender, RoutedEventArgs e)
    {
        if (_pastingText || DataContext is not FixViewModel fix)
        {
            return;
        }

        e.Handled = true;
        if (await fix.PasteImageAsync())
        {
            return;
        }

        _pastingText = true;
        try
        {
            FixRequest.Paste();
        }
        finally
        {
            _pastingText = false;
        }
    }
}
