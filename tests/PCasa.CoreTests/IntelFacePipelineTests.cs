using PCasa.App.Services;

internal static class IntelFacePipelineTests
{
    public static void Run()
    {
        var tensors=new Stub();
        int factoryCalls=0;
        using var lazy=new LazyFaceTensors(()=>{factoryCalls++;return tensors;});
        var pipeline=new IntelFacePipeline(lazy);
        if(lazy.IsInitialized||factoryCalls!=0)
            throw new Exception("Face runtime loaded before first inference.");
        var rgb=Enumerable.Range(0,16).SelectMany(_=>new byte[]{10,20,30}).ToArray();
        var result=pipeline.Analyze(rgb,4,4);
        if(!lazy.IsInitialized||factoryCalls!=1)
            throw new Exception("Face runtime initialization missing.");
        if(result.Observations.Count!=1||result.Observations[0].Embedding.Count!=256||
            Math.Abs(result.Observations[0].Embedding[0]-0.6f)>0.00001||
            result.PixelFingerprint.Length!=32||tensors.LandmarkCalls!=1||
            tensors.EmbeddingCalls!=1||result.Observations[0].X!=0)
            throw new Exception("Intel face pipeline regression.");
        if(!pipeline.Analyze(rgb,4,4).PixelFingerprint.SequenceEqual(result.PixelFingerprint))
            throw new Exception("Pixel identity not deterministic.");
        tensors.Empty=true;
        if(pipeline.Analyze(rgb,4,4).Observations.Count!=0)
            throw new Exception("Zero-face detector result.");
        if(factoryCalls!=1)throw new Exception("Face runtime recreated per photo.");
        using var unused=new LazyFaceTensors(()=>throw new Exception("Unused runtime must not load."));
        unused.Dispose();
        // 800x600 overview must be padded, never squashed. The two
        // overlapping square crops detect exactly the same physical face.
        var tiled=new TileStub();
        var wide=Enumerable.Repeat((byte)127,800*600*3).ToArray();
        var recovered=new IntelFacePipeline(tiled).Analyze(wide,800,600);
        if(tiled.DetectorCalls<=1||recovered.Observations.Count!=1||
            Math.Abs(recovered.Observations[0].X-255.0/800)>.0001||
            Math.Abs(recovered.Observations[0].Y-100.0/600)>.0001||
            Math.Abs(recovered.Observations[0].Width-60.0/800)>.0001||
            Math.Abs(recovered.Observations[0].Height-70.0/600)>.0001)
            throw new Exception("Overlapping square detection must recover and deduplicate the same original face.");
    }

    private sealed class TileStub:IIntelFaceTensors
    {
        public int DetectorCalls;
        public float[] Detect(float[] input)
        {
            int call=++DetectorCalls;
            var output=new float[1400];output[0]=-1;
            if(call==1)
            {
                if(input[0]!=0||Math.Abs(input[150*300+150]-127)>0.001)
                    throw new Exception("Rectangular detector input must preserve proportions.");
                return output;
            }
            // Tile side = .58 * 600 = 348; the next horizontal tile
            // begins at (800-348)/2 = 226. Both contain the same face.
            if(call is not (2 or 3))return output;
            double left=call==2?0:226;
            output[0]=0;output[1]=1;output[2]=.9f;
            output[3]=(float)((255-left)/348);output[4]=100f/348;
            output[5]=(float)((315-left)/348);output[6]=170f/348;
            output[7]=-1;
            return output;
        }
        public float[] Landmarks(float[] input)=>new Stub().Landmarks(input);
        public float[] Embed(float[] input){var output=new float[256];output[0]=1;return output;}
    }

