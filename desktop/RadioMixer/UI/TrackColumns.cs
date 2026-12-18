namespace RadioMixer.UI;

// The header and the virtualized rows use the very same column widths. Each
// table responds to its own viewport (after panes, DPI and scrollbar), not to
// the size of the monitor.
public sealed class TrackColumns : Grid
{
    private bool _showDate;
    internal bool ShowDate
    {
        get=>_showDate;
        set
        {
            if(value==_showDate)return;
            _showDate=value;
            InvalidateMeasure();
        }
    }

    internal bool Stacked { get; private set; }
    internal bool Narrow { get; private set; }
    internal bool AlbumVisible { get; private set; }
    internal bool QualityVisible { get; private set; }
    internal event Action? DensityChanged;

    public TrackColumns()
    {
        ClipToBounds=true;
        for(int i=0;i<11;i++)ColumnDefinitions.Add(new ColumnDefinition());
        Fit(0);
    }

    // Choose columns before measuring the text. Waiting for SizeChanged would
    // first format every visible row at the previous density, then do it again.
    protected override Size MeasureOverride(Size constraint)
    {
        if(double.IsFinite(constraint.Width))Fit(constraint.Width);
        return base.MeasureOverride(constraint);
    }

    private void Fit(double width)
    {
        // A 1240px window with the library open can still show separate
        // artist credits. Stack credits before shrinking the title too far.
        bool stacked=width>0 && width<(_showDate ? 910 : 800);
        double fullWidth=_showDate ? 1030 : 900;
        bool narrow=width>0 && width<fullWidth;
        bool album=width<=0 || width>=(_showDate ? 736 : 618);
        bool quality=width<=0 || width>=(_showDate ? 585 : 470);
        // Give space back to the fixed fields gradually. Crossing the compact
        // header breakpoint should never make a title column jump backwards.
        double scale=narrow ? Math.Clamp((width-fullWidth+100)/100,0,1) : 1;
        GridLength Star(double value)=>new(value,GridUnitType.Star);
        GridLength Pixels(double value)=>new(value);
        GridLength FitPixels(double min,double max)=>Pixels(min+Math.Round((max-min)*scale));
        void Set(int i,GridLength size)
        {
            if(ColumnDefinitions[i].Width!=size)ColumnDefinitions[i].Width=size;
        }

        Set(0,FitPixels(44,48));                            // row number / play
        Set(1,FitPixels(50,54));                            // cover
        Set(2,Star(stacked?1.50:1.40));                     // title
        Set(3,stacked?Pixels(0):Star(1.02));                 // artist
        Set(4,album?Star(1):Pixels(0));                      // album
        Set(5,_showDate?FitPixels(112,152):Pixels(0));       // date added
        Set(6,quality?FitPixels(88,94):Pixels(0));           // quality
        Set(7,FitPixels(70,88));                            // duration
        Set(8,Pixels(32));Set(9,Pixels(32));Set(10,Pixels(36));

        if(Stacked==stacked && Narrow==narrow && AlbumVisible==album && QualityVisible==quality)return;
        Stacked=stacked;
        Narrow=narrow;
        AlbumVisible=album;
        QualityVisible=quality;
        DensityChanged?.Invoke();
    }
}
