using AiLocalPack.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AiLocalPack.Desktop.Tests.Styles;

/// <summary>A child that fills an outlined rounded border is cut along the outline's inner edge, not drawn over its corners.</summary>
public sealed class RoundedContentTests
{
    [Theory]
    [InlineData("dialog", 15)]
    [InlineData("card", 13)]
    [InlineData("mdTable", 7)]
    public async Task Outlined_border_cuts_its_child_inside_the_outline(string style, double radius)
    {
        await HeadlessUi.RunAsync(() =>
        {
            // Arrange
            var child = new Border();
            var border = new Border { Classes = { style }, Width = 200, Height = 100, Child = child };
            var window = new Window { Content = border, Width = 400, Height = 200 };

            // Act
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // Assert
            ShouldBeCut(child, new Rect(0, 0, 198, 98), radius);
            window.Close();
        });
    }

    [Fact]
    public async Task Screenshot_thumbnail_is_cut_inside_its_outline()
    {
        await HeadlessUi.RunAsync(() =>
        {
            // Arrange
            var button = new Button { Classes = { "fixShot" }, Content = new Border { Width = 120, Height = 80 } };
            var window = new Window { Content = button, Width = 400, Height = 200 };

            // Act
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // Assert
            var frame = button.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Frame");
            ShouldBeCut(frame.Child!, new Rect(0, 0, 120, 80), 7);
            window.Close();
        });
    }

    [Fact]
    public async Task Cut_follows_a_new_size_and_the_childs_margin()
    {
        await HeadlessUi.RunAsync(() =>
        {
            // Arrange
            var child = new Border { Margin = new Thickness(10, 0, 0, 0) };
            var border = new Border { Classes = { "dialog" }, Width = 200, Height = 100, Child = child };
            var window = new Window { Content = border, Width = 400, Height = 200 };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // Act
            border.Width = 300;
            Dispatcher.UIThread.RunJobs();

            // Assert
            ShouldBeCut(child, new Rect(-10, 0, 298, 98), 15);
            window.Close();
        });
    }

    private static void ShouldBeCut(Control child, Rect rect, double radius)
    {
        var clip = child.Clip.Should().BeOfType<RectangleGeometry>().Subject;
        clip.Rect.Should().Be(rect);
        clip.RadiusX.Should().Be(radius);
        clip.RadiusY.Should().Be(radius);
    }
}
