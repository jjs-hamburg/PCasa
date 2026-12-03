using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using PCasa.App.Services;

namespace PCasa.App;

// One visual node per GEDCOM XREF. FAM records determine the edges,
// never the order, proximity or number of cards on a row.
internal static class GedcomFamilyGraph
{
    private const double W=130,H=112,Margin=16;
    private sealed record Node(GedcomDocument.Person Person,int Row,double X);
    private sealed record Edge(int Group,Point A,Point B,GedcomDocument.Parentage? Kind);
    private sealed record Relation(string Parent,string Child,GedcomDocument.Parentage Kind);
    private sealed record Bus(string[] Parents,Relation[] Children);
    public static FrameworkElement Create(GedcomDocument.Person focus,IReadOnlyList<GedcomDocument.FamilyView> families,
        Func<GedcomDocument.Person,FrameworkElement> card,double spacing=12)
    {
        double gap=Math.Clamp(spacing,4,70),pitch=W+gap;
        var nodes=new Dictionary<string,Node>(StringComparer.Ordinal);
        nodes[focus.Xref]=new(focus,1,0);
        var ancestors=families.Where(f=>f.ParentFamily).ToArray();
        var descendants=families.Where(f=>!f.ParentFamily).ToArray();
        // Direct recorded partners first. Additional recorded parents of a
        // displayed child are peers, not automatically partners of focus.
        var direct=descendants.Where(f=>f.Parents.Any(p=>p.Xref==focus.Xref)).ToArray();
        var peers=direct.Concat(descendants).SelectMany(f=>f.Parents)
            .Where(p=>p.Xref!=focus.Xref).DistinctBy(p=>p.Xref).ToArray();
        var firstTwo=direct.Where(f=>f.Parents.Count==2).Take(2).ToArray();
        double leftDistance=pitch,rightDistance=pitch;
        if(firstTwo.Length==2&&firstTwo[0].Parents.Single(p=>p.Xref!=focus.Xref).Xref!=firstTwo[1].Parents.Single(p=>p.Xref!=focus.Xref).Xref)
        {
            double Width(GedcomDocument.FamilyView f)=>f.Children.Count==0?0:W+(f.Children.Count-1)*pitch;
            double extra=Math.Max(0,Width(firstTwo[0])+Width(firstTwo[1])+2*gap-2*pitch);
            if(firstTwo[0].Children.Count>0&&firstTwo[1].Children.Count>0)
                leftDistance+=extra/2;
            if(firstTwo[0].Children.Count>0&&firstTwo[1].Children.Count>0)
                rightDistance+=extra/2;
            var a=firstTwo[0].Parents.Single(p=>p.Xref!=focus.Xref);
            var b=firstTwo[1].Parents.Single(p=>p.Xref!=focus.Xref);
            nodes[a.Xref]=new(a,1,-leftDistance);nodes[b.Xref]=new(b,1,rightDistance);
        }
        foreach(var p in peers)
        {
            if(nodes.ContainsKey(p.Xref))continue;
            var row=nodes.Values.Where(n=>n.Row==1).ToArray();
            double x=row.Max(n=>n.X)+pitch;
            nodes.Add(p.Xref,new(p,1,x));
        }
        foreach(var p in ancestors.SelectMany(f=>f.Children).Where(p=>p.Xref!=focus.Xref).DistinctBy(p=>p.Xref))
        {
            if(nodes.ContainsKey(p.Xref))continue;
            var row=nodes.Values.Where(n=>n.Row==1).ToArray();
            nodes.Add(p.Xref,new(p,1,row.Min(n=>n.X)-pitch));
        }
        // Unique children: first assign ordinary multi-child groups, then
        // other groups. Position each group around the actual parent center.
        void Place(GedcomDocument.Person[] persons,int row,double center)
        {
            var fresh=persons.Where(p=>!nodes.ContainsKey(p.Xref)).DistinctBy(p=>p.Xref).ToArray();
            if(fresh.Length==0)return;
            var existing=nodes.Values.Where(n=>n.Row==row).Select(n=>n.X).ToArray();
            double start=center-(fresh.Length-1)*pitch/2;
            bool Free(double s)=>Enumerable.Range(0,fresh.Length).All(i=>existing.All(x=>Math.Abs(x-(s+i*pitch))>=pitch-.001));
            if(!Free(start))
            {
                var candidates=existing.SelectMany(x=>new[]{x+pitch,x-fresh.Length*pitch}).Where(Free)
                    .OrderBy(x=>Math.Abs(x-start)).ThenBy(x=>x).ToArray();
                start=candidates.First();
            }
            for(int i=0;i<fresh.Length;i++)nodes.Add(fresh[i].Xref,new(fresh[i],row,start+i*pitch));
        }
        double Center(IEnumerable<GedcomDocument.Person> persons,int row)
        {
            var x=persons.Where(p=>nodes.TryGetValue(p.Xref,out var n)&&n.Row==row).Select(p=>nodes[p.Xref].X).ToArray();
            return x.Length==0?0:(x.Min()+x.Max())/2;
        }
        foreach(var f in ancestors.OrderByDescending(f=>f.Children.Count))
            Place(f.Parents.ToArray(),0,Center(f.Children,1));
        foreach(var f in descendants.OrderByDescending(f=>f.Children.Count))
            Place(f.Children.ToArray(),2,Center(f.Parents,1));

        var relations=families.SelectMany(f=>f.Parents.SelectMany(p=>f.ChildRelations.Select(c=>new Relation(p.Xref,c.Child.Xref,c.Kind))))
            .Where(r=>nodes.TryGetValue(r.Parent,out var p)&&nodes.TryGetValue(r.Child,out var c)&&p.Row+1==c.Row)
            .GroupBy(r=>(r.Parent,r.Child)).Select(g=>g.OrderBy(r=>r.Kind==GedcomDocument.Parentage.Unspecified?1:0).First()).ToArray();
        // Children with the same complete parent set AND relationship
        // types share one bus. Mixed parentage gets separate direct legs.
        // Parents without children keep an explicit partnership line.
        var buses=new List<Bus>();
        foreach(var group in relations.GroupBy(r=>r.Child)
            .GroupBy(g=>string.Join("|",g.OrderBy(r=>r.Parent,StringComparer.Ordinal).Select(r=>r.Parent+":"+r.Kind))))
        {
            var first=group.First().ToArray();
            if(first.Select(r=>r.Kind).Distinct().Count()==1)
                buses.Add(new(first.Select(r=>r.Parent).ToArray(),group.Select(g=>g.First()).ToArray()));
            else
                foreach(var r in group.SelectMany(g=>g))buses.Add(new(new[]{r.Parent},new[]{r}));
        }
        foreach(var f in families.Where(f=>f.Children.Count==0&&f.Parents.Count>1))
        {
            var parents=f.Parents.Select(p=>p.Xref).Where(nodes.ContainsKey).Distinct().ToArray();
            if(parents.Length>1&&parents.Select(p=>nodes[p].Row).Distinct().Count()==1&&
                !buses.Any(b=>parents.All(b.Parents.Contains)))
                buses.Add(new(parents,Array.Empty<Relation>()));
        }
        // Each bus gets its own horizontal lane. Independent connections
        // never share an attachment point on a card or a horizontal lane.
        var byRow=buses.GroupBy(b=>nodes[b.Parents[0]].Row).ToDictionary(g=>g.Key,g=>g.ToArray());
        double GapFor(int row)=>Math.Max(Math.Max(36,gap),12+18*byRow.GetValueOrDefault(row,Array.Empty<Bus>()).Length);
        double Y(int row)=>Margin+Enumerable.Range(0,row).Sum(r=>H+GapFor(r));
        var ports=new Dictionary<(string Id,int Row),List<int>>();
        for(int i=0;i<buses.Count;i++)
        {
            foreach(var p in buses[i].Parents.Concat(buses[i].Children.Select(c=>c.Child)).Distinct())
            {
                int row=nodes[buses[i].Parents[0]].Row;
                if(!ports.TryGetValue((p,row),out var list))ports[(p,row)]=list=new();
                list.Add(i);
            }
        }
        double Port(string id,int row,int index)
        {
            var p=ports[(id,row)];
            return nodes[id].X+(p.Count==1?0:(p.IndexOf(index)-(p.Count-1)/2.0)*Math.Min(16,100.0/p.Count));
        }
        var edges=new List<Edge>();
        void Line(int group,Point a,Point b,GedcomDocument.Parentage? kind=null)
        {if(a!=b)edges.Add(new(group,a,b,kind));}
        foreach(var (bus,index) in buses.Select((b,i)=>(b,i)))
        {
            int row=nodes[bus.Parents[0]].Row;
            var all=byRow[row];int lane=Array.IndexOf(all,bus);
            double from=Y(row)+H,to=Y(row+1);
            double stride=GapFor(row)/all.Length;
            double upper=from+lane*stride+stride*.25,lower=from+lane*stride+stride*.75;
            double[] pp=bus.Parents.Select(p=>Port(p,row,index)).ToArray();
            // Mixed parentage uses genuinely independent one-to-one
            // routes with individual card ports, not a shared center stem.
            if(bus.Parents.Length==1&&bus.Children.Length==1)
            {
                var child=bus.Children[0];
                double x=pp[0],cx=Port(child.Child,row,index),laneY=(upper+lower)/2;
                Line(index,new(x,from),new(x,laneY),child.Kind);
                Line(index,new(x,laneY),new(cx,laneY),child.Kind);
                Line(index,new(cx,laneY),new(cx,to),child.Kind);
                continue;
            }
            double center=(bus.Parents.Min(p=>nodes[p].X)+bus.Parents.Max(p=>nodes[p].X))/2;
            foreach(double x in pp)Line(index,new(x,from),new(x,upper));
            Line(index,new(Math.Min(pp.Min(),center),upper),new(Math.Max(pp.Max(),center),upper));
            if(bus.Children.Length==0)continue;
            var cp=bus.Children.Select(c=>Port(c.Child,row,index)).ToArray();
            // A single-parent leg with a special relationship is dashed
            // along its whole path, not merely the last few pixels.
            var kind=bus.Children[0].Kind;
            GedcomDocument.Parentage? directKind=bus.Parents.Length==1?kind:null;
            if(directKind is not null)
            {
                edges.RemoveAll(e=>e.Group==index);
                foreach(double x in pp)Line(index,new(x,from),new(x,upper),directKind);
                Line(index,new(Math.Min(pp.Min(),center),upper),new(Math.Max(pp.Max(),center),upper),directKind);
            }
            Line(index,new(center,upper),new(center,lower),directKind);
            Line(index,new(Math.Min(cp.Min(),center),lower),new(Math.Max(cp.Max(),center),lower),directKind);
            foreach(var child in bus.Children)
            {
                double x=Port(child.Child,row,index);
                Line(index,new(x,lower),new(x,to),child.Kind);
            }
        }
        var firstRow=nodes.Values.Min(n=>n.Row);var lastRow=nodes.Values.Max(n=>n.Row);
        var minX=nodes.Values.Min(n=>n.X)-W/2;var maxX=nodes.Values.Max(n=>n.X)+W/2;
        double dx=Margin-minX,dy=Margin-Y(firstRow);
        double maxY=Math.Max(Y(lastRow)+H,edges.Select(e=>Math.Max(e.A.Y,e.B.Y)).DefaultIfEmpty(0).Max());
        var canvas=new Canvas{Width=maxX-minX+2*Margin,Height=maxY+dy+Margin,HorizontalAlignment=HorizontalAlignment.Left};
        // Break only the horizontal line at a crossing of unrelated
        // routes. No dot or shared segment falsely suggests a connection.
        foreach(var edge in edges)
        {
            var segments=new List<(Point A,Point B)>();
            if(edge.A.Y==edge.B.Y)
            {
                double start=Math.Min(edge.A.X,edge.B.X),end=Math.Max(edge.A.X,edge.B.X),y=edge.A.Y;
                foreach(double x in edges.Where(e=>e.Group!=edge.Group&&e.A.X==e.B.X&&
                    e.A.X>start+3&&e.A.X<end-3&&y>=Math.Min(e.A.Y,e.B.Y)&&y<=Math.Max(e.A.Y,e.B.Y))
                    .Select(e=>e.A.X).Distinct().OrderBy(x=>x))
                {
                    if(x-3>start)segments.Add((new(start,y),new(x-3,y)));
                    start=Math.Max(start,x+3);
                }
                if(end>start)segments.Add((new(start,y),new(end,y)));
            }
            else segments.Add((edge.A,edge.B));
            foreach(var (a,b) in segments)
            {
                var line=new System.Windows.Shapes.Path{Data=new LineGeometry(new(a.X+dx,a.Y+dy),new(b.X+dx,b.Y+dy)),
                    StrokeThickness=1.5,IsHitTestVisible=false};
                line.SetResourceReference(Shape.StrokeProperty,"PcasaMutedTextBrush");
                if(edge.Kind is GedcomDocument.Parentage.Step)line.StrokeDashArray=new DoubleCollection{5,3};
                else if(edge.Kind is GedcomDocument.Parentage.Adopted)line.StrokeDashArray=new DoubleCollection{1,3};
                else if(edge.Kind is GedcomDocument.Parentage.Foster or GedcomDocument.Parentage.Other)line.StrokeDashArray=new DoubleCollection{6,3,1,3};
                canvas.Children.Add(line);
            }
        }
        foreach(var n in nodes.Values)
        {
            var element=card(n.Person);element.Width=W;element.Height=H;element.Margin=new Thickness(0);
            Canvas.SetLeft(element,n.X+dx-W/2);Canvas.SetTop(element,Y(n.Row)+dy);
            Panel.SetZIndex(element,1);canvas.Children.Add(element);
        }
        return canvas;
    }
}
