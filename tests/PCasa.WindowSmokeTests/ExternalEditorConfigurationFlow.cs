using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using PCasa.App;
using PCasa.App.Services;

internal static class ExternalEditorConfigurationFlow
{
    internal static void Run()
    {
        var config=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PCasa","external-editors.json");
        var previous=File.Exists(config)?File.ReadAllBytes(config):null;
        var root=Path.Combine(Path.GetTempPath(),"pcasa-editor-config-"+Guid.NewGuid().ToString("N"));
        var oldVis=Path.Combine(root,"formvis","1","formvis.exe");
        var newVis=Path.Combine(root,"formvis","2","formvis.exe");
        var oldLit=Path.Combine(root,"formlit","1","formlit.exe");
        var newLit=Path.Combine(root,"formlit","2","formlit.exe");
        var exchange=Path.Combine(root,"unavailable-exchange");
        Directory.CreateDirectory(root);
        try
        {
            var original=new ExternalEditorSettings
            {
                Programs=[new ExternalEditorProgram("FormVis",oldVis),
                    new ExternalEditorProgram("FormLit",oldLit,ExchangeDirectory:exchange)]
            };
            const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
            ExternalEditorSettings Change(ExternalEditorSettings settings,int index,string path)
            {
                var dialog=new ExternalEditorsWindow(settings);
                try
                {
                    var list=(ListBox)typeof(ExternalEditorsWindow).GetField("_list",flags)!.GetValue(dialog)!;
                    list.SelectedIndex=index;
                    var field=(TextBox)typeof(ExternalEditorsWindow).GetField("_exe",flags)!.GetValue(dialog)!;
                    field.Text=path;
                    return (ExternalEditorSettings)typeof(ExternalEditorsWindow)
                        .GetMethod("SaveConfiguration",flags)!.Invoke(dialog,null)!;
                }
                finally{dialog.Close();}
            }
            // Updating either path must work even when neither EXE exists.
            var vis=Change(original,0,newVis);
            var first=ExternalEditorSettings.Load();
            if(!first.Programs.SequenceEqual(vis.Programs)||
                first.Programs[0].ExecutablePath!=newVis||first.Programs[1]!=original.Programs[1])
                throw new Exception("FormVis update altered or was blocked by the unavailable FormLit definition.");
            var lit=Change(first,1,newLit);
            var second=ExternalEditorSettings.Load();
            if(!second.Programs.SequenceEqual(lit.Programs)||
                second.Programs[0].ExecutablePath!=newVis||
                second.Programs[1].ExecutablePath!=newLit||
                second.Programs[1].ExchangeDirectory!=exchange||
                File.Exists(newVis)||File.Exists(newLit)||Directory.Exists(exchange))
                throw new Exception("Independent configuration did not retain both updated offline paths.");
            var launch=typeof(MainWindow).GetMethod("LaunchConfiguredExternalEditor",
                BindingFlags.NonPublic|BindingFlags.Static)!;
            try
            {
                launch.Invoke(null,[new System.Diagnostics.ProcessStartInfo{FileName=newLit}]);
                throw new Exception("A missing configured editor was launched.");
            }
            catch(TargetInvocationException ex)
                when(ex.InnerException is FileNotFoundException missing&&missing.FileName==newLit)
            {
                // Missing-file error belongs solely to the requested editor.
            }

            // Use a real Windows .lnk (created but never launched). The
            // shortcut's arguments must not be copied into the program path.
            var droppedExe=Path.Combine(root,"dropped program.exe");
            File.Copy(Environment.ProcessPath!,droppedExe);
            var invalidFile=Path.Combine(root,"not a program.txt");
            File.WriteAllText(invalidFile,"not executable");
            string linkPath=Path.Combine(root,"program shortcut.lnk");
            string invalidLink=Path.Combine(root,"invalid shortcut.lnk");
            var shellType=Type.GetTypeFromProgID("WScript.Shell",throwOnError:true)!;
            object shell=Activator.CreateInstance(shellType)!;
            try
            {
                void CreateLink(string link,string target)
                {
                    object shortcut=((dynamic)shell).CreateShortcut(link);
                    try
                    {
                        ((dynamic)shortcut).TargetPath=target;
                        ((dynamic)shortcut).Arguments="--not-part-of-the-program-path";
                        ((dynamic)shortcut).Save();
                    }
                    finally { Marshal.FinalReleaseComObject(shortcut); }
                }
                CreateLink(linkPath,droppedExe);
                CreateLink(invalidLink,invalidFile);
            }
            finally { Marshal.FinalReleaseComObject(shell); }

            var resolve=typeof(ExternalEditorsWindow).GetMethod("ResolveDroppedProgram",
                BindingFlags.Static|BindingFlags.NonPublic)!;
            string? Resolve(string path)=>(string?)resolve.Invoke(null,[path]);
            // Same worker/apartment as a real program drop.
            if(Task.Run(()=>Resolve(droppedExe)).GetAwaiter().GetResult()!=droppedExe||
                Task.Run(()=>Resolve(linkPath)).GetAwaiter().GetResult()!=droppedExe||
                Task.Run(()=>Resolve(invalidLink)).GetAwaiter().GetResult() is not null||
                Resolve(invalidFile) is not null||Resolve(newLit) is not null)
                throw new Exception("Program drop did not resolve a real executable/shortcut or reject an invalid target.");

            var extract=typeof(ExternalEditorsWindow).GetMethod("DroppedProgramFile",
                BindingFlags.Static|BindingFlags.NonPublic)!;
            var drag=new DataObject(DataFormats.FileDrop,new[]{linkPath});
            var multiple=new DataObject(DataFormats.FileDrop,new[]{linkPath,droppedExe});
            if((string?)extract.Invoke(null,[drag])!=linkPath||extract.Invoke(null,[multiple]) is not null)
                throw new Exception("Program drop did not accept exactly one shortcut.");
            var dropDialog=new ExternalEditorsWindow(second);
            try
            {
                var dropZone=(Border)typeof(ExternalEditorsWindow).GetField("_programDropZone",flags)!.GetValue(dropDialog)!;
                if(!dropZone.AllowDrop||dropZone.MinHeight<=0||dropZone.Child is not Grid)
                    throw new Exception("External program drop area is not present.");
                var list=(ListBox)typeof(ExternalEditorsWindow).GetField("_list",flags)!.GetValue(dropDialog)!;
                list.SelectedIndex=1;
                typeof(ExternalEditorsWindow).GetMethod("ApplyDroppedProgram",flags)!.Invoke(dropDialog,[droppedExe]);
                var configured=(ExternalEditorSettings)typeof(ExternalEditorsWindow)
                    .GetMethod("SaveConfiguration",flags)!.Invoke(dropDialog,null)!;
                if(configured.Programs[0]!=second.Programs[0]||
                    configured.Programs[1]!=(second.Programs[1] with {ExecutablePath=droppedExe}))
                    throw new Exception("Dropping an executable changed other program settings.");
            }
            finally { dropDialog.Close(); }
            var emptyDialog=new ExternalEditorsWindow(new ExternalEditorSettings());
            try
            {
                typeof(ExternalEditorsWindow).GetMethod("ApplyDroppedProgram",flags)!.Invoke(emptyDialog,[droppedExe]);
                var field=(TextBox)typeof(ExternalEditorsWindow).GetField("_exe",flags)!.GetValue(emptyDialog)!;
                var list=(ListBox)typeof(ExternalEditorsWindow).GetField("_list",flags)!.GetValue(emptyDialog)!;
                if(field.Text!=droppedExe||list.Items.Count!=1)
                    throw new Exception("Empty program list cannot accept its first executable.");
            }
            finally { emptyDialog.Close(); }
        }
        finally
        {
            if(previous is null)File.Delete(config);
            else File.WriteAllBytes(config,previous);
            Directory.Delete(root,true);
        }
        Console.WriteLine("PASS: independent program settings, EXE and real Windows shortcut drops; invalid targets rejected.");
    }
}
