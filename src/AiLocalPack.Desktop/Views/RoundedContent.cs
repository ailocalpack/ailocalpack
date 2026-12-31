using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace AiLocalPack.Desktop.Views;

/// <summary>
/// <c>RoundedContent.Clip</c> on an outlined <see cref="Border"/> with rounded corners cuts its child along the outline's
/// inner edge. <c>ClipToBounds</c> alone cuts along the outer edge, so a child that fills the border (a picture, a filled
/// footer) is drawn over the outline in the corners. For equal corners and an even outline.
/// </summary>
public static class RoundedContent
{
    public static readonly AttachedProperty<bool> ClipProperty =
        AvaloniaProperty.RegisterAttached<Border, bool>("Clip", typeof(RoundedContent));

    static RoundedContent()
    {
        ClipProperty.Changed.AddClassHandler<Border>((border, e) =>
        {
            border.PropertyChanged -= OnBorderChanged;
            Detach(border.Child);
            if (e.GetNewValue<bool>())
            {
                border.PropertyChanged += OnBorderChanged;
                Attach(border);
            }
        });
    }

    public static bool GetClip(Border border) => border.GetValue(ClipProperty);

    public static void SetClip(Border border, bool value) => border.SetValue(ClipProperty, value);

    private static void OnBorderChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        var border = (Border)sender!;
        if (e.Property == Decorator.ChildProperty)
        {
            Detach(e.GetOldValue<Control?>());
            Attach(border);
        }
        else if (e.Property == Visual.BoundsProperty || e.Property == Border.CornerRadiusProperty || e.Property == Border.BorderThicknessProperty)
        {
            Update(border);
        }
    }

    private static void OnChildChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        // The visual parent: in a control's template the logical one isn't the border.
        if (e.Property == Visual.BoundsProperty && ((Visual)sender!).GetVisualParent() is Border border)
        {
            Update(border);
        }
    }

    private static void Attach(Border border)
    {
        if (border.Child is { } child)
        {
            child.PropertyChanged += OnChildChanged;
            Update(border);
        }
    }

    private static void Detach(Control? child)
    {
        if (child is not null)
        {
            child.PropertyChanged -= OnChildChanged;
            child.ClearValue(Visual.ClipProperty);
        }
    }

    private static void Update(Border border)
    {
        if (border.Child is not { } child)
        {
            return;
        }

        // The clip is in the child's own coordinates; its margin and the padding move it inside the border.
        var inner = new Rect(border.Bounds.Size).Deflate(border.BorderThickness).Translate(-child.Bounds.Position);
        var radius = Math.Max(0, border.CornerRadius.TopLeft - border.BorderThickness.Left);
        child.Clip = new RectangleGeometry(inner, radius, radius);
    }
}
