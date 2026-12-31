using Avalonia.Controls;
using Avalonia.Interactivity;

namespace AiLocalPack.Desktop.Views;

/// <summary>A click on a row of a button's popover: the row's command, then the popover closes.</summary>
internal static class PopoverRow
{
    /// <summary>
    /// Runs the row's command before the popover closes: hiding it first detaches the row, its command binding goes
    /// with it, and the click would only close the popover.
    /// </summary>
    public static void Pick(object? sender, RoutedEventArgs e, Button opener)
    {
        if (sender is Button { Command: { } command } row && command.CanExecute(row.CommandParameter))
        {
            command.Execute(row.CommandParameter);
        }

        e.Handled = true;
        opener.Flyout?.Hide();
    }
}
