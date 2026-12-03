using PCasa.App.Services;

namespace PCasa.App;

// The catalog selection owns the overview and photos. The GEDCOM focus
// belongs to a separate, source-scoped navigation session.
internal sealed class GedcomNavigationFocus
{
    private long? _owner;
    private string? _source,_root;
    private GedcomDocument? _document;
    private GedcomDocument.Person? _focus;

    public void Clear()
    {
        _owner=null;_source=_root=null;_document=null;_focus=null;
    }

    public void OwnerChanged(long? owner)
    {
        if(_owner!=owner)Clear();
    }

    public GedcomDocument.Person? Resolve(long owner,string source,string root,GedcomDocument document)
    {
        if(_owner!=owner||_source!=source||_root!=root)Clear();
        // XREFs are valid only in the same parsed export. Across exports,
        // follow an unambiguous persistent identity or fall back to root.
        var focus=ReferenceEquals(_document,document)?_focus:
            _focus is not null&&_document?.Find(_focus.ExternalId)==_focus
                ?document.Find(_focus.ExternalId):null;
        focus??=document.Find(root);
        _owner=owner;_source=source;_root=root;_document=document;_focus=focus;
        return focus;
    }

    public bool Navigate(GedcomDocument document,GedcomDocument.Person person)
    {
        if(!ReferenceEquals(_document,document)||_focus is null||_focus.Xref==person.Xref)return false;
        // Cards originate from this exact parsed document. Ambiguous
        // external IDs may still be browsed, but cannot create PCasa links.
        _focus=person;
        return true;
    }
}
