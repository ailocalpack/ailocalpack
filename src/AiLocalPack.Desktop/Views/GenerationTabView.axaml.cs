using AiLocalPack.Desktop.ViewModels.GamePage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace AiLocalPack.Desktop.Views;

public sealed partial class GenerationTabView : UserControl
{
    public GenerationTabView() => InitializeComponent();

    /// <summary>A tap anywhere on an agent card chooses it, not only on its radio button (its own buttons keep their action).</summary>
    private void OnAgentCardTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: GenerationAgentChoice card } && (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is null)
        {
            card.SelectCommand.Execute(null);
        }
    }

    private void OnLanguagePicked(object? sender, RoutedEventArgs e) => PopoverRow.Pick(sender, e, GenLanguageButton);

    /// <summary>A quality's row or its Compare link.</summary>
    private void OnQualityPicked(object? sender, RoutedEventArgs e) => PopoverRow.Pick(sender, e, GenQualityButton);

    private void OnReaderPicked(object? sender, RoutedEventArgs e) => PopoverRow.Pick(sender, e, GenReaderButton);
}
