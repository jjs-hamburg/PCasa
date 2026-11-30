using PCasa.App.Services;

internal static class CardDavVCardTests
{
    private static void Check(bool condition,string message)
    {
        if(!condition)throw new Exception("vCard: "+message);
    }

    public static void Run()
    {
        const string raw="BEGIN:VCARD\r\nVERSION:3.0\r\nUID:id1\r\nFN:Anna Meyer\r\nN:Meyer;Anna;Maria;Dr.;III\r\nitem1.EMAIL;TYPE=HOME:anna@example.org\r\nitem1.X-ABLabel:Home\r\nTEL;TYPE=WORK:123\r\nPHOTO;ENCODING=b:abcd\r\n efgh\r\nX-UNKNOWN;X-PARAM=\"a:b\":value\r\nEND:VCARD\r\n";
        var card=CardDavVCard.Parse(raw);
        Check(card.Edit(new Dictionary<int,string>())==raw,"unchanged roundtrip");
        var fn=card.Fields.Single(f=>f.Name=="FN");
        var email=card.Fields.Single(f=>f.Name=="EMAIL");
        var edited=card.Edit(new Dictionary<int,string>{{fn.Index,"Anna, Müller"},{email.Index,"new@example.org"}},
            "Anna","Müller",newPhone:"456");
        Check(edited.Contains("N:Müller;Anna;Maria;Dr.;III\r\n")&&edited.Contains("FN:Anna\\, Müller\r\n")&&
            edited.Contains("item1.EMAIL;TYPE=HOME:new@example.org\r\n")&&
            edited.Contains("PHOTO;ENCODING=b:abcd\r\n efgh\r\n")&&
            edited.Contains("X-UNKNOWN;X-PARAM=\"a:b\":value\r\n")&&edited.Contains("item1.X-ABLabel:Home\r\n"),
            "only explicitly changed properties reconstructed");
        Check(CardDavVCard.Parse(edited).Uid=="id1","stable UID");
        var created=CardDavVCard.Parse(CardDavVCard.Create("Jörg "+new string('ä',80),"Jörg","Müller","a@b.c","123"));
        Check(created.NameParts==("Jörg","Müller")&&created.DisplayName.EndsWith(new string('ä',80))&&
            !string.IsNullOrWhiteSpace(created.Uid),"UTF8 folding and new UID");
    }
}
