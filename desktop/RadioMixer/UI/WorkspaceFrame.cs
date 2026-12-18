namespace RadioMixer.UI;

// Apply the new pane widths before WPF measures the playlist and its text.
// Deferring to SizeChanged would lay out the entire tree twice during a drag.
public sealed class WorkspaceFrame : Border
{
    internal event Action<Size>? Measuring;
    private (Size Size, Thickness Border) _measured;

    protected override Size MeasureOverride(Size constraint)
    {
        var next = (constraint, BorderThickness);
        if (next != _measured && double.IsFinite(constraint.Width) && double.IsFinite(constraint.Height))
        {
            _measured = next;
            Measuring?.Invoke(constraint);
        }
        return base.MeasureOverride(constraint);
    }
}
