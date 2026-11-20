using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace TERMinator.Windows.Controls;

/// <summary>
/// Adorner that renders a semi-transparent snapshot of a UI element following the mouse during drag-drop.
/// </summary>
public class DragAdorner : Adorner
{
    private readonly VisualBrush _brush;
    private readonly Size _size;
    private Point _offset;

    public DragAdorner(UIElement adornedElement, UIElement draggedElement, Point startOffset)
        : base(adornedElement)
    {
        _size = new Size(draggedElement.RenderSize.Width, draggedElement.RenderSize.Height);
        _brush = new VisualBrush(draggedElement)
        {
            Opacity = 0.7,
            Stretch = Stretch.None
        };
        _offset = startOffset;
        IsHitTestVisible = false;
    }

    public void UpdatePosition(Point position)
    {
        _offset = position;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var rect = new Rect(
            _offset.X - _size.Width / 2,
            _offset.Y - _size.Height / 2,
            _size.Width,
            _size.Height);
        drawingContext.DrawRectangle(_brush, null, rect);
    }
}
