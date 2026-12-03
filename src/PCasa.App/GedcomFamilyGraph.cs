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
    private const double W=130,H=112;
    public static FrameworkElement Create(GedcomDocument.Person focus,IReadOnlyList<GedcomDocument.FamilyView> families,
        Func<GedcomDocument.Person,FrameworkElement> card,double spacing=12)
    {
        var Gap=Math.Clamp(spacing,4,70);var Pitch=W+Gap;
        double Span(int n)=>Math.Max(1,n)*Pitch;
        var parentFamilies=families.Where(f=>f.ParentFamily).ToArray();
        var childFamilies=families.Where(f=>!f.ParentFamily&&f.Parents.Any(p=>p.Xref==focus.Xref)).ToArray();
        var leftWidth=parentFamilies.Sum(f=>Span(Math.Max(f.Parents.Count,f.Children.Count(c=>c.Xref!=focus.Xref)))+Gap);
        var rightWidth=childFamilies.Sum(f=>Span(Math.Max(f.Parents.Count(p=>p.Xref!=focus.Xref),f.Children.Count))+Gap);
        var xFocus=leftWidth+W/2+Gap;
        var width=leftWidth+Pitch+rightWidth+2*Gap;
        var top=8.0;
        var middle=top+H+Math.Max(1,parentFamilies.Length)*15+20;
        var bottom=middle+H+Math.Max(1,childFamilies.Length)*15+24;
        var canvas=new Canvas{Width=width,Height=childFamilies.Length==0?middle+H+Gap:bottom+H+Gap,HorizontalAlignment=HorizontalAlignment.Left};
        void Edge(IEnumerable<Point> points,GedcomDocument.Parentage? kind=null)
        {
            var p=points.Where((v,i)=>i==0||v!=points.ElementAt(i-1)).ToArray();
            if(p.Length<2)return;
            var figure=new PathFigure{StartPoint=p[0],IsClosed=false};
            for(int i=1;i<p.Length-1;i++)
            {
                var before=p[i-1]-p[i];var after=p[i+1]-p[i];
                double radius=Math.Min(16,Math.Min(before.Length,after.Length)/2);
                if(radius<=0)continue;
                before.Normalize();after.Normalize();
                var enter=p[i]+before*radius;var exit=p[i]+after*radius;
                figure.Segments.Add(new LineSegment(enter,true));
                figure.Segments.Add(new QuadraticBezierSegment(p[i],exit,true));
            }
            figure.Segments.Add(new LineSegment(p[^1],true));
            var geometry=new PathGeometry();geometry.Figures.Add(figure);
            var line=new System.Windows.Shapes.Path{Data=geometry,StrokeThickness=1.5,StrokeLineJoin=PenLineJoin.Round};
            line.SetResourceReference(Shape.StrokeProperty,"PcasaMutedTextBrush");
            if(kind is GedcomDocument.Parentage.Step)line.StrokeDashArray=new DoubleCollection{5,3};
            else if(kind is GedcomDocument.Parentage.Adopted)line.StrokeDashArray=new DoubleCollection{1,3};
            else if(kind is GedcomDocument.Parentage.Foster or GedcomDocument.Parentage.Other)line.StrokeDashArray=new DoubleCollection{6,3,1,3};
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
        double start=Gap;
        for(int i=0;i<parentFamilies.Length;i++)
        {
            var f=parentFamilies[i];
            var siblings=f.ChildRelations.Where(c=>c.Child.Xref!=focus.Xref).ToArray();
            var span=Span(Math.Max(f.Parents.Count,siblings.Length));
            var cx=start+span/2;
            var parents=Centers(start,span,f.Parents.Count);
            var own=f.ChildRelations.First(c=>c.Child.Xref==focus.Xref).Kind;
            for(int j=0;j<f.Parents.Count;j++)
            {
                Card(f.Parents[j],parents[j],top);
                Route(parents[j],top+H,cx,top+H+12,top+H+12);
            }
            var lane=top+H+18+i*15;
            if(f.Parents.Count>0)
            {
                Route(cx,top+H+12,xFocus-W/2+W*(i+1)/(parentFamilies.Length+1),middle,lane,own);
                Junction(cx,top+H+12);
            }
            var sx=Centers(start,span,siblings.Length);
            for(int j=0;j<siblings.Length;j++)
            {
                Card(siblings[j].Child,sx[j],middle);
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
            }
            var lane=middle+H+12+i*15;
            // Each branch has its own junction and labeled parent set.
            // Separate lanes preserve family-specific routes.
            Route(xFocus-W/2+W*(i+1)/(childFamilies.Length+1),middle+H,cx,lane,lane);
            foreach(var px in partnerX)Route(px,middle+H,cx,lane,lane);
            Junction(cx,lane);
            if(f.Children.Count>0)
            {
                var children=Centers(start,span,f.ChildRelations.Count);
                for(int j=0;j<f.ChildRelations.Count;j++)
                {
                    var c=f.ChildRelations[j];
                    Route(cx,lane,children[j],bottom,bottom-10,c.Kind);
                    Card(c.Child,children[j],bottom);
                }
            }
            start+=span+Gap;
        }
        return canvas;
    }
}
