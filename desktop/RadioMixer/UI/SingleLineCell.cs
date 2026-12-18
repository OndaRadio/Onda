namespace RadioMixer.UI;

// A single-line title or hyperlink that already fits does not need to be
// formatted again just because its grid column gained or lost a few pixels.
public sealed class SingleLineCell : Decorator
{
    private Size _constraint;
    protected override Size MeasureOverride(Size available)
    {
        if (Child is not { } child) return default;
        // A constrained line may have an ellipsis. Re-measure it as space
        // returns, and always honor changes to content, typeface or DPI.
        var width = child.DesiredSize.Width;
        if (!child.IsMeasureValid || _constraint.Height != available.Height ||
            width + 1 >= _constraint.Width || width + 1 >= available.Width)
        {
            child.Measure(available);
            _constraint = available;
        }
        return child.DesiredSize;
    }

    protected override Size ArrangeOverride(Size size)
    {
        if (Child is { } child)
            child.Arrange(new Rect(0, 0, Math.Min(child.DesiredSize.Width, size.Width), size.Height));
        return size;
    }
}
