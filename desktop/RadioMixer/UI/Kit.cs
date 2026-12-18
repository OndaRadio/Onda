using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Shapes;
using WPath=System.Windows.Shapes.Path;
namespace RadioMixer.UI;

internal static class Kit
{
    internal static readonly Dictionary<string,int> Symbols=Load();
    private static Dictionary<string,int> Load()
    {
        using var stream=Application.GetResourceStream(new Uri("pack://application:,,,/ONDA;component/Assets/icons.json")).Stream;
        return JsonSerializer.Deserialize<Dictionary<string,int>>(stream)!;
    }
    private static readonly ConcurrentDictionary<string,SolidColorBrush> ColorCache=new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string,Geometry> GeometryCache=new(StringComparer.Ordinal);
    public static SolidColorBrush ColorOf(string value)=>ColorCache.GetOrAdd(value,static key=>{
        var brush=new SolidColorBrush((Color)ColorConverter.ConvertFromString(key));
        brush.Freeze();
        return brush;
    });
    public static Geometry GeometryOf(string svg)=>GeometryCache.GetOrAdd(svg,static path=>{
        var geo=Geometry.Parse(path);
        if(geo.CanFreeze)geo.Freeze();
        return geo;
    });
    public static Brush BrushFor(string key) => key.StartsWith('#')?ColorOf(key):(Brush)Application.Current.FindResource(key);
    public static FontFamily Font(string key)=>(FontFamily)Application.Current.FindResource(key);
    public static Style StyleOf(string key)=>(Style)Application.Current.FindResource(key);
    public static T Put<T>(this T child,Panel panel,int col=0,int row=0,int span=1) where T:UIElement
    {
        if(col!=0) Grid.SetColumn(child,col);
        if(row!=0) Grid.SetRow(child,row);
        if(span!=1) Grid.SetColumnSpan(child,span);
        panel.Children.Add(child); return child;
    }
    public static T Spaced<T>(this T c, double l=0,double t=0,double r=0,double b=0) where T:FrameworkElement
    {c.Margin=new Thickness(l,t,r,b);return c;}
    public static T SizeTo<T>(this T c,double w,double h) where T:FrameworkElement {c.Width=w;c.Height=h;return c;}
    public static T Tip<T>(this T c,string? tip) where T:FrameworkElement
    {
        if(!string.IsNullOrEmpty(tip)){c.ToolTip=tip;AutomationProperties.SetName(c,tip);}
        return c;
    }
    private static GridLength Length(string s) => s switch {
        "auto"=>GridLength.Auto, "*"=>new GridLength(1, GridUnitType.Star),
        _ when s.EndsWith('*')=>new GridLength(double.Parse(s[..^1],CultureInfo.InvariantCulture),GridUnitType.Star),
        _ => new GridLength(double.Parse(s,CultureInfo.InvariantCulture))
    };
    public static Grid GridOf(string cols="*",string rows="*")
    {
        var g=new Grid();foreach(var c in cols.Split(' ',StringSplitOptions.RemoveEmptyEntries)) g.ColumnDefinitions.Add(new ColumnDefinition{Width=Length(c)});
        foreach(var r in rows.Split(' ',StringSplitOptions.RemoveEmptyEntries)) g.RowDefinitions.Add(new RowDefinition{Height=Length(r)});
        return g;
    }
    public static StackPanel H(params UIElement[] items)
    {
        var sp=new StackPanel{Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        foreach(var item in items)sp.Children.Add(item);return sp;
    }
    public static StackPanel V(params UIElement[] items)
    {
        var sp=new StackPanel{Orientation=Orientation.Vertical};
        foreach(var item in items)sp.Children.Add(item);return sp;
    }
    public static TextBlock Text(string text,double size=14,string tone="Text",int weight=400) =>
        new() {Text=text,FontSize=size,FontWeight=FontWeight.FromOpenTypeWeight(weight),Foreground=BrushFor(tone),FontFamily=Font("Inter"),
            VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis};
    public static TextBlock Paragraph(string text,double size=13,string tone="Muted",int weight=400)
    {
        var t=Text(text,size,tone,weight); t.TextWrapping=TextWrapping.Wrap; t.LineHeight=size*1.52;
        t.TextTrimming=TextTrimming.None;return t;
    }
    public static TextBlock Icon(string name,double size=19,string? tone=null)
    {
        var el=new TextBlock{FontFamily=Font("Lucide"),FontWeight=FontWeights.Normal,FontStyle=FontStyles.Normal,FontSize=size,
            VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center,
            Text=char.ConvertFromUtf32(Symbols.TryGetValue(name,out var code)?code:Symbols["circle"])};
        TextOptions.SetTextFormattingMode(el,TextFormattingMode.Ideal);
        if(tone!=null)el.Foreground=BrushFor(tone);
        return el;
    }
    public static Viewbox Glyph(string svg,double width,double height,string tone="Text")
    {
        return new Viewbox {Width=width,Height=height,Stretch=Stretch.Uniform,FlowDirection=FlowDirection.LeftToRight,
            Child=new WPath{Data=GeometryOf(svg),Fill=BrushFor(tone)}};
    }
    internal const string PreviousPath="M0 0H2.8V16H0Z M15 0.6Q16 0 16 1.3L16 14.7Q16 16 15 15.4L4.6 8.8Q3.5 8 4.6 7.2Z";
    internal const string NextPath="M16 0H13.2V16H16Z M1 0.6Q0 0 0 1.3V14.7Q0 16 1 15.4L11.4 8.8Q12.5 8 11.4 7.2Z";
    internal const string PausePath="M1 0 H5 V16 H1 Z M11 0 H15 V16 H11 Z";
    internal const string PlayPath="M1 1 Q1 0 2 0.6 L14 7.5 Q15 8 14 8.6 L2 15.4 Q1 16 1 15Z";
    public static FrameworkElement PlayIcon(bool paused, double size=14,string tone="Text")=>
        paused ? Glyph(PausePath,size,size,tone) : Glyph(PlayPath,size,size,tone).Spaced(2);
    public static Button ButtonOf(object content,Action? click=null,string? tip=null,string? style=null)
    {
        var b=new Button{Content=content};
        if(style!=null)b.Style=StyleOf(style);
        if(click!=null)b.Click+=(_,_)=>click();
        return b.Tip(tip);
    }
    public static Button IconButton(string name,string tip,Action? click=null,double size=19,double box=36,string tone="Muted") =>
        ButtonOf(Icon(name,size,tone),click,tip,"Round").SizeTo(box,box);
    public static Button ActionButton(string caption,Action action,string? symbol=null,string tone="Input",double height=39)
    {
        string ink=tone is "Text" or "Signal"?"#111214":"Text";
        var text=Text(caption,13,ink,650);
        var b=ButtonOf(symbol==null?(object)text:H(Icon(symbol,17,ink).Spaced(0,0,9),text),action,style:"Round");
        b.Background=BrushFor(tone);b.Height=height;b.Padding=new Thickness(16,0,16,0);b.VerticalAlignment=VerticalAlignment.Center;AutomationProperties.SetName(b,caption);return b;
    }
    public static Border Line(double thickness=1,string tone="Line")=>new(){Height=thickness,Background=BrushFor(tone),VerticalAlignment=VerticalAlignment.Center};
    public static Border Card(UIElement? child,double radius=9,string tone="Panel",double pad=0) =>
        new(){Background=BrushFor(tone),Child=child,CornerRadius=new CornerRadius(radius),Padding=new Thickness(pad)};
    public static FrameworkElement Toggle(bool initial,Action<bool> changed,string label)
    {
        bool on=initial;
        var dot=Card(null,9,"Text").SizeTo(16,16);
        dot.Margin=new Thickness(3);
        var track=Card(dot,13).SizeTo(39,22);
        var b=ButtonOf(track,null,label,"Plain");
        void Paint()
        {
            track.Background=BrushFor(on?"Text":"#494949");
            dot.Background=BrushFor(on?"Base":"#EEEEEE");
            dot.HorizontalAlignment=on?HorizontalAlignment.Right:HorizontalAlignment.Left;
            AutomationProperties.SetItemStatus(b,on?Loc.T("On"):Loc.T("Off"));
        }
        b.Click+=(_,_)=>{on=!on;Paint();changed(on);};Paint();return b;
    }
    // Buttons and keyboard menus stay attached to their control. Right-clicks
    // use WPF's native pointer placement, including flipping at screen edges.
    internal readonly record struct MenuAnchor(FrameworkElement Target, bool AtPointer, double? MaxHeight=null)
    {
        public static implicit operator MenuAnchor(FrameworkElement target) => new(target,false);
    }
    internal static MenuAnchor AtCursor(FrameworkElement target) => new(target,true);
    public static void Menu(MenuAnchor anchor,params (string icon,string title,Action perform)[] options)
    {
        var popup=new ContextMenu
        {
            PlacementTarget=anchor.Target,
            Language=anchor.Target.Language,
            FlowDirection=Loc.Direction,
            Placement=anchor.AtPointer?PlacementMode.MousePoint:PlacementMode.Bottom,
            VerticalOffset=anchor.AtPointer?0:4,
            StaysOpen=false
        };
        if(anchor.MaxHeight is double maxHeight)popup.MaxHeight=maxHeight;
        foreach(var opt in options)
        {
            var item=new MenuItem{Header=opt.title,Icon=Icon(opt.icon,16,"Text")}; item.Click+=(_,_)=>opt.perform();popup.Items.Add(item);
        }
        if(Application.Current is App { IsTestHost:true, TestContextMenu:{} inspect })inspect(popup);
        else popup.IsOpen=true;
    }
    public static ScrollViewer Scroll(UIElement content)=>new(){Content=content,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,CanContentScroll=false};
    public static Viewbox Logo(double size, string tone="Signal")
    {
        var canvas=new Canvas{Width=24,Height=24};
        var antenna=new WPath{Data=GeometryOf("M8.46 17.54a5 5 0 0 1 0-7.08 M15.54 10.46a5 5 0 0 1 0 7.08 M5.64 20.36a9 9 0 0 1 0-12.72 M18.36 7.64a9 9 0 0 1 0 12.72 M9.5 5L9.5 8 M12 3L12 8 M14.5 5.5L14.5 8"),StrokeLineJoin=PenLineJoin.Round,
            StrokeStartLineCap=PenLineCap.Round,StrokeEndLineCap=PenLineCap.Round,StrokeThickness=2,Stroke=BrushFor(tone)};
        canvas.Children.Add(antenna);
        var dot=new Ellipse{Width=4.2,Height=4.2,Fill=BrushFor(tone)};Canvas.SetLeft(dot,9.9);Canvas.SetTop(dot,11.9);canvas.Children.Add(dot);
        return new Viewbox{Height=size,Width=size,Child=canvas,FlowDirection=FlowDirection.LeftToRight};
    }
    public static Viewbox Tidal(double size,string tone="Text")=>Glyph("M0 5 L5 0 10 5 5 10Z M10 5 L15 0 20 5 15 10Z M20 5 L25 0 30 5 25 10Z M10 15 L15 10 20 15 15 20Z",size,.68*size,tone);
    public static Viewbox Spotify(double size,string tone="#1DB954")
    {
        var canvas=new Canvas{Width=24,Height=24};
        canvas.Children.Add(new Ellipse{Width=24,Height=24,Fill=BrushFor(tone)});
        void Wave(string path,double width)=>canvas.Children.Add(new WPath
        {
            Data=GeometryOf(path),
            Stroke=BrushFor("#111214"),
            StrokeThickness=width,
            StrokeStartLineCap=PenLineCap.Round,
            StrokeEndLineCap=PenLineCap.Round
        });
        Wave("M5.6 9.6C9.6 8.4 15.1 8.6 18.6 10.6",2.0);
        Wave("M6.7 13.3C10.1 12.3 14.5 12.5 17.5 14.2",1.75);
        Wave("M7.7 16.7C10.5 15.9 14.1 16.1 16.5 17.5",1.5);
        return new Viewbox{Height=size,Width=size,Child=canvas,FlowDirection=FlowDirection.LeftToRight};
    }
    public static Viewbox Google(double size)
    {
        var canvas=new Canvas{Width=260,Height=262};
        void Part(string path,string color)=>canvas.Children.Add(new WPath{Data=GeometryOf(path),Fill=BrushFor(color)});
        Part("M255.878 133.451c0-10.734-.871-18.567-2.756-26.69H130.55v48.448h71.947c-1.45 12.04-9.283 30.172-26.69 42.356l-.244 1.622 38.755 30.023 2.685.268c24.659-22.774 38.875-56.282 38.875-96.027","#4285F4");
        Part("M130.55 261.1c35.248 0 64.839-11.605 86.453-31.622l-41.196-31.913c-11.024 7.688-25.82 13.055-45.257 13.055-34.523 0-63.824-22.773-74.269-54.25l-1.531.13-40.298 31.187-.527 1.465C35.393 231.798 79.49 261.1 130.55 261.1","#34A853");
        Part("M56.281 156.37c-2.756-8.123-4.351-16.827-4.351-25.82 0-8.994 1.595-17.697 4.206-25.82l-.073-1.73L15.26 71.312l-1.335.635C5.077 89.644 0 109.517 0 130.55s5.077 40.905 13.925 58.602l42.356-32.782","#FBBC05");
        Part("M130.55 50.479c24.514 0 41.05 10.589 50.479 19.438l36.844-35.974C195.245 12.91 165.798 0 130.55 0 79.49 0 35.393 29.301 13.925 71.947l42.211 32.783c10.59-31.477 39.891-54.251 74.414-54.251","#EB4335");
        return new Viewbox{Height=size,Width=size,Child=canvas,FlowDirection=FlowDirection.LeftToRight};
    }
}
