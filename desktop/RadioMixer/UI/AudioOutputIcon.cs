using System.Windows;
using System.Windows.Media;
using ShapePath=System.Windows.Shapes.Path;

namespace RadioMixer.UI;

internal static class AudioOutputIcon
{
    // The monitor stays open behind the speaker so the two silhouettes read at 18 DIP.
    private const string Outline =
        "M6.5 3.5H2.25Q1 3.5 1 4.75V11.25Q1 12.5 2.25 12.5H6.5 " +
        "M4.75 12.5V15.5 M2.75 15.5H6.75 " +
        "M10.25 1.75H15.75Q17 1.75 17 3V15Q17 16.25 15.75 16.25H10.25Q9 16.25 9 15V3Q9 1.75 10.25 1.75Z " +
        "M13 5.25A.35 .35 0 1 1 13 5.95A.35 .35 0 1 1 13 5.25Z " +
        "M13 9A1.85 1.85 0 1 1 13 12.7A1.85 1.85 0 1 1 13 9Z";

    internal static ShapePath Create(bool selected)=>new()
    {
        Data=Kit.GeometryOf(Outline), Width=18, Height=18,
        Stroke=Kit.BrushFor(selected?"Signal":"Text"), StrokeThickness=1.4,
        StrokeStartLineCap=PenLineCap.Round, StrokeEndLineCap=PenLineCap.Round,
        StrokeLineJoin=PenLineJoin.Round, FlowDirection=FlowDirection.LeftToRight,
        IsHitTestVisible=false
    };
}
