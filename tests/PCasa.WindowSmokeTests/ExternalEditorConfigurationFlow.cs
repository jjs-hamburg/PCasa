using System.IO;
using System.Reflection;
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
        }
        finally
        {
            if(previous is null)File.Delete(config);
            else File.WriteAllBytes(config,previous);
            Directory.Delete(root,true);
        }
        Console.WriteLine("PASS: independent external editor updates save unavailable executables and exchange paths; launch reports the selected executable.");
    }
}
