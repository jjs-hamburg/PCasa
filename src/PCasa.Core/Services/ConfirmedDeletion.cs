namespace PCasa.App.Services;

// The portable scheduler never depends on a WPF window. The UI supplies
// its explicit confirmation callback; admission consumes the exact result
// once, for the immutable key/type/payload. Recovery uses the journal row,
// not a new token or a second dialog.
internal sealed class ConfirmedDeletion
{
    private readonly string _key,_type,_payload;
    private int _consumed;
    private ConfirmedDeletion(string key,string type,string payload)
        => (_key,_type,_payload)=(key,type,payload);

    internal static bool RequiresConfirmation(string type)
        => type is "gallery-delete-v1" or "folder-filesystem-delete-v1";

    internal static ConfirmedDeletion? Request(string key,string type,string payload,
        string trigger,Func<bool> confirm)
    {
        if(!RequiresConfirmation(type))throw new ArgumentException("Not a deletion recipe.",nameof(type));
        PCasaDiagnostics.WriteMessage("Deletion.Request",$"Key={key}; Type={type}; Trigger={trigger}");
        var approved=confirm();
        PCasaDiagnostics.WriteMessage("Deletion.Confirmation",$"Key={key}; Result={(approved?"Yes":"No")}");
        return approved?new ConfirmedDeletion(key,type,payload):null;
    }

    internal bool Consume(string key,string type,string payload)
        => _key==key&&_type==type&&_payload==payload&&
            Interlocked.Exchange(ref _consumed,1)==0;
}
