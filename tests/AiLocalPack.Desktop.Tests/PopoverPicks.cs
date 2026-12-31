using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AiLocalPack.Desktop.Tests;

/// <summary>Opens a button's popover and clicks a row in it, as the player does.</summary>
internal static class PopoverPicks
{
    public static void Pick(Button opener, string rowName)
    {
        var flyout = (Flyout)opener.Flyout!;
        flyout.ShowAt(opener);
        Dispatcher.UIThread.RunJobs();
        var row = ((Control)flyout.Content!).GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == rowName);
        ((IInvokeProvider)ControlAutomationPeer.CreatePeerForElement(row)).Invoke();
        Dispatcher.UIThread.RunJobs();
    }
}
