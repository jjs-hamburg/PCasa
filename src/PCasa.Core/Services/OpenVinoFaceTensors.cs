using System.Runtime.InteropServices;

namespace PCasa.App.Services;

// Thin direct binding to the official OpenVINO C ABI (2025.4). The host
// supplies the native runtime and the six verified model files. No network
// access, automatic package loading, Python or third-party .NET binding.
public sealed class OpenVinoFaceTensors : IIntelFaceTensors, IDisposable
{
    private readonly object _gate=new();
    private IntPtr _core;
    private readonly Session[] _sessions=new Session[3];
    private bool _disposed;

    public OpenVinoFaceTensors(string modelDirectory,string? runtimeDirectory=null)
    {
        if(OperatingSystem.IsWindows())
            WindowsFaceRuntime.Load(runtimeDirectory??Path.Combine(AppContext.BaseDirectory,"face-runtime"));
        try
        {
            Check(Native.ov_core_create(out _core),"create core");
            _sessions[0]=new Session(_core,modelDirectory,IntelFacePipeline.DetectionModel,300,1400);
            _sessions[1]=new Session(_core,modelDirectory,IntelFacePipeline.LandmarkModel,48,10);
            _sessions[2]=new Session(_core,modelDirectory,IntelFacePipeline.EmbeddingModel,128,256);
            if(OperatingSystem.IsWindows())WindowsFaceRuntime.VerifyLoaded();
        }
        catch { Dispose(); throw; }
    }

    public float[] Detect(float[] input)=>Run(0,input);
    public float[] Landmarks(float[] input)=>Run(1,input);
    public float[] Embed(float[] input)=>Run(2,input);
    private float[] Run(int index,float[] input)
    {
        lock(_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed,this);
            return _sessions[index].Run(input);
        }
    }

    public void Dispose()
    {
        lock(_gate)
        {
            if(_disposed)return;
            _disposed=true;
            foreach(var session in _sessions) session?.Dispose();
            if(_core!=IntPtr.Zero){Native.ov_core_free(_core);_core=IntPtr.Zero;}
        }
    }

    private static void Check(int status,string operation)
    {
        if(status!=0) throw new InvalidOperationException($"OpenVINO {operation}: status {status}");
    }

    private sealed class Session : IDisposable
    {
        private IntPtr _compiled,_request;
        private readonly int _size,_outputs;
        public Session(IntPtr core,string directory,string name,int size,int outputs)
        {
            _size=size;_outputs=outputs;
            IntPtr model=IntPtr.Zero;
            try
            {
                Check(Native.ov_core_read_model(core,Path.Combine(directory,name+".xml"),
                    Path.Combine(directory,name+".bin"),out model),"read "+name);
                // No variadic properties are passed; CPU is the first backend.
                Check(Native.ov_core_compile_model(core,model,"CPU",0,out _compiled),"compile "+name);
                Check(Native.ov_compiled_model_create_infer_request(_compiled,out _request),"create request");
            }
            catch { Dispose(); throw; }
            finally { if(model!=IntPtr.Zero)Native.ov_model_free(model); }
        }

        public float[] Run(float[] input)
        {
            if(input.Length!=3*_size*_size)throw new ArgumentException("Invalid input tensor.");
            IntPtr tensor=IntPtr.Zero,output=IntPtr.Zero;
            try
            {
                Check(Native.ov_infer_request_get_input_tensor(_request,out tensor),"input tensor");
                Validate(tensor,input.Length,new long[]{1,3,_size,_size});
                Check(Native.ov_tensor_data(tensor,out var data),"input data");
                Marshal.Copy(input,0,data,input.Length);
                Check(Native.ov_infer_request_infer(_request),"inference");
                Check(Native.ov_infer_request_get_output_tensor(_request,out output),"output tensor");
                Validate(output,_outputs,null);
                Check(Native.ov_tensor_data(output,out data),"output data");
                var result=new float[_outputs];
                Marshal.Copy(data,result,0,result.Length);
                return result;
            }
            finally
            {
                if(output!=IntPtr.Zero)Native.ov_tensor_free(output);
                if(tensor!=IntPtr.Zero)Native.ov_tensor_free(tensor);
            }
        }

        private static void Validate(IntPtr tensor,int size,long[]? expectedShape)
        {
            Check(Native.ov_tensor_get_element_type(tensor,out int type),"tensor type");
            Check(Native.ov_tensor_get_size(tensor,out nuint count),"tensor size");
            if(type!=4||count!=(nuint)size)throw new InvalidDataException("OpenVINO tensor is not expected FP32.");
            if(expectedShape is null)return;
            Check(Native.ov_tensor_get_shape(tensor,out var shape),"tensor shape");
            try
            {
                if(shape.Rank!=expectedShape.Length)throw new InvalidDataException("OpenVINO input rank.");
                var dimensions=new long[expectedShape.Length];
                Marshal.Copy(shape.Dimensions,dimensions,0,dimensions.Length);
                if(!dimensions.SequenceEqual(expectedShape))throw new InvalidDataException("OpenVINO input dimensions.");
            }
            finally { Native.ov_shape_free(ref shape); }
        }

        public void Dispose()
        {
            if(_request!=IntPtr.Zero){Native.ov_infer_request_free(_request);_request=IntPtr.Zero;}
            if(_compiled!=IntPtr.Zero){Native.ov_compiled_model_free(_compiled);_compiled=IntPtr.Zero;}
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Shape { public long Rank; public IntPtr Dimensions; }
    private static class Native
    {
        private const string Library="openvino_c";
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern int ov_core_create(out IntPtr core);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void ov_core_free(IntPtr core);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern int ov_core_read_model(IntPtr core,[MarshalAs(UnmanagedType.LPUTF8Str)] string xml,[MarshalAs(UnmanagedType.LPUTF8Str)] string bin,out IntPtr model);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void ov_model_free(IntPtr model);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern int ov_core_compile_model(IntPtr core,IntPtr model,[MarshalAs(UnmanagedType.LPUTF8Str)] string device,nuint propertyCount,out IntPtr compiled);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void ov_compiled_model_free(IntPtr compiled);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern int ov_compiled_model_create_infer_request(IntPtr compiled,out IntPtr request);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void ov_infer_request_free(IntPtr request);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern int ov_infer_request_get_input_tensor(IntPtr request,out IntPtr tensor);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern int ov_infer_request_get_output_tensor(IntPtr request,out IntPtr tensor);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern int ov_infer_request_infer(IntPtr request);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern int ov_tensor_get_element_type(IntPtr tensor,out int type);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern int ov_tensor_get_size(IntPtr tensor,out nuint count);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern int ov_tensor_get_shape(IntPtr tensor,out Shape shape);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern int ov_shape_free(ref Shape shape);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern int ov_tensor_data(IntPtr tensor,out IntPtr data);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void ov_tensor_free(IntPtr tensor);
    }
}
