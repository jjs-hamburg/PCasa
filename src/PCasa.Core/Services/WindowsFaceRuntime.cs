using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PCasa.App.Services;

// Private, version-pinned runtime. Windows must never silently pick up
// another OpenVINO/oneTBB distribution from PATH or the working directory.
internal static class WindowsFaceRuntime
{
    private static readonly object Gate=new();
    private static string? _directory;
    private static IntPtr _handle;
    private static readonly (string Name,long Size,string Sha256)[] Files=
    [
        ("openvino.dll",15141744,"018190d77f7d06676bde0c9f95e8140bea6810eff401031d1ff5afafe59ec5f7"),
        ("openvino_c.dll",222576,"acdbe8e4ccfe7418a26c2c53f729f34795d87a6a2b553db446243728670ea3f8"),
        ("openvino_intel_cpu_plugin.dll",41650544,"51857251b86a5fd4fe08ca23b44f4a9353ce6eede4705330a9bef1924ca238db"),
        ("openvino_ir_frontend.dll",446832,"5136bdad4f4f0721fd393cae26030501e3b0d2c093193ba05342d75d95c6cd65"),
        ("tbb12.dll",192880,"3fb1ac6b4d5d844c3b238ef129a3fb6190d73afe2558d5176ce2575612fa534e"),
        ("tbbbind_2_5.dll",210800,"b7777673936fc22381bf8c615bf1ffdcf629943e63d47c7975d529d993ca7c11"),
        ("tbbmalloc.dll",110960,"cb9d8a8107b199715d2b9996e21c98b7188d047a69b771964ce6afbf942607d6"),
        ("tbbmalloc_proxy.dll",44400,"d2f47575143098ce3567e132c91fa89a72ea751b3c50991a7b8a857396abdf46"),
    ];
    private static readonly string[] RequiredLoaded=
        ["openvino.dll","openvino_c.dll","openvino_intel_cpu_plugin.dll","openvino_ir_frontend.dll","tbb12.dll"];

    // Existence only: no hashing or loading on application startup.
    public static bool IsPresent(string directory)=>Files.All(f=>File.Exists(Path.Combine(directory,f.Name)));

    public static void Load(string directory)
    {
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException();
        directory=Path.GetFullPath(directory);
        lock(Gate)
        {
            if(_handle!=IntPtr.Zero)
            {
                if(!string.Equals(_directory,directory,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Cannot switch OpenVINO runtime in a running process.");
                return;
            }
            var leases=new List<FileStream>();
            try
            {
                foreach(var f in Files)
                {
                    var path=Path.Combine(directory,f.Name);
                    var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                    leases.Add(stream);
                    if(stream.Length!=f.Size||!Convert.ToHexString(SHA256.HashData(stream)).Equals(f.Sha256,StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Invalid OpenVINO native component: "+f.Name);
                }
                CheckModules(directory,false);
                var handle=NativeLibrary.Load(Path.Combine(directory,"openvino_c.dll"),
                    typeof(WindowsFaceRuntime).Assembly,
                    DllImportSearchPath.UseDllDirectoryForDependencies|DllImportSearchPath.SafeDirectories);
                _directory=directory;_handle=handle;
                // Keep the handle for the entire process, since P/Invoke
                // caches entry points. No global PATH or DLL directory changes.
                NativeLibrary.SetDllImportResolver(typeof(WindowsFaceRuntime).Assembly,
                    (name,_,_)=>name=="openvino_c"?_handle:IntPtr.Zero);
                CheckModules(directory,false);
            }
            finally{foreach(var stream in leases)stream.Dispose();}
        }
    }

    private static void CheckModules(string directory,bool requireCore)
    {
        using var process=Process.GetCurrentProcess();
        var found=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(ProcessModule module in process.Modules)
        {
            if(!Files.Any(f=>f.Name.Equals(module.ModuleName,StringComparison.OrdinalIgnoreCase)))continue;
            var expected=Path.GetFullPath(Path.Combine(directory,module.ModuleName));
            if(!expected.Equals(Path.GetFullPath(module.FileName),StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unexpected loaded OpenVINO component: "+module.ModuleName);
            found.Add(module.ModuleName);
        }
        if(requireCore&&RequiredLoaded.Any(name=>!found.Contains(name)))
            throw new InvalidOperationException("OpenVINO did not load the expected CPU/IR runtime.");
    }

    public static void VerifyLoaded()
    {
        lock(Gate)
        {
            if(_directory is null)throw new InvalidOperationException("OpenVINO runtime not initialized.");
            CheckModules(_directory,true);
        }
    }
}
