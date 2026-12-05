using System.Buffers.Binary;
using System.Security.Cryptography;
using PCasa.App.Data;

namespace PCasa.App.Services;

// NCHW BGR float32 inputs in the original 0..255 range. The native runtime
// owns model sessions; the pure managed pipeline owns preprocessing.
public interface IIntelFaceTensors
{
    float[] Detect(float[] input);
    float[] Landmarks(float[] input);
    float[] Embed(float[] input);
}

public sealed class IntelFacePipeline(IIntelFaceTensors tensors)
{
    public const string ModelKey = "intel-omz-2023.0-fp32-v1";
    public const string DetectionModel = "face-detection-retail-0004";
    public const string LandmarkModel = "landmarks-regression-retail-0009";
    public const string EmbeddingModel = "face-reidentification-retail-0095";

    // Reference landmarks from the model's published input specification.
    private static readonly (double X,double Y)[] Reference =
    [
        (0.31556875,0.4615741071428571),(0.6826229166666667,0.4615741071428571),
        (0.5002625,0.6405053571428571),(0.349471875,0.8246919642857142),
        (0.6534364583333333,0.8246919642857142)
    ];

    public static byte[] PixelFingerprint(byte[] rgb,int width,int height)
    {
        if(width<=0||height<=0||rgb.Length!=checked(width*height*3))
            throw new ArgumentException("Invalid RGB24 dimensions.");
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> dimensions=stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(dimensions,width);
        BinaryPrimitives.WriteInt32LittleEndian(dimensions[4..],height);
        hash.AppendData(dimensions);hash.AppendData(rgb);
        return hash.GetHashAndReset();
    }

    // RGB24, tightly packed, EXIF orientation already applied by the caller.
    // This also accepts the existing decoder's pixels; no file I/O here.
    public FaceInferenceResult Analyze(byte[] rgb,int width,int height,
        CancellationToken token=default,bool detailed=false)
    {
        if(width<=0||height<=0||rgb.Length!=checked(width*height*3))
            throw new ArgumentException("Invalid RGB24 dimensions.");
        token.ThrowIfCancellationRequested();
        var fingerprint=PixelFingerprint(rgb,width,height);
        // The network has a fixed 300x300 input. Sample square source
        // regions rather than warping portrait/landscape images. Padding
        // the overview preserves geometry; overlapping tiles give small
        // faces more detector pixels without changing the model or threshold.
        var candidates=new List<Detection>();
        double side=Math.Max(width,height);
        DetectRegion(rgb,width,height,(width-side)/2,(height-side)/2,side,candidates,token);
        int overview=candidates.Count;
        if(Math.Min(width,height)>300&&(detailed||overview==0||
            candidates.Any(c=>Math.Min(c.W*width,c.H*height)*300/side<60)))
        {
            double tile=Math.Max(300,Math.Min(width,height)*.58);
            var xs=TileStarts(width,tile);var ys=TileStarts(height,tile);
            // Bound worst-case panoramas. Manual requests use the same
            // cooperative cancellation and no new native model sessions.
            foreach(var top in ys)foreach(var left in xs)
            {
                token.ThrowIfCancellationRequested();
                DetectRegion(rgb,width,height,left,top,tile,candidates,token);
            }
        }
        var unique=new List<Detection>();
        foreach(var c in candidates.OrderByDescending(c=>c.Score).ThenByDescending(c=>c.W*c.H))
            if(!unique.Any(u=>Overlap(u,c)))unique.Add(c);
        var result=new List<FaceCatalogRepository.Observation>();
        int rejectedAlignment=0,rejectedEmbedding=0;
        foreach(var c in unique)
        {
            token.ThrowIfCancellationRequested();
            double x=c.X,y=c.Y,w=c.W,h=c.H;
            // Keep the stored coordinates tied to the detected face. Landmark
            // regression runs on its tight crop, then map the aligned output
            // back into that crop for the 128x128 embedding model.
            var landmarks=tensors.Landmarks(Sample(rgb,width,height,48,
                (u,v)=>(x+u*w,y+v*h),token));
            if(landmarks.Length!=10) throw new InvalidDataException("Unexpected landmark output shape.");
            if(!TryAlignment(landmarks,out var a,out var b,out var tx,out var ty)){rejectedAlignment++;continue;}
            var embedding=tensors.Embed(Sample(rgb,width,height,128,(u,v)=>
                (x+w*(a*u-b*v+tx),y+h*(b*u+a*v+ty)),token));
            if(embedding.Length!=256) throw new InvalidDataException("Unexpected embedding output shape.");
            double norm=Math.Sqrt(embedding.Sum(v=>(double)v*v));
            if(!double.IsFinite(norm)||norm<1e-12){rejectedEmbedding++;continue;}
            for(int j=0;j<embedding.Length;j++) embedding[j]=(float)(embedding[j]/norm);
            result.Add(new(x,y,w,h,c.Score,embedding));
        }
        token.ThrowIfCancellationRequested();
        if(detailed)PCasaDiagnostics.WriteMessage("Face.Detector", $"input={width}x{height}; overview={overview}; candidates={candidates.Count}; distinct={unique.Count}; alignmentRejected={rejectedAlignment}; embeddingRejected={rejectedEmbedding}; accepted={result.Count}");
        return new FaceInferenceResult(ModelKey,fingerprint,result);
    }

