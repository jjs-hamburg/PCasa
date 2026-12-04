using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PCasa.App.Services;

// Personal settings even for an all-users installation. The password is
// protected with Windows DPAPI CurrentUser, not a PCasa-wide static key.
internal sealed record CardDavSettings(string Endpoint,string UserName,string ProtectedPassword,
    string AddressBookUri,string AddressBookName)
{
    public bool Enabled {get;init;}=true;
    public int SyncMinutes {get;init;}=15;
    public static bool ValidInterval(int minutes)=>minutes is 0 or 1 or 5 or 10 or 15 or 30 or 60 or 120;
    internal static string ConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PCasa","carddav.json");

    public Uri EndpointUri => ValidateUri(Endpoint);
    public Uri BookUri
    {
        get
        {
            var endpoint=EndpointUri;var book=ValidateUri(AddressBookUri);
            if(!string.Equals(endpoint.Host,book.Host,StringComparison.OrdinalIgnoreCase)||endpoint.Port!=book.Port)
                throw new InvalidDataException("CardDAV address book is outside the configured server.");
            return book;
        }
    }

    // Stable across password changes; distinguishes different accounts
    // and address books without storing credentials in catalog links.
    public string SourceKey => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new[]{BookUri.AbsoluteUri,UserName}))));

    public static Uri ValidateUri(string value)
    {
        if(!Uri.TryCreate(value.Trim(),UriKind.Absolute,out var uri)||
            uri.Scheme!=Uri.UriSchemeHttps||uri.UserInfo.Length!=0||uri.Fragment.Length!=0||
            uri.Query.Length!=0)
            throw new ArgumentException("CardDAV requires an HTTPS URL without embedded credentials or query parameters.");
        return uri;
    }

    public static CardDavSettings Create(string endpoint,string user,string password,CardDavClient.AddressBook book)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        if(user.Contains(':'))throw new ArgumentException("CardDAV username must not contain a colon.");
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        var settings=new CardDavSettings(ValidateUri(endpoint).AbsoluteUri,user.Trim(),
            WindowsUserSecret.Protect(password),book.Uri.AbsoluteUri,book.Name);
        _=settings.BookUri;
        return settings;
    }

    public string ReadPassword()=>WindowsUserSecret.Unprotect(ProtectedPassword);
    public CardDavClient Connect()=>new(EndpointUri,UserName,ReadPassword(),diagnostics:message=>PCasaDiagnostics.WriteMessage("CardDAV.Transport",message));

    // Runtime consumers only see an enabled source; options may still
    // restore encrypted credentials and its stable source key.
    public static CardDavSettings? Load(string? path=null)
    {
        var settings=LoadConfigured(path);
        return settings?.Enabled==true?settings:null;
    }

    public static CardDavSettings? LoadConfigured(string? path=null)
    {
        path??=ConfigPath;
        if(!File.Exists(path))return null;
        var result=JsonSerializer.Deserialize<CardDavSettings>(File.ReadAllText(path))
            ??throw new InvalidDataException("Invalid CardDAV settings.");
        _=result.BookUri;
        if(string.IsNullOrWhiteSpace(result.UserName)||string.IsNullOrWhiteSpace(result.ProtectedPassword))
            throw new InvalidDataException("Incomplete CardDAV settings.");
        if(!ValidInterval(result.SyncMinutes))throw new InvalidDataException("Invalid CardDAV synchronization interval.");
        return result;
    }

    public void Save(string? path=null)
    {
        path??=ConfigPath;
        _=BookUri;
        if(!ValidInterval(SyncMinutes))throw new ArgumentOutOfRangeException(nameof(SyncMinutes));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            // Serialize only the five stored fields, never computed
            // properties or the decrypted password.
            File.WriteAllText(temp,JsonSerializer.Serialize(new
            {
                Endpoint,UserName,ProtectedPassword,AddressBookUri,AddressBookName,SyncMinutes,Enabled
            },new JsonSerializerOptions{WriteIndented=true}));
            File.Move(temp,path,overwrite:true);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }

    public static void Remove(string? path=null)=>File.Delete(path??ConfigPath);
}

internal static class WindowsUserSecret
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Size;public IntPtr Data; }
    private const int NoUi=1;

    [DllImport("crypt32.dll",SetLastError=true,CharSet=CharSet.Unicode,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input,string? description,IntPtr entropy,
        IntPtr reserved,IntPtr prompt,int flags,out Blob output);
    [DllImport("crypt32.dll",SetLastError=true,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input,IntPtr description,IntPtr entropy,
        IntPtr reserved,IntPtr prompt,int flags,out Blob output);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static byte[] Transform(byte[] bytes,bool protect)
    {
        var input=new Blob{Size=bytes.Length,Data=Marshal.AllocHGlobal(Math.Max(1,bytes.Length))};
        Blob output=default;
        try
        {
            Marshal.Copy(bytes,0,input.Data,bytes.Length);
            bool ok=protect
                ? CryptProtectData(ref input,null,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,NoUi,out output)
                : CryptUnprotectData(ref input,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,NoUi,out output);
            if(!ok)throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            var result=new byte[output.Size];
            Marshal.Copy(output.Data,result,0,result.Length);
            return result;
        }
        finally
        {
            for(int i=0;i<input.Size;i++)Marshal.WriteByte(input.Data,i,0);
            Marshal.FreeHGlobal(input.Data);
            if(output.Data!=IntPtr.Zero)
            {
                for(int i=0;i<output.Size;i++)Marshal.WriteByte(output.Data,i,0);
                _=LocalFree(output.Data);
            }
        }
    }

    public static string Protect(string password)
    {
        var bytes=Encoding.UTF8.GetBytes(password);
        try{return Convert.ToBase64String(Transform(bytes,true));}
        finally{CryptographicOperations.ZeroMemory(bytes);}
    }

    public static string Unprotect(string encrypted)
    {
        var bytes=Transform(Convert.FromBase64String(encrypted),false);
        try{return Encoding.UTF8.GetString(bytes);}
        finally{CryptographicOperations.ZeroMemory(bytes);}
    }
}
