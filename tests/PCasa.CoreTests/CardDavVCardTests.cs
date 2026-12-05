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
        var addressRaw=raw.Replace("END:VCARD",@"ADR;TYPE=HOME:;;Example\; Street 36;Hamburg;;21029;Germany"+"\r\nORG:Example;Research;;\r\nEND:VCARD");
        var address=CardDavVCard.Parse(addressRaw);
        var field=address.Fields.Single(f=>f.Name=="ADR");
        Check(address.DisplayValue(field,"de")=="Example; Street 36\n21029 Hamburg\nGermany"&&
            address.DisplayValue(field,"en")=="Example; Street 36\n21029 Hamburg\nGermany","structured German address in either language, escaped punctuation");
        Check(address.DisplayValue(address.Fields.Single(f=>f.Name=="ORG"),"en")=="Example\nResearch","empty organisation components hidden");
        Check(address.Edit(new Dictionary<int,string>())==addressRaw,"display formatting does not rewrite vCard");
        var baseline=address.ContactFields();
        var local=new Dictionary<string,ContactValue[]>(baseline);ContactProfile.SetScalar(local,"BDAY","2000-01-02");
        var remote=new Dictionary<string,ContactValue[]>(baseline);remote["TEL"]=new[]{new ContactValue("TEL;TYPE=WORK",new[]{"987"})};
        var merge=ContactProfile.Merge(local,baseline,remote,false);
        Check(merge.Conflicts.Length==0&&merge.Upload.ContainsKey("BDAY")&&ContactProfile.Scalar(merge.Local,"TEL")=="987","Independent field changes merge");
        var conflicted=new Dictionary<string,ContactValue[]>(remote);ContactProfile.SetScalar(conflicted,"BDAY","2000-01-03");
        ContactProfile.SetScalar(local,"NOTE","Local note");
        var conflict=ContactProfile.Merge(local,baseline,conflicted,false);
        Check(conflict.Conflicts.SequenceEqual(new[]{"BDAY"})&&conflict.Upload.ContainsKey("NOTE"),"Conflict does not block unrelated fields");
        var structured=address.ApplyContactFields(new Dictionary<string,ContactValue[]>{{"ADR",new[]{new ContactValue("ADR;TYPE=HOME",new[]{"","","New; Street","Hamburg","","21029","Germany"})}},{"BDAY",new[]{new ContactValue("BDAY",new[]{"2000-01-02"})}}},"Anna","Changed");
        var result=CardDavVCard.Parse(structured);
        Check(result.NameParts==("Anna","Changed")&&result.DisplayName=="Anna Changed"&&result.ContactFields()["ADR"][0].Parts[2]=="New; Street"&&ContactProfile.Scalar(result.ContactFields(),"BDAY")=="2000-01-02","Integrated contact edit preserves structured fields");
        Check(structured.Contains("X-UNKNOWN;X-PARAM=\"a:b\":value")&&structured.Contains("item1.X-ABLabel:Home")&&structured.Contains("N:Changed;Anna;Maria;Dr.;III"),"Unrelated vCard content and additional names preserved");
        Check(ContactProfile.ChangeContactKind("item1.TEL;TYPE=HOME,VOICE;PREF=1;VALUE=uri","CELL")==
            "item1.TEL;PREF=1;VALUE=uri;TYPE=VOICE,CELL","Type edit preserves group, preference, value type and other types");
        Check(ContactProfile.ContactKind("TEL;TYPE=WORK,CELL")=="CELL","Typed mobile classification");
        var phone=ContactProfile.Get(baseline,"TEL").Single();
        var typeEdit=new Dictionary<string,ContactValue[]>{{"TEL",new[]{phone with
            {Prefix=ContactProfile.ChangeContactKind(phone.Prefix,"CELL")}}}};
        var typeRoundtrip=CardDavVCard.Parse(address.ApplyContactFields(typeEdit));
        Check(ContactProfile.ContactKind(typeRoundtrip.ContactFields()["TEL"].Single().Prefix)=="CELL"&&
            ContactProfile.Scalar(typeRoundtrip.ContactFields(),"TEL")=="123","Selected phone type survives vCard reconstruction");
        var emailValue=baseline["EMAIL"].Single();
        var emailEdit=new Dictionary<string,ContactValue[]>{{"EMAIL",new[]{emailValue with
            {Prefix=ContactProfile.ChangeContactKind(emailValue.Prefix,"WORK")}}}};
        var changedMail=address.ApplyContactFields(emailEdit);
        Check(changedMail.Contains("item1.X-ABLabel:Work")&&
            ContactProfile.SameClassifications(emailEdit["EMAIL"],CardDavVCard.Parse(changedMail).ContactFields()["EMAIL"]),
            "Grouped email type and companion label agree");
        Check(!ContactProfile.SameClassifications(emailEdit["EMAIL"],baseline["EMAIL"]),
            "Successful transport is not proof of accepted classification");
        var deceased=CardDavVCard.Parse("BEGIN:VCARD\r\nVERSION:3.0\r\nFN:Test\r\nX-DEATHDATE:20200304\r\nEND:VCARD\r\n");
        Check(deceased.DeathDate=="2020-03-04"&&!deceased.ContactFields().ContainsKey("DEATHDATE"),
            "CardDAV date of death is readable but not a synchronized field");
        var both=ContactProfile.ResolveName("Anna Meyer","Anna Müller",true);
        var persisted=new PCasa.App.Data.PersonContactStore.State{LocalName=both.LocalName,
            RemoteName=both.RemoteName,KeepDistinctNames=both.KeepDistinctNames};
        var restored=System.Text.Json.JsonSerializer.Deserialize<PCasa.App.Data.PersonContactStore.State>(
            System.Text.Json.JsonSerializer.Serialize(persisted))!;
        Check(restored.KeepDistinctNames&&!ContactProfile.SeparateNamesNeedReview("Anna Meyer","Anna Müller",restored.LocalName,restored.RemoteName),
            "Accepted distinct names persist without recurring conflict");
        Check(ContactProfile.SeparateNamesNeedReview("Anna New","Anna Müller",restored.LocalName,restored.RemoteName)&&
            ContactProfile.SeparateNamesNeedReview("Anna Meyer","Anna New",restored.LocalName,restored.RemoteName),
            "Changing either accepted name requires a new decision");
        Check(!ContactProfile.SeparateNamesNeedReview("Anna Meyer","Anna Meyer",restored.LocalName,restored.RemoteName),
            "Equal names no longer conflict");
        var localChoice=ContactProfile.ResolveName("Anna Meyer","Anna Müller",false);
        Check(!localChoice.KeepDistinctNames&&localChoice.LocalName=="Anna Müller"&&localChoice.RemoteName=="Anna Müller",
            "Local-name choice leaves an upload pending even if the local name had not changed");
        var remoteChoice=ContactProfile.ResolveName("Anna Müller","Anna Müller",false);
        Check(!remoteChoice.KeepDistinctNames&&remoteChoice.LocalName==remoteChoice.RemoteName,
            "Remote-name choice acknowledges the renamed local identity");
        var biography=new Dictionary<string,ContactValue[]>(baseline);
        ContactProfile.SetScalar(biography,"DEATHDATE","2020-03-04");
        var sync=ContactProfile.Merge(biography,baseline,baseline,false);
        Check(ContactProfile.Scalar(sync.Local,"DEATHDATE")=="2020-03-04"&&!sync.Upload.ContainsKey("DEATHDATE"),
            "Local death date survives CardDAV sync without upload");
        var rebaseBiography=ContactProfile.Merge(biography,baseline,baseline,false,localRebase:true);
        Check(ContactProfile.Scalar(rebaseBiography.Local,"DEATHDATE")=="2020-03-04","Local death date survives form rebase");
        var concurrent=new Dictionary<string,ContactValue[]>(baseline);ContactProfile.SetScalar(concurrent,"NOTE","Other edit");
        var draft=new Dictionary<string,ContactValue[]>(baseline);draft["TEL"]=typeEdit["TEL"];
        var rebase=ContactProfile.Merge(draft,baseline,concurrent,false);
        Check(rebase.Conflicts.Length==0&&ContactProfile.Scalar(rebase.Local,"NOTE")=="Other edit"&&
            ContactProfile.ContactKind(rebase.Local["TEL"].Single().Prefix)=="CELL","Open draft rebases against a newer unrelated local revision");
        Check(ContactProfile.ExactGedcomDate("ABT 1901") is null&&ContactProfile.ExactGedcomDate("2 JAN 2000")=="2000-01-02","No invented exact genealogy date");
        foreach(var rawDate in new[]{"1952","MAR 1952","ABT 1952","BEF 1952","AFT 1952","BET 1950 AND 1952"})
        {
            Check(ContactProfile.GenealogyDate(rawDate)==rawDate&&!ContactProfile.IsFullCalendarDate(rawDate),"Genealogy precision is retained");
            var partial=new Dictionary<string,ContactValue[]>();ContactProfile.SetScalar(partial,"BDAY",rawDate);
            ContactProfile.SetScalar(partial,"DEATHDATE",rawDate);
            var missing=new Dictionary<string,ContactValue[]>();
            var partialMerge=ContactProfile.Merge(partial,missing,missing,true);
            Check(ContactProfile.Scalar(partialMerge.Local,"BDAY")==rawDate&&ContactProfile.Scalar(partialMerge.Local,"DEATHDATE")==rawDate&&
                !partialMerge.Upload.ContainsKey("BDAY"),"Partial genealogy dates survive synchronization without invalid CardDAV upload");
            var exact=new Dictionary<string,ContactValue[]>();ContactProfile.SetScalar(exact,"BDAY","1952-03-04");
            var distinct=ContactProfile.Merge(partial,exact,exact,false);
            Check(ContactProfile.Scalar(distinct.Local,"BDAY")==rawDate&&!distinct.Upload.ContainsKey("BDAY")&&distinct.Conflicts.Length==0,
                "Accepted partial local date cannot overwrite exact remote birthday");
            var firstLink=ContactProfile.Merge(partial,missing,exact,true);
            Check(firstLink.Conflicts.Contains("BDAY")&&!firstLink.Upload.ContainsKey("BDAY"),"Different remote birthday requires explicit decision");
        }
        // A vCard 3 binary photo and vCard 4 data URI are the same
        // contact value. Only a requested PHOTO edit changes the raw line.
        var photo=ContactPhoto.Create(new byte[]{255,216,255,217});
        var changes=new Dictionary<string,ContactValue[]>{{"PHOTO",new[]{photo}}};
        var photo3=CardDavVCard.Parse(card.ApplyContactFields(changes));
        var empty4=CardDavVCard.Parse("BEGIN:VCARD\r\nVERSION:4.0\r\nFN:Test\r\nEND:VCARD\r\n");
        var photo4=CardDavVCard.Parse(empty4.ApplyContactFields(changes));
        Check(ContactProfile.Equal(photo3.ContactFields()["PHOTO"],photo4.ContactFields()["PHOTO"]),
            "Same photo roundtrips across vCard versions");
        Check(ContactPhoto.Read(photo3.ContactFields())!.SequenceEqual(new byte[]{255,216,255,217}),"Photo bytes retained");
        Check(!CardDavVCard.Parse(photo3.ApplyContactFields(new Dictionary<string,ContactValue[]>{{"PHOTO",Array.Empty<ContactValue>()}})).ContactFields().ContainsKey("PHOTO"),"Explicit photo removal");
        var photoMerge=ContactProfile.Merge(new Dictionary<string,ContactValue[]>(),new Dictionary<string,ContactValue[]>(),photo4.ContactFields(),false);
        Check(ContactPhoto.Read(photoMerge.Local) is not null,"Remote photo enters local profile");
        Check(ContactPhotoCrop.Fit(1200,800,1,.5,.5)==new ContactPhotoCrop(300,0,600,800),"Centered portrait crop");
        var zoomed=ContactPhotoCrop.Fit(1200,800,2,1,1);
        Check(zoomed.X+zoomed.Width==1200&&zoomed.Y+zoomed.Height==800,"Crop travel remains in source");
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
