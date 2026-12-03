using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using PCasa.App.Services;

namespace PCasa.App;

// One focal person, explicit family junctions, three fixed generation rows.
// Every edge is constructed from one FAM record, never inferred from names,
// partnership chronology, proximity of cards or a different family.
internal static class GedcomFamilyGraph
{
    private const double W=170,H=160,Gap=14,Pitch=W+Gap;
    private static double Span(int n)=>Math.Max(1,n)*Pitch;
    private static string Kind(GedcomDocument.Parentage kind)=>UiLanguage.T(PersonDateFormatting.ParentageLabel(kind));
    public static FrameworkElement Create(GedcomDocument.Person focus,IReadOnlyList<GedcomDocument.FamilyView> families,
        Func<GedcomDocument.Person,FrameworkElement> card)
    {
        var parentFamilies=families.Where(f=>f.ParentFamily).ToArray();
        var childFamilies=families.Where(f=>!f.ParentFamily&&f.Parents.Any(p=>p.Xref==focus.Xref)).ToArray();
        var leftWidth=parentFamilies.Sum(f=>Span(Math.Max(f.Parents.Count,f.Children.Count(c=>c.Xref!=focus.Xref)))+Gap);
        var rightWidth=childFamilies.Sum(f=>Span(Math.Max(f.Parents.Count(p=>p.Xref!=focus.Xref),f.Children.Count))+Gap);
        var xFocus=leftWidth+W/2+Gap;
        var width=leftWidth+Pitch+rightWidth+2*Gap;
        var top=36.0;
        var middle=top+H+Math.Max(1,parentFamilies.Length)*32+65;
        var bottom=middle+H+Math.Max(1,childFamilies.Length)*36+78;
        var canvas=new Canvas{Width=width,Height=childFamilies.Length==0?middle+H+Gap:bottom+H+Gap,HorizontalAlignment=HorizontalAlignment.Left};
        void Label(string text,double x,double y,double w,bool bold=false)
        {
            var label=new TextBlock{Text=text,Width=w,TextAlignment=TextAlignment.Center,TextWrapping=TextWrapping.Wrap,
                FontSize=11,FontWeight=bold?FontWeights.SemiBold:FontWeights.Normal};
            label.SetResourceReference(TextBlock.ForegroundProperty,"PcasaTextBrush");
            Canvas.SetLeft(label,x-w/2);Canvas.SetTop(label,y);Panel.SetZIndex(label,2);canvas.Children.Add(label);
        }
        void Edge(IEnumerable<Point> points,GedcomDocument.Parentage? kind=null)
        {
            var line=new Polyline{Points=new PointCollection(points),StrokeThickness=1.6,StrokeLineJoin=PenLineJoin.Round};
            line.SetResourceReference(Shape.StrokeProperty,"PcasaMutedTextBrush");
            if(kind is GedcomDocument.Parentage.Step or GedcomDocument.Parentage.Adopted or GedcomDocument.Parentage.Foster or GedcomDocument.Parentage.Other)
                line.StrokeDashArray=new DoubleCollection{4,3};
            canvas.Children.Add(line);
        }
        void Route(double x1,double y1,double x2,double y2,double lane,GedcomDocument.Parentage? kind=null)
            =>Edge(new[]{new Point(x1,y1),new Point(x1,lane),new Point(x2,lane),new Point(x2,y2)},kind);
        void Card(GedcomDocument.Person p,double x,double y)
        {
            var node=card(p);node.Width=W;node.Height=H;node.Margin=new Thickness(0);
            Canvas.SetLeft(node,x-W/2);Canvas.SetTop(node,y);Panel.SetZIndex(node,1);canvas.Children.Add(node);
        }
        double[] Centers(double start,double span,int n)
        {
            if(n==0)return Array.Empty<double>();
            var offset=start+(span-n*Pitch)/2;
            return Enumerable.Range(0,n).Select(i=>offset+Pitch*(i+.5)).ToArray();
        }
        void Junction(double x,double y)
        {
            var dot=new Ellipse{Width=6,Height=6};
            dot.SetResourceReference(Shape.FillProperty,"PcasaTextBrush");
            Canvas.SetLeft(dot,x-3);Canvas.SetTop(dot,y-3);Panel.SetZIndex(dot,2);canvas.Children.Add(dot);
        }
        Card(focus,xFocus,middle);
        Label(UiLanguage.T("Ausgewählte Person"),xFocus,middle-22,W,true);
        double start=Gap;
        for(int i=0;i<parentFamilies.Length;i++)
        {
            var f=parentFamilies[i];
            var siblings=f.ChildRelations.Where(c=>c.Child.Xref!=focus.Xref).ToArray();
            var span=Span(Math.Max(f.Parents.Count,siblings.Length));
            var cx=start+span/2;
            var parents=Centers(start,span,f.Parents.Count);
            var own=f.ChildRelations.First(c=>c.Child.Xref==focus.Xref).Kind;
            Label(UiLanguage.T("Eltern")+" · "+Kind(own),cx,4,span,true);
            for(int j=0;j<f.Parents.Count;j++)
            {
                Card(f.Parents[j],parents[j],top);
                Route(parents[j],top+H,cx,top+H+12,top+H+12);
            }
            if(f.Parents.Count==0)Label(UiLanguage.T("Eltern nicht angegeben"),cx,top+55,span);
            var lane=top+H+27+i*32;
            if(f.Parents.Count>0)
            {
                Route(cx,top+H+12,xFocus,middle,lane,own);
                Junction(cx,top+H+12);
            }
            var sx=Centers(start,span,siblings.Length);
            for(int j=0;j<siblings.Length;j++)
            {
                Card(siblings[j].Child,sx[j],middle);
                Label(UiLanguage.T("Geschwister")+" · "+Kind(siblings[j].Kind),sx[j],middle-37,W);
                if(f.Parents.Count>0)Route(cx,top+H+12,sx[j],middle,lane,siblings[j].Kind);
            }
            start+=span+Gap;
        }

        start=leftWidth+Pitch+Gap;
        for(int i=0;i<childFamilies.Length;i++)
        {
            var f=childFamilies[i];
            var partners=f.Parents.Where(p=>p.Xref!=focus.Xref).ToArray();
            var span=Span(Math.Max(partners.Length,f.Children.Count));
            var cx=start+span/2;
            var partnerX=Centers(start,span,partners.Length);
            for(int j=0;j<partners.Length;j++)
            {
                Card(partners[j],partnerX[j],middle);
                Label(UiLanguage.T("Partner"),partnerX[j],middle-22,W,true);
            }
            var lane=middle+H+14+i*36;
            // Each branch has its own junction and labeled parent set.
            // Separate lanes and explicit labels disambiguate crossing edges.
            Route(xFocus,middle+H,cx,lane,lane);
            foreach(var px in partnerX)Route(px,middle+H,cx,lane,lane);
            Junction(cx,lane);
            var parents=string.Join(" + ",f.Parents.Select(p=>p.Display));
            var marriage=PersonDateFormatting.Gedcom(f.Marriage.Date,UiLanguage.Current.Code);
            if(f.Children.Count>0)
            {
                Label(UiLanguage.T("Kinder")+" · "+parents,cx,bottom-66,span,true);
                var children=Centers(start,span,f.ChildRelations.Count);
                for(int j=0;j<f.ChildRelations.Count;j++)
                {
                    var c=f.ChildRelations[j];
                    Route(cx,lane,children[j],bottom,bottom-20,c.Kind);
                    Label(Kind(c.Kind),children[j],bottom-37,W);
                    Card(c.Child,children[j],bottom);
                }
            }
            else Label(UiLanguage.T("Keine Kinder eingetragen"),cx,lane+8,span);
            if(marriage.Length>0)Label(UiLanguage.T("Heirat")+" · "+marriage,cx,lane+5,span);
            start+=span+Gap;
        }
        return canvas;
    }
}
