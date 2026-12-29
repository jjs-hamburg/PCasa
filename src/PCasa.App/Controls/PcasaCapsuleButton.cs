using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace PCasa.App.Controls;

// A reusable chrome; visual effects belong to a sibling, never the content.
public sealed class PcasaCapsuleButton : Button
{
    public static readonly DependencyProperty IsSelectedProperty=DependencyProperty.Register(nameof(IsSelected),typeof(bool),typeof(PcasaCapsuleButton),new PropertyMetadata(false));
    public bool IsSelected {get=>(bool)GetValue(IsSelectedProperty);set=>SetValue(IsSelectedProperty,value);}
    public static readonly DependencyProperty RadiusProperty=DependencyProperty.Register(nameof(Radius),typeof(CornerRadius),typeof(PcasaCapsuleButton),new PropertyMetadata(new CornerRadius(14)));
    public CornerRadius Radius {get=>(CornerRadius)GetValue(RadiusProperty);set=>SetValue(RadiusProperty,value);}
    public static readonly DependencyProperty DepthProperty=DependencyProperty.Register(nameof(Depth),typeof(Thickness),typeof(PcasaCapsuleButton),new PropertyMetadata(new Thickness(0,0,0,2)));
    public Thickness Depth {get=>(Thickness)GetValue(DepthProperty);set=>SetValue(DepthProperty,value);}
    public static readonly DependencyProperty ChromeShadowProperty=DependencyProperty.Register(nameof(ChromeShadow),typeof(Effect),typeof(PcasaCapsuleButton));
    public Effect? ChromeShadow {get=>(Effect?)GetValue(ChromeShadowProperty);set=>SetValue(ChromeShadowProperty,value);}
    public static readonly DependencyProperty SelectedEdgeProperty=DependencyProperty.Register(nameof(SelectedEdge),typeof(Brush),typeof(PcasaCapsuleButton));
    public Brush? SelectedEdge {get=>(Brush?)GetValue(SelectedEdgeProperty);set=>SetValue(SelectedEdgeProperty,value);}
}
