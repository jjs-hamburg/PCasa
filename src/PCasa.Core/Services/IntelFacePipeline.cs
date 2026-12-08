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
        // R7 was validated on explicit (detailed) recognition. Leave the other
        // admission path unchanged; retain sub-threshold original-region evidence.
        List<Detection>? rawEvidence=detailed?new():null;
        int regions=0,coarseEnd=1;
        double side=Math.Max(width,height);
        DetectRegion(rgb,width,height,(width-side)/2,(height-side)/2,side,candidates,token,regions++,false,rawEvidence);
        int overview=candidates.Count;
        int shortEdge=Math.Min(width,height);
        bool small=overview==0||candidates.Any(c=>Math.Min(c.W*width,c.H*height)*300/side<60);
        if(shortEdge>300&&(detailed||small))
        {
            void ScanTiles(double tile,bool allowWeak)
            {
                var established=allowWeak&&detailed?candidates.Where(c=>!c.Clipped&&c.Score>=.9f).ToArray():Array.Empty<Detection>();
                foreach(var top in TileStarts(height,tile))foreach(var left in TileStarts(width,tile))
                {
                    token.ThrowIfCancellationRequested();
                    if(allowWeak&&detailed&&established.Any(b=>
                        Math.Max(0,Math.Min(left+tile,(b.X+b.W)*width)-Math.Max(left,b.X*width))*
                        Math.Max(0,Math.Min(top+tile,(b.Y+b.H)*height)-Math.Max(top,b.Y*height))/(tile*tile)>=.60))continue;
                    DetectRegion(rgb,width,height,left,top,tile,candidates,token,regions++,allowWeak,rawEvidence);
                }
            }
            double tile=Math.Max(300,shortEdge*.58);
            ScanTiles(tile,false);
            coarseEnd=regions;
            // Explicit recognition of groups or small faces receives a finer
            // pass. Large isolated portraits and background jobs avoid it.
            double fine=Math.Max(300,shortEdge*.32);
            if(detailed&&fine<tile&&(small||overview>=4||
                candidates.Any(c=>Math.Min(c.W*width,c.H*height)*300/tile<40)))
                ScanTiles(fine,true);
        }
        int strong=candidates.Count(c=>c.Score>=.6f);
        var eligible=candidates.Where(c=>c.Score>=.6f||candidates.Any(other=>
            other.Region!=c.Region&&Overlap(other,c))).ToArray();
        // Compare geometry AND absolute landmark positions, not identity
        // vectors: the same person can occur twice in one photograph.
        var unique=new List<(Detection Face,float[] Points,double A,double B,double Tx,double Ty)>();
        var weakPending=new List<(Detection Face,float[] Points,double A,double B,double Tx,double Ty)>();
        int rejectedAlignment=0,rejectedEmbedding=0,duplicates=0;
        foreach(var c in eligible.OrderBy(c=>c.Score<.6f).ThenBy(c=>c.Clipped).ThenByDescending(c=>c.Score).ThenByDescending(c=>c.W*c.H))
        {
            token.ThrowIfCancellationRequested();
            double x=c.X,y=c.Y,w=c.W,h=c.H;
            // Nearly identical boxes are the same detector location.
            // Avoid redundant landmark calls in this unambiguous case.
            if(unique.Any(u=>IntersectionOverUnion(u.Face,c)>=.85)){duplicates++;continue;}
            var landmarks=tensors.Landmarks(Sample(rgb,width,height,48,
                (u,v)=>(x+u*w,y+v*h),token));
            if(landmarks.Length!=10) throw new InvalidDataException("Unexpected landmark output shape.");
            if(!TryAlignment(landmarks,out var a,out var b,out var tx,out var ty)){rejectedAlignment++;continue;}
            if(unique.Any(u=>SameFace(u.Face,u.Points,c,landmarks))){duplicates++;continue;}
            var observation=(Face:c,Points:landmarks,A:a,B:b,Tx:tx,Ty:ty);
            if(c.Score<.6f)
            {
                // An overlapping detection alone is insufficient corroboration.
                // Two independent tiles must agree on the physical face.
                int match=weakPending.FindIndex(u=>u.Face.Region!=c.Region&&SameFace(u.Face,u.Points,c,landmarks));
                if(match<0){weakPending.Add(observation);continue;}
                var preferred=weakPending[match];
                weakPending.RemoveAt(match);
                unique.Add(preferred);
                duplicates++;
                duplicates+=weakPending.RemoveAll(u=>SameFace(u.Face,u.Points,preferred.Face,preferred.Points));
                continue;
            }
            unique.Add(observation);
        }
        var result=new List<FaceCatalogRepository.Observation>();
        var acceptedDetails=new List<(Detection Face,float[] Points)>();
        foreach(var item in unique)
        {
            token.ThrowIfCancellationRequested();
            var c=item.Face;
            double x=c.X,y=c.Y,w=c.W,h=c.H;
            double a=item.A,b=item.B,tx=item.Tx,ty=item.Ty;
            var embedding=tensors.Embed(Sample(rgb,width,height,128,(u,v)=>
                (x+w*(a*u-b*v+tx),y+h*(b*u+a*v+ty)),token));
            if(embedding.Length!=256) throw new InvalidDataException("Unexpected embedding output shape.");
            double norm=Math.Sqrt(embedding.Sum(v=>(double)v*v));
            if(!double.IsFinite(norm)||norm<1e-12){rejectedEmbedding++;continue;}
            for(int j=0;j<embedding.Length;j++) embedding[j]=(float)(embedding[j]/norm);
            result.Add(new(x,y,w,h,c.Score,embedding));
            if(detailed)acceptedDetails.Add((c,item.Points));
        }
        if(rawEvidence is not null)
        {
            // Exact R7 Combined decision order: fragment filter, one verification
            // crop, R4/R7 protection, rescued-only and final duplicate passes.
            // Keep embeddings and output order from the original observations.
            var keep=new bool[result.Count];Array.Fill(keep,true);
            var rescued=new bool[result.Count];
            var evidence=new EvidenceMetrics?[result.Count];
            int fragments=0,verificationRejected=0,protectedCount=0,finalDuplicates=0;
            EvidenceMetrics GetEvidence(int i)
            {
                var c=acceptedDetails[i].Face;
                return evidence[i]??=EvidenceFor(c,rawEvidence,coarseEnd);
            }
            for(int i=0;i<result.Count;i++)
            {
                token.ThrowIfCancellationRequested();
                var item=acceptedDetails[i];var c=item.Face;
                bool plausible=GeometryPlausible(c,item.Points,width,height);
                if(c.Clipped&&acceptedDetails.Any(other=>!other.Face.Clipped&&Intersection(c,other.Face)/(c.W*c.H)>=.60))
                {keep[i]=false;fragments++;}
                else if(c.Clipped||c.Score<.8f||!plausible||!candidates.Any(other=>other.Region!=c.Region&&!other.Clipped&&IntersectionOverUnion(c,other)>=.5))
                {
                    var found=new List<Detection>();
                    double side2=Math.Max(32,2.2*Math.Max(c.W*width,c.H*height));
                    double left2=(c.X+c.W/2)*width-side2/2,top2=(c.Y+c.H/2)*height-side2/2;
                    // Verification must never contribute to original-region evidence.
                    DetectRegion(rgb,width,height,left2,top2,side2,found,token,regions++,false);
                    var best=found.Where(d=>!d.Clipped).Select(d=>IntersectionOverUnion(c,d)).DefaultIfEmpty(0).Max();
                    if(best<.5)
                    {
                        var ev=GetEvidence(i);
                        if(ev.Protected||R7Protection(c,ev,plausible,width,height))
                        {rescued[i]=true;protectedCount++;}
                        else {keep[i]=false;verificationRejected++;}
                    }
                }
            }
            bool Duplicate(int i,int j)
            {
                if(IntersectionOverUnion(acceptedDetails[i].Face,acceptedDetails[j].Face)<.60)return false;
                return GetEvidence(i).Regions.Intersect(GetEvidence(j).Regions).Count()>=2;
            }
            var retained=Enumerable.Range(0,keep.Length).Where(i=>keep[i]&&!rescued[i]).ToList();
            foreach(int i in Enumerable.Range(0,keep.Length).Where(i=>keep[i]&&rescued[i]).OrderByDescending(i=>acceptedDetails[i].Face.Score))
            {
                token.ThrowIfCancellationRequested();
                if(retained.Any(j=>Duplicate(i,j))){keep[i]=false;finalDuplicates++;}else retained.Add(i);
            }
            retained.Clear();
            foreach(int i in Enumerable.Range(0,keep.Length).Where(i=>keep[i])
                .OrderBy(i=>acceptedDetails[i].Face.Clipped).ThenByDescending(i=>acceptedDetails[i].Face.Score))
            {
                token.ThrowIfCancellationRequested();
                if(retained.Any(j=>Duplicate(i,j))){keep[i]=false;finalDuplicates++;}else retained.Add(i);
            }
            result=result.Where((o,i)=>keep[i]).ToList();
            PCasaDiagnostics.WriteMessage("Face.Detector.R7", $"fragments={fragments}; verificationRejected={verificationRejected}; protected={protectedCount}; finalDuplicates={finalDuplicates}");
        }
        token.ThrowIfCancellationRequested();
        if(detailed)PCasaDiagnostics.WriteMessage("Face.Detector", $"input={width}x{height}; overview={overview}; candidates={candidates.Count}; distinct={unique.Count}; alignmentRejected={rejectedAlignment}; embeddingRejected={rejectedEmbedding}; accepted={result.Count}; regions={regions}; strong={strong}; weak={candidates.Count-strong}; weakRejected={candidates.Count-eligible.Length+weakPending.Count}; duplicates={duplicates}");
        return new FaceInferenceResult(ModelKey,fingerprint,result);
    }

    private sealed record Detection(double X,double Y,double W,double H,float Score,int Region,bool Clipped);
    private void DetectRegion(byte[] rgb,int width,int height,double left,double top,double side,
        List<Detection> result,CancellationToken token,int region,bool allowWeak,List<Detection>? rawEvidence=null)
    {
        var detections=tensors.Detect(Sample(rgb,width,height,300,
            (u,v)=>((left+u*side)/width,(top+v*side)/height),token));
        if(detections.Length!=1400)throw new InvalidDataException("Unexpected detector output shape.");
        for(int n=0;n<detections.Length;n+=7)
        {
            token.ThrowIfCancellationRequested();
            if(detections[n]<0)break;
            if(detections[n]!=0||detections[n+1]!=1||!float.IsFinite(detections[n+2])||
                detections[n+2]<(rawEvidence is not null ? .5f : allowWeak ? .5f : .6f)||detections[n+2]>1)continue;
            if(!float.IsFinite(detections[n+3])||!float.IsFinite(detections[n+4])||
                !float.IsFinite(detections[n+5])||!float.IsFinite(detections[n+6]))continue;
            double x=Math.Clamp((left+Math.Clamp(detections[n+3],0,1)*side)/width,0,1);
            double y=Math.Clamp((top+Math.Clamp(detections[n+4],0,1)*side)/height,0,1);
            double w=Math.Clamp((left+Math.Clamp(detections[n+5],0,1)*side)/width,0,1)-x;
            double h=Math.Clamp((top+Math.Clamp(detections[n+6],0,1)*side)/height,0,1)-y;
            if(w*width<2||h*height<2)continue;
            // Penalize crops at an internal tile boundary, not the
            // actual edge of the photograph. Prefer a complete observation.
            bool clipped=(left>0&&detections[n+3]<=.015f)||
                (top>0&&detections[n+4]<=.015f)||
                (left+side<width&&detections[n+5]>=.985f)||
                (top+side<height&&detections[n+6]>=.985f);
            var detection=new Detection(x,y,w,h,detections[n+2],region,clipped);
            rawEvidence?.Add(detection);
            if(detection.Score>=(allowWeak ? .5f : .6f))result.Add(detection);
        }
    }

    private sealed record EvidenceMetrics(int[] Regions,int StageCount,bool Protected);
    private static EvidenceMetrics EvidenceFor(Detection c,List<Detection> raw,int coarseEnd)
    {
        var hits=raw.Where(b=>!b.Clipped&&b.Score>=.50&&IntersectionOverUnion(c,b)>=.50).ToArray();
        var regions=hits.Select(b=>b.Region).Distinct().ToArray();
        int stages=regions.Select(r=>r==0?0:r<coarseEnd?1:2).Distinct().Count();
        bool overview=hits.Any(b=>b.Region==0&&b.Score>=.60);
        bool edge=Math.Min(c.X,1-c.X-c.W)<=.15*c.W||Math.Min(c.Y,1-c.Y-c.H)<=.15*c.H;
        return new(regions,stages,!c.Clipped&&((regions.Length>=3&&stages>=2)||(overview&&edge)));
    }

    private static bool R7Protection(Detection c,EvidenceMetrics ev,bool plausible,int width,int height)
    {
        double edgeDistance=Math.Min(Math.Min(c.X,1-c.X-c.W)/c.W,Math.Min(c.Y,1-c.Y-c.H)/c.H);
        double relativeShort=Math.Min(c.W*width,c.H*height)/Math.Min(width,height);
        bool edge=plausible&&edgeDistance<=.02&&c.Score>=.90;
        bool small=plausible&&!c.Clipped&&relativeShort<=.04&&c.Score>=.60&&(ev.Regions.Length>=2||c.Score>=.85);
        bool support=plausible&&!c.Clipped&&ev.Regions.Length>=2&&ev.StageCount>=2&&c.Score>=.85;
        return edge||small||support;
    }

    private static bool GeometryPlausible(Detection c,float[] p,int w,int h)
    {
        double X(int i)=>p[2*i]*c.W*w;
        double Y(int i)=>p[2*i+1]*c.H*h;
        double ex=X(1)-X(0),ey=Y(1)-Y(0),e=Math.Sqrt(ex*ex+ey*ey),scale=Math.Max(c.W*w,c.H*h);
        if(e<1e-8||scale<=0)return false;
        double cx=(X(0)+X(1))/2,cy=(Y(0)+Y(1))/2;
        double Depth(double x,double y)=>(-ey*(x-cx)+ex*(y-cy))/(e*e);
        double Along(double x,double y)=>(ex*(x-cx)+ey*(y-cy))/(e*e);
        double mx=(X(3)+X(4))/2,my=(Y(3)+Y(4))/2;
        double span=e/scale,mouth=Math.Sqrt(Math.Pow(X(4)-X(3),2)+Math.Pow(Y(4)-Y(3),2))/e;
        double nd=Depth(X(2),Y(2)),md=Depth(mx,my),nb=md>1e-8?nd/md:0,mo=Math.Abs(Along(mx,my));
        return span>=.10&&span<=.85&&mouth>=.15&&mouth<=2&&md>=.15&&md<=3&&nb>=.05&&nb<=.95&&mo<=1.5;
    }

    private static double[] TileStarts(int dimension,double tile)
    {
        if(dimension<=tile)return new[]{(dimension-tile)/2};
        int count=Math.Clamp((int)Math.Ceiling((dimension-tile)/(tile*.7))+1,2,6);
        return Enumerable.Range(0,count).Select(i=>i*(dimension-tile)/(count-1)).ToArray();
    }
    private static double Intersection(Detection a,Detection b)
        =>Math.Max(0,Math.Min(a.X+a.W,b.X+b.W)-Math.Max(a.X,b.X))*
            Math.Max(0,Math.Min(a.Y+a.H,b.Y+b.H)-Math.Max(a.Y,b.Y));
    private static double IntersectionOverUnion(Detection a,Detection b)
    {
        double intersection=Intersection(a,b);
        return intersection/(a.W*a.H+b.W*b.H-intersection);
    }
    private static bool Overlap(Detection a,Detection b)
        =>IntersectionOverUnion(a,b)>=.4||Intersection(a,b)/Math.Min(a.W*a.H,b.W*b.H)>=.8;

    private static bool SameFace(Detection a,float[] ap,Detection b,float[] bp)
    {
        if(Intersection(a,b)<=0)return false;
        // Compare all five points in the original image, relative to the
        // smaller face rectangle on each axis. Neighboring faces must not
        // be merged simply because their detection boxes overlap.
        double dx=Math.Min(a.W,b.W),dy=Math.Min(a.H,b.H),sum=0;
        for(int i=0;i<5;i++)
        {
            double x=(a.X+a.W*ap[2*i]-b.X-b.W*bp[2*i])/dx;
            double y=(a.Y+a.H*ap[2*i+1]-b.Y-b.H*bp[2*i+1])/dy;
            sum+=x*x+y*y;
        }
        return sum/5<=.18*.18;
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
