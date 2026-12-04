using System.IO;
using System.Reflection;
using PCasa.App;
using PCasa.App.Services;

internal static class CardDavSettingsFlow
{
    public static void Run()
    {
        var type=typeof(MainWindow).Assembly.GetType("PCasa.App.Services.CardDavSettings")!;
        var endpoint="https://contacts.example/dav/";
        var book=new CardDavClient.AddressBook(new Uri("https://contacts.example/books/main/"),"Main");
        var password="Test-"+Guid.NewGuid().ToString("N")+"-ä";
        var folder=Path.Combine(Path.GetTempPath(),"pcasa-carddav-"+Guid.NewGuid().ToString("N"));
        var path=Path.Combine(folder,"carddav.json");
        try
        {
            object Create(string secret)=>type.GetMethod("Create")!.Invoke(null,new object[]{endpoint,"test",secret,book})!;
            var settings=Create(password);
            type.GetMethod("Save")!.Invoke(settings,new object[]{path});
            var json=File.ReadAllText(path);
            if(json.Contains(password,StringComparison.Ordinal)||!json.Contains("ProtectedPassword",StringComparison.Ordinal))
                throw new Exception("CardDAV persisted a plaintext password.");
            var restored=type.GetMethod("Load")!.Invoke(null,new object[]{path})!;
            if((string?)type.GetMethod("ReadPassword")!.Invoke(restored,null)!=password)
                throw new Exception("CardDAV DPAPI roundtrip failed.");
            var interval=type.GetProperty("SyncMinutes")!;
            if((int)interval.GetValue(restored)!=15)throw new Exception("Default interval missing.");
            interval.SetValue(restored,0);
            type.GetMethod("Save")!.Invoke(restored,new object[]{path});
            if((int)interval.GetValue(type.GetMethod("Load")!.Invoke(null,new object[]{path}))!=0)
                throw new Exception("Disabled interval did not persist.");
            var key=type.GetProperty("SourceKey")!;
            if(!Equals(key.GetValue(settings),key.GetValue(Create(password+"changed"))))
                throw new Exception("CardDAV identity changed after a password change.");
            var enabled=type.GetProperty("Enabled")!;
            enabled.SetValue(restored,false);
            type.GetMethod("Save")!.Invoke(restored,new object[]{path});
            if(type.GetMethod("Load")!.Invoke(null,new object[]{path}) is not null)
                throw new Exception("Disabled CardDAV is still active.");
            var disabled=type.GetMethod("LoadConfigured")!.Invoke(null,new object[]{path})!;
            if((bool)enabled.GetValue(disabled)!||!Equals(key.GetValue(disabled),key.GetValue(settings))||
                (string?)type.GetMethod("ReadPassword")!.Invoke(disabled,null)!=password)
                throw new Exception("Disabling CardDAV discarded credentials or source identity.");
            enabled.SetValue(disabled,true);type.GetMethod("Save")!.Invoke(disabled,new object[]{path});
            if(!Equals(key.GetValue(type.GetMethod("Load")!.Invoke(null,new object[]{path})),key.GetValue(settings)))
                throw new Exception("Re-enabled CardDAV lost source identity.");
            type.GetMethod("Remove")!.Invoke(null,new object[]{path});
            if(File.Exists(path))throw new Exception("CardDAV credentials were not removed.");
            Console.WriteLine("PASS: User-bound DPAPI CardDAV credentials, atomic settings and stable source identity.");
        }
        finally{if(Directory.Exists(folder))Directory.Delete(folder,true);}
    }
}
