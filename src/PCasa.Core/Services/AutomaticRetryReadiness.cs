namespace PCasa.App.Services;

// Session-local eligibility, not another queue. Durable receipts remain
// authoritative; a restart may revalidate once. The existing monitor
// cadence wakes deferred work; no independent timer or background worker.
internal sealed class AutomaticRetryReadiness(TimeSpan interval,Func<DateTimeOffset>? clock=null)
{
    private readonly Dictionary<string,DateTimeOffset> _due=new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTimeOffset> _now=clock??(()=>DateTimeOffset.UtcNow);

    internal void Defer(string key)=>_due[key]=_now()+interval;
    internal bool IsDeferred(string key)
    {
        if(!_due.TryGetValue(key,out var due))return false;
        if(_now()<due)return true;
        _due.Remove(key);
        return false;
    }
    internal void Clear(string key)=>_due.Remove(key);
    internal void Reset()=>_due.Clear();
}
