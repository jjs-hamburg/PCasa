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
            var key=type.GetProperty("SourceKey")!;
            if(!Equals(key.GetValue(settings),key.GetValue(Create(password+"changed"))))
                throw new Exception("CardDAV identity changed after a password change.");
            type.GetMethod("Remove")!.Invoke(null,new object[]{path});
            if(File.Exists(path))throw new Exception("CardDAV credentials were not removed.");
            Console.WriteLine("PASS: User-bound DPAPI CardDAV credentials, atomic settings and stable source identity.");
        }
        finally{if(Directory.Exists(folder))Directory.Delete(folder,true);}
    }
}