    private sealed record Detection(double X,double Y,double W,double H,float Score);
    private void DetectRegion(byte[] rgb,int width,int height,double left,double top,double side,
        List<Detection> result,CancellationToken token)
    {
        var detections=tensors.Detect(Sample(rgb,width,height,300,
            (u,v)=>((left+u*side)/width,(top+v*side)/height),token));
        if(detections.Length!=1400)throw new InvalidDataException("Unexpected detector output shape.");
        for(int n=0;n<detections.Length;n+=7)
        {
            token.ThrowIfCancellationRequested();
            if(detections[n]<0)break;
            if(detections[n]!=0||detections[n+1]!=1||!float.IsFinite(detections[n+2])||
                detections[n+2]<.6f||detections[n+2]>1)continue;
            if(!float.IsFinite(detections[n+3])||!float.IsFinite(detections[n+4])||
                !float.IsFinite(detections[n+5])||!float.IsFinite(detections[n+6]))continue;
            double x=Math.Clamp((left+Math.Clamp(detections[n+3],0,1)*side)/width,0,1);
            double y=Math.Clamp((top+Math.Clamp(detections[n+4],0,1)*side)/height,0,1);
            double w=Math.Clamp((left+Math.Clamp(detections[n+5],0,1)*side)/width,0,1)-x;
            double h=Math.Clamp((top+Math.Clamp(detections[n+6],0,1)*side)/height,0,1)-y;
            if(w*width<2||h*height<2)continue;
            result.Add(new(x,y,w,h,detections[n+2]));
        }
    }

    private static double[] TileStarts(int dimension,double tile)
    {
        if(dimension<=tile)return new[]{(dimension-tile)/2};
        int count=Math.Clamp((int)Math.Ceiling((dimension-tile)/(tile*.7))+1,2,6);
        return Enumerable.Range(0,count).Select(i=>i*(dimension-tile)/(count-1)).ToArray();
    }
    private static bool Overlap(Detection a,Detection b)
    {
        double intersection=Math.Max(0,Math.Min(a.X+a.W,b.X+b.W)-Math.Max(a.X,b.X))*
            Math.Max(0,Math.Min(a.Y+a.H,b.Y+b.H)-Math.Max(a.Y,b.Y));
        return intersection>0&&(intersection/(a.W*a.H+b.W*b.H-intersection)>=.4||
            intersection/Math.Min(a.W*a.H,b.W*b.H)>=.8);
    }

    // Least-squares similarity transform from the canonical reference
    // landmarks into the observed crop (inverse sampling, no forward holes).
    internal static bool TryAlignment(float[] points,out double a,out double b,
        out double tx,out double ty)
    {
        a=b=tx=ty=0;
        if(points.Length!=10||points.Any(p=>!float.IsFinite(p)||p<0||p>1)) return false;
        double rx=Reference.Average(p=>p.X),ry=Reference.Average(p=>p.Y);
        double sx=0,sy=0;
        for(int i=0;i<5;i++){sx+=points[2*i]/5.0;sy+=points[2*i+1]/5.0;}
        double denominator=0;
        for(int i=0;i<5;i++)
        {
            double u=Reference[i].X-rx,v=Reference[i].Y-ry;
            double x=points[2*i]-sx,y=points[2*i+1]-sy;
            a+=u*x+v*y;b+=u*y-v*x;denominator+=u*u+v*v;
        }
        a/=denominator;b/=denominator;
        tx=sx-a*rx+b*ry;ty=sy-b*rx-a*ry;
        return a*a+b*b>1e-8;
    }

    private static float[] Sample(byte[] rgb,int width,int height,int size,
        Func<double,double,(double X,double Y)> map,CancellationToken token)
    {
        int plane=size*size;
        var values=new float[3*plane];
        for(int y=0;y<size;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<size;x++)
            {
                var p=map((x+0.5)/size,(y+0.5)/size);
                double px=p.X*width-0.5,py=p.Y*height-0.5;
                // Outside image: zero fill (alignment may extend a crop).
                if(px < -0.5||py < -0.5||px>width-0.5||py>height-0.5) continue;
                px=Math.Clamp(px,0,width-1);py=Math.Clamp(py,0,height-1);
                int x0=(int)px,y0=(int)py,x1=Math.Min(x0+1,width-1),y1=Math.Min(y0+1,height-1);
                double dx=px-x0,dy=py-y0;
                int target=y*size+x;
                for(int c=0;c<3;c++)
                {
                    int channel=2-c; // RGB source -> BGR planes
                    double top=rgb[(y0*width+x0)*3+channel]*(1-dx)+rgb[(y0*width+x1)*3+channel]*dx;
                    double bottom=rgb[(y1*width+x0)*3+channel]*(1-dx)+rgb[(y1*width+x1)*3+channel]*dx;
                    values[c*plane+target]=(float)(top*(1-dy)+bottom*dy);
                }
            }
        }
        return values;
    }
}
