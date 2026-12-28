namespace PCasa.App.Services;

// Pixel-edge coordinates (rather than pixel centres) are used throughout.
// A stage clips the actual transformed polygon before the next stage; using
// a bounding box between stages can resurrect pixels discarded by a crop.
public sealed class ImageGeometry(int width,int height)
{
    private sealed record Stage(int Width,int Height,double A,double B,double C,double D,double X,double Y);
    private readonly List<Stage> _stages=[];
    public int Width {get;private set;}=width;
    public int Height {get;private set;}=height;
    public bool Changed=>_stages.Count!=0;
    public bool Unknown {get;private set;}
    public void External()=>Unknown=true;
    private void Add(int w,int h,double a,double b,double c,double d,double x,double y)
    {
        _stages.Add(new(w,h,a,b,c,d,x,y));Width=w;Height=h;
    }
    public void Crop(int x,int y,int w,int h)=>Add(w,h,1,0,0,1,-x,-y);
    public void RotateQuarter(int quarters)
    {
        switch((quarters%4+4)%4)
        {
            case 1:Add(Height,Width,0,-1,1,0,Height,0);break;
            case 2:Add(Width,Height,-1,0,0,-1,Width,Height);break;
            case 3:Add(Height,Width,0,1,-1,0,0,Width);break;
        }
    }
    public void Straighten(int w,int h,double sin,double cos)
        =>Add(w,h,cos,-sin,sin,cos,w/2d-cos*Width/2d+sin*Height/2d,h/2d-sin*Width/2d-cos*Height/2d);

    public XmpFaceRegions.Region? Map(XmpFaceRegions.Region region)
    {
        if(Unknown)throw new InvalidDataException("External editor geometry is not known.");
        List<(double X,double Y)> polygon=[(region.X*width,region.Y*height),
            ((region.X+region.Width)*width,region.Y*height),
            ((region.X+region.Width)*width,(region.Y+region.Height)*height),
            (region.X*width,(region.Y+region.Height)*height)];
        foreach(var s in _stages)
        {
            polygon=polygon.Select(p=>(s.A*p.X+s.B*p.Y+s.X,s.C*p.X+s.D*p.Y+s.Y)).ToList();
            polygon=Clip(polygon,p=>p.X);polygon=Clip(polygon,p=>s.Width-p.X);
            polygon=Clip(polygon,p=>p.Y);polygon=Clip(polygon,p=>s.Height-p.Y);
            if(polygon.Count<3)return null;
        }
        if(polygon.Count<3)return null;
        double area=0;
        for(int i=0;i<polygon.Count;i++)
        {
            var a=polygon[i];var b=polygon[(i+1)%polygon.Count];area+=a.X*b.Y-b.X*a.Y;
        }
        if(Math.Abs(area)<1e-8)return null;
        double l=Math.Clamp(polygon.Min(p=>p.X)/Width,0,1),t=Math.Clamp(polygon.Min(p=>p.Y)/Height,0,1);
        double r=Math.Clamp(polygon.Max(p=>p.X)/Width,0,1),bott=Math.Clamp(polygon.Max(p=>p.Y)/Height,0,1);
        return r-l>1e-9&&bott-t>1e-9?region with{X=l,Y=t,Width=r-l,Height=bott-t}:null;
    }

    private static List<(double X,double Y)> Clip(List<(double X,double Y)> polygon,Func<(double X,double Y),double> distance)
    {
        var result=new List<(double X,double Y)>();
        if(polygon.Count==0)return result;
        var previous=polygon[^1];double before=distance(previous);
        foreach(var current in polygon)
        {
            double after=distance(current);
            if((after>=0)!=(before>=0))
            {
                double f=before/(before-after);
                result.Add((previous.X+f*(current.X-previous.X),previous.Y+f*(current.Y-previous.Y)));
            }
            if(after>=0)result.Add(current);
            previous=current;before=after;
        }
        return result;
    }
}
