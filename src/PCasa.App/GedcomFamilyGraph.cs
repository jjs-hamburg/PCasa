using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using PCasa.App.Services;

namespace PCasa.App;

// Layout from explicit FAM records. Each family has one parent bus and
// one child bus, with distinct child legs for the GEDCOM parentage type.
// Normal one/two-partner views share a single focus card. More complex
// overlapping families use independent blocks with a repeated focus,
// rather than drawing ambiguous intersections or inventing relationships.
internal static class GedcomFamilyGraph
{
    private const double W=130,H=112,Margin=16;
    private sealed record Node(GedcomDocument.Person Person,double X,int Row);
    private sealed record Link(Point[] Points,GedcomDocument.Parentage? Kind);
    private sealed class Block
    {
        public List<Node> Nodes {get;}=new();
        public List<Link> Links {get;}=new();
        public double Left=>Nodes.Min(n=>n.X)-W/2;
        public double Right=>Nodes.Max(n=>n.X)+W/2;
    }

    public static FrameworkElement Create(GedcomDocument.Person focus,IReadOnlyList<GedcomDocument.FamilyView> families,
        Func<GedcomDocument.Person,FrameworkElement> card,double spacing=12)
    {
        var gap=Math.Clamp(spacing,4,70);
        var pitch=W+gap;
        // Room for parent bus, vertical descent, child bus and child legs.
        // The slider affects BOTH axes without ever collapsing these lanes.
        var vertical=Math.Max(36,gap);
        double Y(int row)=>Margin+row*(H+vertical);
        double[] Centers(double center,int count)=>Enumerable.Range(0,count)
            .Select(i=>center+(i-(count-1)/2.0)*pitch).ToArray();
        double ChildWidth(GedcomDocument.FamilyView family)
            =>family.ChildRelations.Count==0?0:W+(family.ChildRelations.Count-1)*pitch;
        var blocks=new List<Block>();

        void Line(Block block,GedcomDocument.Parentage? kind,params Point[] points)
        {
            var clean=new List<Point>();
            foreach(var p in points)if(clean.Count==0||clean[^1]!=p)clean.Add(p);
            if(clean.Count>=2)block.Links.Add(new(clean.ToArray(),kind));
        }
        void Family(Block block,int row,double[] parents,double[] ports,
            (double X,GedcomDocument.Parentage Kind)[] children)
        {
            if(parents.Length==0)return;
            var center=(parents.Min()+parents.Max())/2;
            var from=Y(row)+H;
            var to=Y(row+1);
            var upper=from+vertical/4;
            var lower=from+vertical*3/4;
            // Each parent starts on its actual card edge. For the shared
            // focus in two families use separate ports on opposite halves.
            for(int i=0;i<parents.Length;i++)
                Line(block,null,new Point(ports[i],from),new Point(ports[i],upper));
            var min=Math.Min(ports.Min(),center);var max=Math.Max(ports.Max(),center);
            Line(block,null,new Point(min,upper),new Point(max,upper));
            if(children.Length==0)return;
            var left=Math.Min(center,children.Min(c=>c.X));
            var right=Math.Max(center,children.Max(c=>c.X));
            Line(block,null,new Point(center,upper),new Point(center,lower));
            Line(block,null,new Point(left,lower),new Point(right,lower));
            foreach(var child in children)
                Line(block,child.Kind,new Point(child.X,lower),new Point(child.X,to));
        }

        GedcomDocument.Person[] Partners(GedcomDocument.FamilyView f)=>f.Parents
            .Where(p=>p.Xref!=focus.Xref).ToArray();

        var ancestors=families.Where(f=>f.ParentFamily).ToArray();
        var descendants=families.Where(f=>!f.ParentFamily&&f.Parents.Any(p=>p.Xref==focus.Xref)).ToArray();
        var primary=new Block();
        primary.Nodes.Add(new(focus,0,1));
        blocks.Add(primary);

        // Two ordinary partner families can share the focus without crossing:
        // put partners on opposite sides, and solve only the minimum
        // separation needed for the two complete, centered child rows.
        bool shareTwo=descendants.Length>=2&&Partners(descendants[0]).Length==1&&Partners(descendants[1]).Length==1;
        int primaryCount=shareTwo?2:Math.Min(1,descendants.Length);
        if(shareTwo)
        {
            double leftDistance=pitch,rightDistance=pitch;
            double leftWidth=ChildWidth(descendants[0]),rightWidth=ChildWidth(descendants[1]);
            if(leftWidth>0&&rightWidth>0)
            {
                double extra=Math.Max(0,leftWidth+rightWidth+2*gap-leftDistance-rightDistance);
                leftDistance+=extra/2;rightDistance+=extra/2;
            }
            for(int i=0;i<2;i++)
            {
                var f=descendants[i];
                var partner=Partners(f).Single();
                var x=i==0?-leftDistance:rightDistance;
                primary.Nodes.Add(new(partner,x,1));
                var childX=Centers(x/2,f.ChildRelations.Count);
                for(int j=0;j<childX.Length;j++)primary.Nodes.Add(new(f.ChildRelations[j].Child,childX[j],2));
                Family(primary,1,new[]{0.0,x},new[]{i==0?-W/4:W/4,x},
                    f.ChildRelations.Select((c,j)=>(childX[j],c.Kind)).ToArray());
            }
        }
        else if(primaryCount==1)
        {
            AddDescendants(primary,descendants[0]);
        }

        void AddDescendants(Block block,GedcomDocument.FamilyView f)
        {
            // First parent is the focus at x=0, other recorded parents
            // immediately adjacent. No width reserved for imaginary cards.
            var partners=Partners(f);
            for(int i=0;i<partners.Length;i++)block.Nodes.Add(new(partners[i],(i+1)*pitch,1));
            var parents=Enumerable.Range(0,partners.Length+1).Select(i=>i*pitch).ToArray();
            var children=Centers((parents[0]+parents[^1])/2,f.ChildRelations.Count);
            for(int i=0;i<children.Length;i++)block.Nodes.Add(new(f.ChildRelations[i].Child,children[i],2));
            Family(block,1,parents,parents,f.ChildRelations.Select((c,i)=>(children[i],c.Kind)).ToArray());
        }

        void AddAncestors(Block block,GedcomDocument.FamilyView f)
        {
            // Siblings occupy free middle-row positions, never the positions
            // of partners. Only the exact children of this FAM get a leg.
            var siblings=f.ChildRelations.Where(c=>c.Child.Xref!=focus.Xref).ToArray();
            var row=block.Nodes.Where(n=>n.Row==1).ToArray();
            double left=row.Min(n=>n.X),right=row.Max(n=>n.X);
            var childPositions=new List<(double X,GedcomDocument.Parentage Kind)>();
            var own=f.ChildRelations.FirstOrDefault(c=>c.Child.Xref==focus.Xref);
            if(own is not null)childPositions.Add((0,own.Kind));
            foreach(var sibling in siblings)
            {
                // Fill the shorter side first; tie goes left. Keep all
                // actual cards spaced evenly within each side.
                double x;
                if(-left<=right){left-=pitch;x=left;}
                else{right+=pitch;x=right;}
                block.Nodes.Add(new(sibling.Child,x,1));
                childPositions.Add((x,sibling.Kind));
            }
            var center=childPositions.Count==0?0:
                (childPositions.Min(c=>c.X)+childPositions.Max(c=>c.X))/2;
            var parents=Centers(center,f.Parents.Count);
            for(int i=0;i<parents.Length;i++)block.Nodes.Add(new(f.Parents[i],parents[i],0));
            Family(block,0,parents,parents,childPositions.ToArray());
        }

        if(ancestors.Length>0)AddAncestors(primary,ancestors[0]);

        // If a third family (or an unusual single-parent/multi-parent
        // combination) cannot share the same focus without false crossings,
        // render a self-contained additional family block. Its focus is the
        // same record, not a new identity. Each block remains symmetric.
        foreach(var f in ancestors.Skip(1))
        {
            var block=new Block();block.Nodes.Add(new(focus,0,1));
            AddAncestors(block,f);blocks.Add(block);
        }
        foreach(var f in descendants.Skip(primaryCount))
        {
            var block=new Block();block.Nodes.Add(new(focus,0,1));
            AddDescendants(block,f);blocks.Add(block);
        }

        // Pack occupied bounds, including wide child rows, not a guessed
        // per-family span. Normalize away empty generation rows.
        var firstRow=blocks.SelectMany(b=>b.Nodes).Min(n=>n.Row);
        var lastRow=blocks.SelectMany(b=>b.Nodes).Max(n=>n.Row);
        var canvas=new Canvas{HorizontalAlignment=HorizontalAlignment.Left,
            Height=Y(lastRow)-Y(firstRow)+H+2*Margin};
        var shiftY=firstRow*(H+vertical);
        double next=Margin;
        foreach(var block in blocks)
        {
            var offset=next-block.Left;
            foreach(var link in block.Links)
            {
                var points=link.Points.Select(p=>new Point(p.X+offset,p.Y-shiftY)).ToArray();
                var figure=new PathFigure{StartPoint=points[0],IsClosed=false};
                foreach(var point in points.Skip(1))figure.Segments.Add(new LineSegment(point,true));
                var geometry=new PathGeometry();geometry.Figures.Add(figure);
                var line=new System.Windows.Shapes.Path{Data=geometry,StrokeThickness=1.5,StrokeLineJoin=PenLineJoin.Round,
                    IsHitTestVisible=false};
                line.SetResourceReference(Shape.StrokeProperty,"PcasaMutedTextBrush");
                if(link.Kind is GedcomDocument.Parentage.Step)line.StrokeDashArray=new DoubleCollection{5,3};
                else if(link.Kind is GedcomDocument.Parentage.Adopted)line.StrokeDashArray=new DoubleCollection{1,3};
                else if(link.Kind is GedcomDocument.Parentage.Foster or GedcomDocument.Parentage.Other)line.StrokeDashArray=new DoubleCollection{6,3,1,3};
                canvas.Children.Add(line);
            }
            foreach(var n in block.Nodes)
            {
                var node=card(n.Person);node.Width=W;node.Height=H;node.Margin=new Thickness(0);
                Canvas.SetLeft(node,n.X+offset-W/2);Canvas.SetTop(node,Y(n.Row)-shiftY);
                Panel.SetZIndex(node,1);canvas.Children.Add(node);
            }
            next+=block.Right-block.Left+Math.Max(24,gap);
        }
        canvas.Width=next-Math.Max(24,gap)+Margin;
        return canvas;
    }
}
