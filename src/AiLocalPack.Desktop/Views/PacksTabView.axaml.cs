using Avalonia.Controls;
using Avalonia.Interactivity;

namespace AiLocalPack.Desktop.Views;

public sealed partial class PacksTabView : UserControl
{
    public PacksTabView() => InitializeComponent();

    private void OnLanguagePicked(object? sender, RoutedEventArgs e) => PopoverRow.Pick(sender, e, LanguageButton);
}
