using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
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
                    var name=(TextBox)typeof(ExternalEditorsWindow).GetField("_name",flags)!.GetValue(dialog)!;
                    var editedName=name.Text;
                    name.Text=editedName+" test";
                    var saved=(ExternalEditorSettings)typeof(ExternalEditorsWindow)
                        .GetMethod("SaveConfiguration",flags)!.Invoke(dialog,null)!;
                    if(list.SelectedIndex!=index||list.SelectedItem is not ExternalEditorProgram visible||
                        visible.Name!=editedName+" test"||visible.ExecutablePath!=path)
                        throw new Exception("Applying editor fields did not refresh the visible selected entry.");
                    // Keep the existing downstream fixture's program names.
                    name.Text=editedName;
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
            VerifyExternalEditorIcons(droppedExe);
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

            // Minimal synthetic AppsFolder LNK with a typed AppUserModel.ID
            // property, not an ordinary filesystem shortcut.
            const string appId="Example.Editor_123456789abcd!Editor";
            var appText=System.Text.Encoding.Unicode.GetBytes(appId+"\0");
            using(var fixture=new MemoryStream())
            using(var writer=new BinaryWriter(fixture))
            {
                writer.Write(76);writer.Write(new Guid("00021401-0000-0000-c000-000000000046").ToByteArray());
                writer.Write(1);writer.Write(new byte[52]);
                int propertySize=17+appText.Length;
                int storeSize=24+propertySize+4;
                int itemSize=2+storeSize;
                writer.Write((ushort)(20+itemSize+2));
                writer.Write((ushort)20);writer.Write((ushort)0x801f);
                writer.Write(new Guid("4234d49b-0245-4df3-b780-3893943456e1").ToByteArray());
                writer.Write((ushort)itemSize);writer.Write(storeSize);
                writer.Write(new byte[]{49,83,80,83});
                writer.Write(new Guid("9f4c2855-9f79-4b39-a8d0-e1d42de1d5f3").ToByteArray());
                writer.Write(propertySize);writer.Write(5);writer.Write((byte)0);
                writer.Write((ushort)31);writer.Write((ushort)0);writer.Write(appText.Length/2);writer.Write(appText);
                writer.Write(0);writer.Write((ushort)0);
                var appLink=Path.Combine(root,"packaged.lnk");
                File.WriteAllBytes(appLink,fixture.ToArray());
                if(Resolve(appLink)!=@"shell:AppsFolder\"+appId)
                    throw new Exception("Packaged application shortcut did not retain the stable application identity.");
            }
            var extract=typeof(ExternalEditorsWindow).GetMethod("DroppedProgramFile",
                BindingFlags.Static|BindingFlags.NonPublic)!;
            var drag=new DataObject(DataFormats.FileDrop,new[]{linkPath});
            var multiple=new DataObject(DataFormats.FileDrop,new[]{linkPath,droppedExe});
            if((string?)extract.Invoke(null,[drag])!=linkPath||extract.Invoke(null,[multiple]) is not null)
                throw new Exception("Program drop did not accept exactly one shortcut.");
            // Shell (Start menu) drag: real native absolute shortcut PIDL
            // encoded as a child of the desktop, then the virtual file format.
            var shellDrop=typeof(ExternalEditorsWindow).Assembly.GetType("PCasa.App.Services.ExternalProgramShellDrop")!;
            var shellFlags=BindingFlags.Static|BindingFlags.NonPublic;
            var shellResolve=shellDrop.GetMethod("ResolveIdList",shellFlags)!;
            var shellData=MakeShellIdList(linkPath);
            var shellPath=(string?)shellResolve.Invoke(null,[shellData]);
            if (shellPath is null || Resolve(shellPath)!=droppedExe)
                throw new Exception("Shell IDList shortcut was not resolved to its EXE.");
            var invalid=(byte[])shellData.Clone();
            BitConverter.GetBytes(int.MaxValue).CopyTo(invalid,8);
            if(shellResolve.Invoke(null,[invalid]) is not null)
                throw new Exception("Invalid Shell IDList offset was accepted.");
            var virtualDescriptor=new byte[596];
            BitConverter.GetBytes(1).CopyTo(virtualDescriptor,0);
            System.Text.Encoding.Unicode.GetBytes("virtual.lnk").CopyTo(virtualDescriptor,76);
            var virtualDrag=new DataObject();
            virtualDrag.SetData("FileGroupDescriptorW",new MemoryStream(virtualDescriptor));
            virtualDrag.SetData("FileContents",new MemoryStream(File.ReadAllBytes(linkPath)));
            var payload=shellDrop.GetMethod("Capture",shellFlags)!.Invoke(null,[virtualDrag]);
            var virtualExe=(string?)shellDrop.GetMethod("Resolve",shellFlags)!
                .Invoke(null,[payload,new Func<string,string?>(Resolve)]);
            if(virtualExe!=droppedExe)
                throw new Exception("Virtual shortcut content did not resolve to its EXE.");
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
            // Individual format checkboxes preserve legacy aliases until
            // explicitly changed, then store exactly the selected extensions.
            var formatDialog=new ExternalEditorsWindow(second);
            try
            {
                var choices=(Dictionary<string,CheckBox>)typeof(ExternalEditorsWindow)
                    .GetField("_formatChoices",flags)!.GetValue(formatDialog)!;
                if(!choices[".jpg"].IsChecked.GetValueOrDefault() ||
                    choices[".mp4"].IsChecked.GetValueOrDefault() ||
                    choices.ContainsKey(".arw") || choices.ContainsKey(".psd") ||
                    !CatalogMediaFormats.KnownExtensions
                        .Where(ext=>!CatalogMediaFormats.IsRawPath("file"+ext)&&ext!=".psd")
                        .All(choices.ContainsKey))
                    throw new Exception("Format checkboxes do not reflect the supported media and legacy photo filter.");
                var panel=(StackPanel)typeof(ExternalEditorsWindow).GetField("_formatPanel",flags)!.GetValue(formatDialog)!;
                var photo=(CheckBox)typeof(ExternalEditorsWindow).GetField("_photoFormats",flags)!.GetValue(formatDialog)!;
                var video=(CheckBox)typeof(ExternalEditorsWindow).GetField("_videoFormats",flags)!.GetValue(formatDialog)!;
                if(panel.Children.OfType<Expander>().Single().IsExpanded ||
                    photo.IsChecked!=true || video.IsChecked!=false)
                    throw new Exception("Photo/video groups or collapsed format details are incorrect.");
                video.IsChecked=true;
                video.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                if(choices[".mp4"].IsChecked!=true || choices[".jpg"].IsChecked!=true)
                    throw new Exception("Video group did not preserve the photo group.");
                choices[".png"].IsChecked=false;
                choices[".png"].RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                if(photo.IsChecked is not null)
                    throw new Exception("Partial photo selections are not reflected in the group.");
                foreach (var choice in choices)
                    choice.Value.IsChecked=choice.Key is ".jpg" or ".mp4";
                var apply=(Button)typeof(ExternalEditorsWindow).GetField("_applyButton",flags)!.GetValue(formatDialog)!;
                var saving=typeof(ExternalEditorsWindow).GetField("_saving",flags)!;
                formatDialog.Show();
                var oldContext=SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(formatDialog.Dispatcher));
                try { apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
                finally { SynchronizationContext.SetSynchronizationContext(oldContext); }
                var deadline=DateTime.UtcNow.AddSeconds(15);
                while((bool)saving.GetValue(formatDialog)! && DateTime.UtcNow<deadline)
                {
                    var frame=new DispatcherFrame();
                    formatDialog.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle,
                        new Action(()=>frame.Continue=false));
                    Dispatcher.PushFrame(frame);
                    Thread.Sleep(10);
                }
                var applied=ExternalEditorSettings.Load().Programs[0];
                if((bool)saving.GetValue(formatDialog)! || !formatDialog.IsVisible ||
                    formatDialog.SavedSettings is null ||
                    !applied.Matches("file.jpg") || !applied.Matches("file.mp4") ||
                    applied.Matches("file.png") || applied.Matches("file.arw"))
                    throw new Exception("Apply did not keep the dialog open and persist exactly the selected formats.");
                choices[".png"].IsChecked=true; // close without saving this change
            }
            finally { formatDialog.Close(); }
            if(ExternalEditorSettings.Load().Programs[0].Matches("file.png"))
                throw new Exception("Unsaved format changes leaked after Apply.");
            var panorama=new ExternalEditorProgram("Panorama","editor.exe",Panorama:true,MultiEdit:true);
            var panoramaSettings=new ExternalEditorSettings { Programs=[panorama] };
            if(panoramaSettings.ForFile("file.jpg").Count!=0 ||
                panoramaSettings.ForMultiple(["a.jpg","b.jpg"]).Count!=1 ||
                panoramaSettings.ForPanorama().Count!=1)
                throw new Exception("Panorama editor leaked into the single-image workflow or lost batch support.");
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
        Console.WriteLine("PASS: independent program settings, EXE and real Windows shortcut/Shell drops, format checkboxes and Apply.");
    }

    private static void VerifyExternalEditorIcons(string executable)
    {
        const BindingFlags hidden=BindingFlags.Static|BindingFlags.NonPublic;
        var assembly=typeof(MainWindow).Assembly;
        var store=assembly.GetType("PCasa.App.Services.ExternalEditorIconStore")!;
        var package=assembly.GetType("PCasa.App.Services.PackagedExternalProgram")!;
        var normalize=package.GetMethod("Normalize",hidden)!;
        var cachePath=store.GetMethod("CachePath",hidden)!;
        string PathFor(string target)=>(string)cachePath.Invoke(null,[target])!;
        var capture=store.GetMethod("Capture")!;
        var ensure=store.GetMethod("EnsureCaptured")!;
        var load=store.GetMethod("Load")!;
        const string fixture="Example.Editor_123456789abcd!Editor";
        if(PathFor(fixture)!=PathFor(@"shell:AppsFolder\"+fixture)||
            PathFor(fixture)!=PathFor(@"::{4234d49b-0245-4df3-b780-3893943456e1}\"+fixture))
            throw new Exception("Packaged editor aliases do not share the existing icon cache key.");

        void CheckImage(object? value)
        {
            if(value is not System.Windows.Media.Imaging.BitmapSource image||
                image.PixelWidth<=0||image.PixelHeight<=0||!image.IsFrozen)
                throw new Exception("Editor icon was not materialized as a frozen bitmap.");
        }
        void CheckCache(string target)
        {
            var path=PathFor(target);
            var prior=File.Exists(path)?File.ReadAllBytes(path):null;
            var priorStamp=File.Exists(path)?File.GetLastWriteTimeUtc(path):default;
            try
            {
                // Capture on the same worker/apartment as real configuration.
                Task.Run(()=>capture.Invoke(null,[target])).GetAwaiter().GetResult();
                CheckImage(load.Invoke(null,[target]));
                var sentinel=new DateTime(2020,1,1,0,0,0,DateTimeKind.Utc);
                File.SetLastWriteTimeUtc(path,sentinel);
                Task.Run(()=>ensure.Invoke(null,[target])).GetAwaiter().GetResult();
                if(File.GetLastWriteTimeUtc(path)!=sentinel)
                    throw new Exception("Cached editor icon was re-extracted.");
            }
            finally
            {
                if(prior is null)File.Delete(path);
                else{File.WriteAllBytes(path,prior);File.SetLastWriteTimeUtc(path,priorStamp);}
            }
        }
        CheckCache(executable);

        // Always exercise the native image-factory ABI on a real Shell item,
        // even on Server runners without any installed packaged application.
        var shellImage=package.GetMethod("CaptureShellIcon",hidden)!;
        CheckImage(shellImage.Invoke(null,[executable]));

        // Discover a real AUMID from the installed AppsFolder, never assume
        // a particular Store package (e.g. Calculator) is present in CI.
        string? installed=null;
        object? shell=null,folder=null,items=null;
        try
        {
            var type=Type.GetTypeFromProgID("Shell.Application",true)!;
            shell=Activator.CreateInstance(type)!;
            folder=((dynamic)shell).NameSpace("shell:AppsFolder");
            if(folder is not null)
            {
                items=((dynamic)folder).Items();
                int count=((dynamic)items).Count;
                for(int i=0;i<count&&installed is null;i++)
                {
                    object? item=((dynamic)items).Item(i);
                    if(item is null)continue;
                    try
                    {
                        string? id=((dynamic)item).Path as string;
                        installed=(string?)normalize.Invoke(null,[id]);
                        if(installed is null)
                        {
                            id=((dynamic)item).ExtendedProperty("System.AppUserModel.ID") as string;
                            installed=(string?)normalize.Invoke(null,[id]);
                        }
                    }
                    catch(COMException){/* Some virtual entries do not expose this property. */}
                    finally{Marshal.FinalReleaseComObject(item);}
                }
            }
        }
        catch(COMException ex)
        {
            Console.WriteLine("INFO: AppsFolder enumeration unavailable: "+ex.Message);
        }
        finally
        {
            if(items is not null)Marshal.FinalReleaseComObject(items);
            if(folder is not null)Marshal.FinalReleaseComObject(folder);
            if(shell is not null)Marshal.FinalReleaseComObject(shell);
        }
        if(installed is not null)
        {
            Console.WriteLine("Testing installed packaged application icon: "+installed);
            CheckCache(installed);
            Console.WriteLine("PASS: Real packaged application icon and cache: "+installed);
        }
        else Console.WriteLine("INFO: No installed packaged application in AppsFolder; native image factory and stable identity cache keys tested.");
        Console.WriteLine("PASS: EXE icon capture, native Shell bitmap ownership and cached icon reuse.");
    }

    [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern int SHParseDisplayName(string name,IntPtr binding,out IntPtr pidl,uint mask,out uint attributes);
    [DllImport("shell32.dll")]
    private static extern uint ILGetSize(IntPtr pidl);
    private static byte[] MakeShellIdList(string file)
    {
        Marshal.ThrowExceptionForHR(SHParseDisplayName(file,IntPtr.Zero,out var pidl,0,out _));
        try
        {
            int length=checked((int)ILGetSize(pidl));
            var bytes=new byte[14+length];
            BitConverter.GetBytes(1).CopyTo(bytes,0);
            BitConverter.GetBytes(12).CopyTo(bytes,4);
            BitConverter.GetBytes(14).CopyTo(bytes,8);
            // Empty absolute desktop parent at offset 12, absolute item PIDL at 14.
            Marshal.Copy(pidl,bytes,14,length);
            return bytes;
        }
        finally { Marshal.FreeCoTaskMem(pidl); }
    }
}

