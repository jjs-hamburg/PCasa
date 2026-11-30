using System.Security.Cryptography;

namespace PCasa.App.Services;

// Construction does not touch disk or load native code. The owning host
// creates one instance, uses the pipeline only in the scheduler/import
// path, and disposes it after those workers have stopped.
public sealed class LazyFaceTensors : IIntelFaceTensors, IDisposable
{
    private readonly object _gate=new();
    private readonly Func<IIntelFaceTensors> _factory;
    private IIntelFaceTensors? _runtime;
    private bool _disposed;
    public LazyFaceTensors(Func<IIntelFaceTensors> factory)
        => _factory=factory??throw new ArgumentNullException(nameof(factory));
    public LazyFaceTensors(string modelDirectory,string? runtimeDirectory=null)
        : this(()=>CreateVerified(modelDirectory,runtimeDirectory)) { }

    public bool IsInitialized { get { lock(_gate)return _runtime is not null; } }
    public float[] Detect(float[] input)=>Run(input,static (r,x)=>r.Detect(x));
    public float[] Landmarks(float[] input)=>Run(input,static (r,x)=>r.Landmarks(x));
    public float[] Embed(float[] input)=>Run(input,static (r,x)=>r.Embed(x));

    private float[] Run(float[] input,Func<IIntelFaceTensors,float[],float[]> action)
    {
        lock(_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed,this);
            _runtime??=_factory();
            return action(_runtime,input);
        }
    }

    public void Dispose()
    {
        lock(_gate)
        {
            if(_disposed)return;
            _disposed=true;
            if(_runtime is IDisposable disposable)disposable.Dispose();
            _runtime=null;
        }
    }

    private static readonly (string Name,long Size,string Sha384)[] Models=
    [
        ("face-detection-retail-0004.xml",105340,"1933E7A49BAAFAF809C4D4C89D6380F018CCCDD3BE9F96360BC5DE3F3008412FBB262236E06FDDB3ECDBB5A6A990D010"),
        ("face-detection-retail-0004.bin",2352984,"A2B4FA6DC07A37FB70D3FF11C207E19C167D45B6DB5392E7E759B924DF8CE16DBCDB8EDFF682C38820CC2E54BF6FDABF"),
        ("landmarks-regression-retail-0009.xml",43654,"F551A3F78308205AEE2B921B1127D6A085414BCDD2DBC525C19ACF70E88AA84033DC3F97EC16CD363D4CBA12A461983C"),
        ("landmarks-regression-retail-0009.bin",762464,"EA8AFDD4F0EEC7273B21BD55C439D3255DD476411175675646E75349241FF81E50BF8F30FBCED3F9D683BDC32BFA3DB2"),
        ("face-reidentification-retail-0095.xml",237585,"D5ADADADF98F45459BF740B0D5CB425B029EF81133280D3B4F9D0BA0D565B8E21B834C3D030448B8926D849340A8CA7A"),
        ("face-reidentification-retail-0095.bin",4427256,"953BB75F16D4E7FAA0A19700871E6107726CB83E0E062215A841848335694A1E274C61EFACAB81B4D240D935FE30EFDA"),
    ];

    private static IIntelFaceTensors CreateVerified(string directory,string? runtimeDirectory)
    {
        // Hold read leases until the native reader has finished loading
        // every verified file. A corrupt model must not yield a receipt.
        var leases=new List<FileStream>();
        try
        {
            foreach(var model in Models)
            {
                var stream=new FileStream(Path.Combine(directory,model.Name),FileMode.Open,
                    FileAccess.Read,FileShare.Read);
                leases.Add(stream);
                if(stream.Length!=model.Size||
                    !string.Equals(Convert.ToHexString(SHA384.HashData(stream)),model.Sha384,
                        StringComparison.Ordinal))
                    throw new InvalidDataException("Invalid face model: "+model.Name);
            }
            return new OpenVinoFaceTensors(directory,runtimeDirectory);
        }
        finally { foreach(var stream in leases)stream.Dispose(); }
    }
}
