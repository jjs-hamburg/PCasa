using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Avalonia.Media;
using Avalonia.Controls.Shapes;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace PCasa.AvaloniaPrototype;

// Deliberately limited to the static chrome of the existing PCasa main window.
// This is a visual-test adapter, not a WPF compatibility framework. Source
// bindings/events/templates are not executed; interactions are attached by the host.
internal sealed class SourceUi
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private readonly XElement _window = Read("PCasa.WindowsMain.xaml");
    private readonly XElement _theme = Read("PCasa.WindowsTheme.xaml");
    private readonly Dictionary<string,Control> _controls = new();
    private readonly Dictionary<string,List<Control>> _actions = new();
    private readonly Dictionary<string,XElement> _resources;
    public SourceUi()
    {
        _resources = _theme.Descendants().Concat(_window.Descendants())
            .Where(e=>e.Attribute(X+"Key") is not null)
            .GroupBy(e=>(string)e.Attribute(X+"Key")!).ToDictionary(g=>g.Key,g=>g.Last());
    }
    private static XElement Read(string name)
    {
        using var stream=typeof(SourceUi).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException("Missing original layout: "+name);
        return XDocument.Load(stream).Root!;
    }
    public XElement Node(string name) => _window.Descendants().Single(e=> (string?)e.Attribute(X+"Name")==name);
    public T Get<T>(string name) where T:Control => (T)_controls[name];
    public T? TryGet<T>(string name) where T:Control => _controls.GetValueOrDefault(name) as T;
    public IEnumerable<(string Action,Control Control)> Actions => _actions.SelectMany(p=>p.Value.Select(c=>(p.Key,c)));
    public IEnumerable<Control> ActionControls(string name) => _actions.TryGetValue(name,out var list)?list:[];
    public void On(string action, Action invoke)
    {
        foreach(var c in ActionControls(action))
        {
            if(c is Button b) b.Click+=(_,_)=>invoke();
            else if(c is MenuItem m) m.Click+=(_,_)=>invoke();
        }
    }
    public Control Create(string name) => Build(Node(name));
    private static string? Attr(XElement e,string name)=> (string?)e.Attribute(name);
    private static string? Resource(string? s)=> s is null?null:Regex.Match(s,@"^\{(?:Static|Dynamic)Resource ([^}]+)\}$") is {Success:true} m?m.Groups[1].Value:null;
    private static string Label(string? s)
    {
        if(s is null)return "";
        var m=Regex.Match(s,@"GermanText='([^']*)'"); if(m.Success)return m.Groups[1].Value;
        m=Regex.Match(s,@"Key='([^']*)'"); if(m.Success)return m.Groups[1].Value;
        return s.StartsWith('{')?"":s;
    }
    private static bool Num(string? s,out double d)=>double.TryParse(s,NumberStyles.Float,CultureInfo.InvariantCulture,out d);
    private static double D(string? s,double fallback=0)=>Num(s,out var v)?v:fallback;
    private static bool Bool(string? s,bool fallback=false)=>bool.TryParse(s,out var b)?b:fallback;
    private static Thickness Thick(string s)
    {
        var v=s.Split(',').Select(x=>D(x)).ToArray();
        return v.Length switch {1=>new Thickness(v[0]),2=>new Thickness(v[0],v[1]),4=>new Thickness(v[0],v[1],v[2],v[3]),_=>new Thickness(0)};
    }
    private static CornerRadius Corner(string s)
    {
        var v=s.Split(',').Select(x=>D(x)).ToArray();
        return v.Length==4?new CornerRadius(v[0],v[1],v[2],v[3]):new CornerRadius(v[0]);
    }
    private static GridLength Length(string? s)
    {
        if(s=="Auto")return GridLength.Auto;
        if(s?.EndsWith('*')==true)return new GridLength(D(s[..^1],1),GridUnitType.Star);
        return new GridLength(D(s,1));
    }
    private static IEnumerable<XElement> VisualChildren(XElement e)=>e.Elements().Where(c=>!c.Name.LocalName.Contains('.'));
    private static XElement? Property(XElement e,string name)=>e.Elements().FirstOrDefault(c=>c.Name.LocalName.EndsWith("."+name,StringComparison.Ordinal));
    private IBrush? Brush(string? s)
    {
        if(string.IsNullOrEmpty(s))return null;
        if(Resource(s) is {} key)
        {
            if(Application.Current!.Resources.TryGetResource(key,null,out var value)&&value is IBrush brush)return brush;
            if(_resources.TryGetValue(key,out var definition))return BrushElement(definition);
            return null;
        }
        if(s.StartsWith("{Binding Foreground",StringComparison.Ordinal)||s=="{TemplateBinding Foreground}")return Ui.B("Text");
        if(s.StartsWith('{'))return null;
        return new SolidColorBrush(Color.Parse(s));
    }
    private IBrush? BrushElement(XElement e)
    {
        if(e.Name.LocalName=="SolidColorBrush")return new SolidColorBrush(Color.Parse(Attr(e,"Color")!),D(Attr(e,"Opacity"),1));
        if(e.Name.LocalName=="LinearGradientBrush")
        {
            var b=new LinearGradientBrush { Opacity=D(Attr(e,"Opacity"),1) };
            RelativePoint PointValue(string? s,RelativePoint fallback)
            {
                var p=s?.Split(',');return p?.Length==2?new RelativePoint(D(p[0]),D(p[1]),RelativeUnit.Relative):fallback;
            }
            b.StartPoint=PointValue(Attr(e,"StartPoint"),new RelativePoint(0,0,RelativeUnit.Relative));
            b.EndPoint=PointValue(Attr(e,"EndPoint"),new RelativePoint(0,1,RelativeUnit.Relative));
            foreach(var stop in e.Descendants().Where(n=>n.Name.LocalName=="GradientStop"))
                b.GradientStops.Add(new GradientStop(Color.Parse(Attr(stop,"Color")!),D(Attr(stop,"Offset"))));
            return b;
        }
        return null;
    }
    private Dictionary<string,string> Values(XElement e)
    {
        var result=new Dictionary<string,string>();
        void Style(string? key)
        {
            if(key is null||!_resources.TryGetValue(key,out var style))return;
            Style(Resource(Attr(style,"BasedOn")));
            foreach(var s in style.Elements().Where(c=>c.Name.LocalName=="Setter"))
                if(Attr(s,"Property") is {} p&&Attr(s,"Value") is {} v)result[p]=v;
        }
        // Default WPF buttons inherit the application status-button style.
        if(e.Name.LocalName=="Button" && Attr(e,"Style") is null)Style("PcasaStatusButtonStyle");
        Style(Resource(Attr(e,"Style")));
        foreach(var a in e.Attributes().Where(a=>!a.IsNamespaceDeclaration))result[a.Name.LocalName]=a.Value;
        return result;
    }
    public Control Build(XElement e)
    {
        var v=Values(e); string? A(string key)=>v.GetValueOrDefault(key);
        var tag=e.Name.LocalName;
        Control c=tag switch {
            "Grid"=>new Grid(), "StackPanel"=>new StackPanel(), "DockPanel"=>new DockPanel(), "WrapPanel"=>new WrapPanel(),
            "Canvas"=>new Canvas(), "Border"=>new Border(), "Viewbox"=>new Viewbox(), "ScrollViewer"=>new ScrollViewer(),
            "Button"=>new Button(), "ToggleButton"=>new ToggleButton(), "RadioButton"=>new RadioButton(), "CheckBox"=>new CheckBox(),
            "TextBlock" or "Run" or "Hyperlink"=>new TextBlock(), "TextBox"=>new TextBox(), "PasswordBox"=>new TextBox{PasswordChar='●'},
            "Menu"=>new Menu(), "MenuItem"=>new MenuItem(), "Separator"=>new Separator(), "Slider"=>new Slider(),
            "TabControl"=>new TabControl(), "TabItem"=>new TabItem(), "TreeView"=>new TreeView(), "ListBox"=>new ListBox(),
            "ComboBox"=>new ComboBox(), "ComboBoxItem"=>new ComboBoxItem(), "ProgressBar"=>new ProgressBar(),
            "Path"=>new ShapePath(), "Rectangle"=>new Rectangle(), "Ellipse"=>new Ellipse(), "Polygon"=>new Polygon(), "Line"=>new Line(),
            "Image"=>new Image(), "ContentControl"=>new ContentControl(), "GridSplitter"=>new GridSplitter(),
            // These are runtime WPF surfaces or closed popups, not static chrome.
            _=>new Border()
        };
        if((string?)e.Attribute(X+"Name") is {} name)_controls[name]=c;
        foreach(var ev in new[]{"Click","MouseLeftButtonUp"})
            if(Attr(e,ev) is {} action)
            { if(!_actions.TryGetValue(action,out var list))_actions[action]=list=[];list.Add(c); }
        if(A("Visibility") is "Collapsed" or "Hidden")c.IsVisible=false;
        if(A("IsEnabled") is {} enabled)c.IsEnabled=Bool(enabled,true);
        if(A("IsHitTestVisible") is {} hit)c.IsHitTestVisible=Bool(hit,true);
        if(A("ClipToBounds") is {} clip)c.ClipToBounds=Bool(clip);
        if(Num(A("Width"),out var width))c.Width=width;
        if(Num(A("Height"),out var height))c.Height=height;
        if(Num(A("MinWidth"),out var minw))c.MinWidth=minw;
        if(Num(A("MinHeight"),out var minh))c.MinHeight=minh;
        if(Num(A("MaxWidth"),out var maxw))c.MaxWidth=maxw;
        if(Num(A("MaxHeight"),out var maxh))c.MaxHeight=maxh;
        if(A("Margin") is {} margin)c.Margin=Thick(margin);
        if(Num(A("Opacity"),out var opacity))c.Opacity=opacity;
        if(Enum.TryParse<HorizontalAlignment>(A("HorizontalAlignment"),out var ha))c.HorizontalAlignment=ha;
        if(Enum.TryParse<VerticalAlignment>(A("VerticalAlignment"),out var va))c.VerticalAlignment=va;
        if(A("ToolTip") is {} tip&&Label(tip).Length>0)ToolTip.SetTip(c,Label(tip));
        if(A("Tag") is {} tagValue)c.Tag=tagValue;
        Grid.SetRow(c,(int)D(A("Grid.Row"))); Grid.SetColumn(c,(int)D(A("Grid.Column")));
        Grid.SetRowSpan(c,Math.Max(1,(int)D(A("Grid.RowSpan"),1))); Grid.SetColumnSpan(c,Math.Max(1,(int)D(A("Grid.ColumnSpan"),1)));
        if(Enum.TryParse<Dock>(A("DockPanel.Dock"),out var dock))DockPanel.SetDock(c,dock);
        if(Num(A("Canvas.Left"),out var left))Canvas.SetLeft(c,left);
        if(Num(A("Canvas.Top"),out var top))Canvas.SetTop(c,top);
        if(Num(A("Canvas.Right"),out var right))Canvas.SetRight(c,right);
        if(Num(A("Canvas.Bottom"),out var bottom))Canvas.SetBottom(c,bottom);
        var bg=Brush(A("Background"))??(Property(e,"Background")?.Elements().FirstOrDefault() is {} bge?BrushElement(bge):null);
        var fg=Brush(A("Foreground")); var border=Brush(A("BorderBrush"));
        if(c is Panel panel && bg is not null)panel.Background=bg;
        if(c is TemplatedControl templated)
        {
            if(bg is not null)templated.Background=bg;if(fg is not null)templated.Foreground=fg;if(border is not null)templated.BorderBrush=border;
            if(A("BorderThickness") is {} bt)templated.BorderThickness=Thick(bt);
            if(A("Padding") is {} pad)templated.Padding=Thick(pad);
            if(Num(A("FontSize"),out var fs))templated.FontSize=fs;
            if(Enum.TryParse<FontWeight>(A("FontWeight"),out var fw))templated.FontWeight=fw;
        }
        if(c is Border box)
        {
            box.Background=bg;box.BorderBrush=border;
            if(A("BorderThickness") is {} bt)box.BorderThickness=Thick(bt);
            if(A("Padding") is {} pad)box.Padding=Thick(pad);
            if(A("CornerRadius") is {} radius)box.CornerRadius=Corner(radius);
        }
        if(c is Grid grid)
        {
            foreach(var row in Property(e,"RowDefinitions")?.Elements()??[])
            {var rd=new RowDefinition{Height=Length(Attr(row,"Height")??"*")};if(Num(Attr(row,"MinHeight"),out var min))rd.MinHeight=min;grid.RowDefinitions.Add(rd);}
            foreach(var col in Property(e,"ColumnDefinitions")?.Elements()??[])
            {var cd=new ColumnDefinition{Width=Length(Attr(col,"Width")??"*")};if(Num(Attr(col,"MinWidth"),out var min))cd.MinWidth=min;grid.ColumnDefinitions.Add(cd);}
        }
        if(c is StackPanel sp)sp.Orientation=A("Orientation")=="Horizontal"?Orientation.Horizontal:Orientation.Vertical;
        if(c is WrapPanel wp)wp.Orientation=A("Orientation")=="Vertical"?Orientation.Vertical:Orientation.Horizontal;
        if(c is DockPanel dp)dp.LastChildFill=Bool(A("LastChildFill"),true);
        if(c is ScrollViewer scroll)
        {
            if(Enum.TryParse<ScrollBarVisibility>(A("HorizontalScrollBarVisibility"),out var h))scroll.HorizontalScrollBarVisibility=h;
            if(Enum.TryParse<ScrollBarVisibility>(A("VerticalScrollBarVisibility"),out var vert))scroll.VerticalScrollBarVisibility=vert;
        }
        if(c is TextBlock text)
        {
            text.Text=Label(A("Text"));
            if(text.Text.Length==0)text.Text=string.Concat(e.Descendants().Where(n=>n.Name.LocalName=="Run").Select(n=>Label(Attr(n,"Text"))));
            if(fg is not null)text.Foreground=fg;
            if(Num(A("FontSize"),out var fs))text.FontSize=fs;
            if(Enum.TryParse<FontWeight>(A("FontWeight"),out var fw))text.FontWeight=fw;
            if(Enum.TryParse<TextAlignment>(A("TextAlignment"),out var ta))text.TextAlignment=ta;
            if(Enum.TryParse<TextWrapping>(A("TextWrapping"),out var tw))text.TextWrapping=tw;
            if(A("TextTrimming")=="CharacterEllipsis")text.TextTrimming=TextTrimming.CharacterEllipsis;
            return c;
        }
        if(c is TextBox tb)tb.Text=Label(A("Text"));
        if(c is RangeBase range)
        {
            range.Minimum=D(A("Minimum"));range.Maximum=D(A("Maximum"),100);range.Value=D(A("Value"));
            if(Num(A("SmallChange"),out var small))range.SmallChange=small;
            if(Num(A("LargeChange"),out var large))range.LargeChange=large;
        }
        if(c is Slider slider)
        {
            slider.Classes.Add("compact");slider.Height=26;
            // Unlike WPF, Avalonia 11 has no IsMoveToPointEnabled property.
            // Track clicks set the value directly; native thumb drag remains intact.
            slider.AddHandler(InputElement.PointerPressedEvent,(_,e)=>
            {
                if(!e.GetCurrentPoint(slider).Properties.IsLeftButtonPressed||e.Source is Visual v&&(v is Thumb||v.GetVisualAncestors().OfType<Thumb>().Any()))return;
                var point=e.GetPosition(slider);var fraction=Math.Clamp((point.X-10)/Math.Max(1,slider.Bounds.Width-20),0,1);
                slider.Value=slider.Minimum+fraction*(slider.Maximum-slider.Minimum);
            },RoutingStrategies.Tunnel);
        }
        if(c is TreeView tree){tree.Classes.Add("compact");ScrollViewer.SetHorizontalScrollBarVisibility(tree,ScrollBarVisibility.Disabled);}
        if(c is ToggleButton toggle)toggle.IsChecked=Bool(A("IsChecked"));
        if(c is RadioButton radio)radio.GroupName=A("GroupName");
        if(c is Button)
        {
            c.Classes.Add("chrome");
            if(A("Style")?.Contains("WorkspaceCaptionButton")==true)c.Classes.Add("caption");
            if(A("Style")?.Contains("PcasaFolderIconButtonStyle")==true)c.Classes.Add("folder-icon");
            if(A("Style")?.Contains("PcasaSearchChoiceStyle")==true||A("Style")?.Contains("PcasaNavigationTabStyle")==true||A("Style")?.Contains("PcasaSearchInvertStyle")==true)c.Classes.Add("choice");
        }
        if(c is Shape shape)
        {
            shape.Fill=Brush(A("Fill"));shape.Stroke=Brush(A("Stroke"));shape.StrokeThickness=D(A("StrokeThickness"),1);
            if(Enum.TryParse<Stretch>(A("Stretch"),out var st))shape.Stretch=st;
            if(Enum.TryParse<PenLineJoin>(A("StrokeLineJoin"),out var join))shape.StrokeJoin=join;
            if(Enum.TryParse<PenLineCap>(A("StrokeStartLineCap"),out var cap))shape.StrokeLineCap=cap;
            if(shape is ShapePath p)
            {var data=A("Data");if(Resource(data) is {} key&&_resources.TryGetValue(key,out var g))data=g.Value;if(data is not null&&!data.StartsWith('{'))p.Data=Geometry.Parse(data);}
            if(shape is Rectangle rect){rect.RadiusX=D(A("RadiusX"));rect.RadiusY=D(A("RadiusY"));}
            if(shape is Line line){line.StartPoint=new Point(D(A("X1")),D(A("Y1")));line.EndPoint=new Point(D(A("X2")),D(A("Y2")));}
            if(shape is Polygon polygon&&A("Points") is {} points)
                polygon.Points=points.Split(' ',StringSplitOptions.RemoveEmptyEntries).Select(p=>{var xy=p.Split(',');return new Point(D(xy[0]),D(xy[1]));}).ToList();
            return c;
        }
        if(c is Viewbox vb&&Enum.TryParse<Stretch>(A("Stretch"),out var stretch))vb.Stretch=stretch;
        if(c is Viewbox vbox&&Enum.TryParse<StretchDirection>(A("StretchDirection"),out var sd))vbox.StretchDirection=sd;
        if(c is ContentControl content)
        {
            if(Enum.TryParse<HorizontalAlignment>(A("HorizontalContentAlignment"),out var hca))content.HorizontalContentAlignment=hca;
            if(Enum.TryParse<VerticalAlignment>(A("VerticalContentAlignment"),out var vca))content.VerticalContentAlignment=vca;
            if(c is Button){content.HorizontalContentAlignment=HorizontalAlignment.Center;content.VerticalContentAlignment=VerticalAlignment.Center;}
            if(c is ContentControl && c is not Button && Resource(A("Template")) is not null)
            {content.HorizontalContentAlignment=HorizontalAlignment.Stretch;content.VerticalContentAlignment=VerticalAlignment.Stretch;}
        }
        if(c is HeaderedContentControl hc)hc.Header=Label(A("Header"));
        if(c is MenuItem mi)mi.Header=Label(A("Header"));
        var children=VisualChildren(e).Where(n=>n.Name.LocalName!="Popup").ToArray();
        if(c is Viewbox view && children.Length>0)view.Child=Build(children[0]);
        else if(c is Panel target)
        {
            foreach(var child in children)
            {
                var visual=Build(child);
                // WPF Canvas coordinates are absolute; Avalonia shapes with no
                // explicit extent must retain that coordinate space as well.
                if(target is Canvas canvas && visual is ShapePath path && double.IsNaN(path.Width) && double.IsNaN(path.Height)
                    && double.IsFinite(canvas.Width)&&double.IsFinite(canvas.Height))
                {path.Width=canvas.Width;path.Height=canvas.Height;path.Stretch=Stretch.None;}
                target.Children.Add(visual);
            }
        }
        else if(c is ItemsControl items){foreach(var child in children)items.Items.Add(Build(child));}
        else if(c is Decorator decorator && children.Length>0)decorator.Child=Build(children[0]);
        else if(c is ContentControl cc)
        {
            if(children.Length>0)cc.Content=Build(children[0]);
            else if(Property(e,"Content")?.Elements().FirstOrDefault() is {} ce)cc.Content=Build(ce);
            else if(Resource(A("Template")) is {} tk&&_resources.TryGetValue(tk,out var tpl)&&VisualChildren(tpl).FirstOrDefault() is {} root)cc.Content=Build(root);
            else if(A("Style")?.Contains("PcasaSearchClearButtonStyle")==true)cc.Content=Build(VisualChildren(_resources["PcasaDeleteGlyphTemplate"]).First());
            else cc.Content=Label(A("Content"));
        }
        if(Property(e,"ContextMenu")?.Elements().FirstOrDefault() is {} menu)
        {var context=new ContextMenu();foreach(var child in VisualChildren(menu))context.Items.Add(Build(child));c.ContextMenu=context;}
        if(c is TabControl tabs&&tabs.Items.Count>0)tabs.SelectedIndex=(int)D(A("SelectedIndex"));
        return c;
    }
}