    // Dedicated CI entry point: missing runtime or models is a test failure,
    // not a silent skip. Run all three native networks independently and
    // then use the same managed pipeline as the application.
    public static void RunNative()
    {
        var nativeDirectory=Environment.GetEnvironmentVariable("PCASA_FACE_MODEL_TEST_DIR");
        if(string.IsNullOrWhiteSpace(nativeDirectory)||!Directory.Exists(nativeDirectory))
            throw new InvalidOperationException("PCASA_FACE_MODEL_TEST_DIR is required.");
        var runtimeDirectory=Environment.GetEnvironmentVariable("PCASA_FACE_RUNTIME_TEST_DIR");
        if(OperatingSystem.IsWindows()&&string.IsNullOrWhiteSpace(runtimeDirectory))
            throw new InvalidOperationException("PCASA_FACE_RUNTIME_TEST_DIR is required.");
        Console.WriteLine("Initializing verified native face runtime.");
        using var native=new LazyFaceTensors(nativeDirectory,runtimeDirectory);
        if(native.IsInitialized)throw new Exception("Native runtime must be lazy.");
        var detector=native.Detect(new float[3*300*300]);
        Console.WriteLine("Native detector passed.");
        var landmarks=native.Landmarks(new float[3*48*48]);
        Console.WriteLine("Native landmarks passed.");
        var embedding=native.Embed(new float[3*128*128]);
        if(detector.Length!=1400||landmarks.Length!=10||embedding.Length!=256||
            detector.Any(v=>!float.IsFinite(v))||landmarks.Any(v=>!float.IsFinite(v))||
            embedding.Any(v=>!float.IsFinite(v))||embedding.All(v=>v==0))
            throw new Exception("OpenVINO native output contract.");
        var pixels=new byte[300*300*3];
        Array.Fill(pixels,(byte)127);
        var pipeline=new IntelFacePipeline(native);
        var result=pipeline.Analyze(pixels,300,300);
        if(result.PixelFingerprint.Length!=32||result.ModelKey!=IntelFacePipeline.ModelKey)
            throw new Exception("Native pipeline result.");
        // Repeated calls and a new runtime instance must be safe.
        if(!pipeline.Analyze(pixels,300,300).PixelFingerprint.SequenceEqual(result.PixelFingerprint))
            throw new Exception("Native pixel identity.");
        if(OperatingSystem.IsWindows() &&
            Environment.GetEnvironmentVariable("PCASA_FACE_RUNTIME_TEST_DIR") is { Length: > 0 } runtime)
        {
            using var process=System.Diagnostics.Process.GetCurrentProcess();
            var required=new[]{"openvino_c.dll","openvino.dll","openvino_intel_cpu_plugin.dll","openvino_ir_frontend.dll","tbb12.dll"};
            foreach(var moduleName in required)
            {
                var module=process.Modules.Cast<System.Diagnostics.ProcessModule>()
                    .SingleOrDefault(m=>string.Equals(m.ModuleName,moduleName,StringComparison.OrdinalIgnoreCase));
                var expected=Path.GetFullPath(Path.Combine(runtime,moduleName));
                if(module is null||!string.Equals(Path.GetFullPath(module.FileName),expected,StringComparison.OrdinalIgnoreCase))
                    throw new Exception($"Wrong native runtime module {moduleName}: {module?.FileName}");
            }
        }
    }

    private sealed class Stub : IIntelFaceTensors
    {
        public bool Empty;
        public int LandmarkCalls,EmbeddingCalls;
        public float[] Detect(float[] input)
        {
            if(input.Length!=270000||input[0]!=30||input[90000]!=20||input[180000]!=10)
                throw new Exception("Detector BGR NCHW contract.");
            var output=new float[1400];
            if(Empty){output[0]=-1;return output;}
            output[1]=1;output[2]=0.9f;output[5]=1;output[6]=1;output[7]=-1;
            return output;
        }
        public float[] Landmarks(float[] input)
        {
            LandmarkCalls++;
            if(input.Length!=3*48*48)throw new Exception("Landmark input.");
            return new float[]{0.31556875f,0.4615741f,0.6826229f,0.4615741f,
                0.5002625f,0.6405054f,0.349471875f,0.82469196f,0.65343646f,0.82469196f};
        }
        public float[] Embed(float[] input)
        {
            EmbeddingCalls++;
            if(input.Length!=3*128*128||Math.Abs(input[64*128+64]-30)>0.001)
                throw new Exception("Aligned embedding input.");
            var output=new float[256];output[0]=3;output[1]=4;
            return output;
        }
    }
}
