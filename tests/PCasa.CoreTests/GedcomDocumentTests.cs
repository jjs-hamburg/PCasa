using PCasa.App.Services;

internal static class GedcomDocumentTests
{
    private static void Check(bool value,string label)
    {
        if(!value)throw new Exception("GEDCOM: "+label);
    }

    public static void Run(string directory)
    {
        const string input="""
            0 HEAD
            1 GEDC
            2 VERS 5.5.1
            1 CHAR UTF-8
            0 @I1@ INDI
            1 NAME Peter Johann Friedrich /Müller/
            2 GIVN Peter Johann Friedrich
            2 SURN Müller
            2 NICK Fritz
            1 _UID stable-person
            1 BIRT
            2 DATE ABT 1901
            2 PLAC Hamburg
            0 @I2@ INDI
            1 NAME Peter /Müller/
            1 BIRT
            2 DATE 1950
            0 @I3@ INDI
            1 NAME Christina /Schmidt/
            1 NAME Christina /Meyer/
            2 TYPE birth
            0 @I4@ INDI
            1 NAME Anna /Müller/
            0 @F1@ FAM
            1 HUSB @I1@
            1 WIFE @I3@
            1 CHIL @I2@
            1 CHIL @I4@
            1 MARR
            2 DATE 1928
            0 TRLR
            """;
        var path=Path.Combine(directory,"family.ged");
        File.WriteAllText(path,input);
        var original=File.ReadAllBytes(path);
        var doc=GedcomDocument.ReadFile(path);
        var first=doc.Find("uid:stable-person")!;
        Check(first.Display=="Peter Johann Friedrich Müller"&&first.Birth.Date=="ABT 1901","full name and original date");
        var matches=doc.Suggest("Peter Müller","Peter","Müller");
        Check(matches[0].Person.Xref=="@I2@"&&matches.Any(m=>m.Person==first&&m.Score>=85),"exact and additional given names");
        Check(doc.Suggest("Friedrich Mueller","Friedrich","Müller").Any(m=>m.Person==first&&m.Score>=85),"non-first given name");
        Check(doc.Suggest("Fritz Müller","Fritz","Müller").Any(m=>m.Person==first&&m.Score>=85),"nickname");
        Check(doc.Suggest("Christina Meyer","Christina","Meyer")[0].Person.Xref=="@I3@","alternate birth name");
        Check(doc.Relations(first).Count==3&&doc.Relations(first).Any(r=>r.Role=="partner"&&r.Marriage?.Date=="1928"),"family relations");
        Check(doc.Relations(matches[0].Person).Any(r=>r.Role=="sibling"&&r.Person.Xref=="@I4@"),"sibling");
        var v7=GedcomDocument.Read(new StringReader(input.Replace("5.5.1","7.0").Replace("@I1@","@I99@")));
        Check(v7.Find(first.ExternalId)?.Xref=="@I99@","stable UID survives re-export");
        Check(doc.Find(matches[0].Person.ExternalId)==matches[0].Person,"fallback identity");
        Check(File.ReadAllBytes(path).SequenceEqual(original),"source unchanged");
        bool invalid=false;
        try{GedcomDocument.Read(new StringReader(input.Replace("UTF-8","ANSEL")));}
        catch(FormatException){invalid=true;}
        Check(invalid,"unsupported charset explicitly rejected");

        // Synthetic family reproduces the structure of a step relationship,
        // never the user's private genealogy or identifying records.
        const string blended="""
            0 HEAD
            1 GEDC
            2 VERS 5.5.1
            1 DATE 3 DEC 2026
            2 TIME 12:52:43.273
            0 @P@ INDI
            1 NAME Parent /Example/
            1 _UID parent
            0 @S@ INDI
            1 NAME Stepparent /Example/
            1 _UID step
            0 @E@ INDI
            1 NAME Former /Partner/
            1 _UID former
            0 @C@ INDI
            1 NAME Child /Example/
            1 _UID child
            1 FAMC @F2@
            2 PEDI step
            1 FAMC @F3@
            0 @B@ INDI
            1 NAME Sibling /Example/
            1 _UID sibling
            1 FAMC @F1@
            2 PEDI birth
            0 @F1@ FAM
            1 HUSB @S@
            1 WIFE @P@
            1 CHIL @B@
            0 @F2@ FAM
            1 HUSB @S@
            1 CHIL @C@
            0 @F3@ FAM
            1 WIFE @P@
            1 CHIL @C@
            0 @F4@ FAM
            1 HUSB @E@
            1 WIFE @P@
            0 TRLR
            """;
        foreach(var fixture in new[]{blended,blended.Replace("5.5.1","7.0").Replace("2 PEDI step","2 PEDI OTHER\n3 PHRASE step")})
        {
            var family=GedcomDocument.Read(new StringReader(fixture));
            var child=family.Find("uid:child")!;
            var step=family.Find("uid:step")!;
            Check(family.Relations(child).Any(r=>r.Role=="parent"&&r.Person==step&&r.Kind==GedcomDocument.Parentage.Step),"step parentage from PEDI");
            Check(!family.Relations(child).Any(r=>r.Person.ExternalId=="uid:former"),"missing biological relationship is not invented");
            Check(family.Relations(step).Single(r=>r.Person==child).Kind==GedcomDocument.Parentage.Step,"step child inverse relation");
            Check(family.ImmediateFamilies(step).Any(f=>f.ChildRelations.Any(c=>c.Child==child&&c.Kind==GedcomDocument.Parentage.Step)),"family graph receives relation type");
            var graph=family.GraphFamilies(step);
            Check(graph.Any(f=>f.Parents.Any(p=>p.ExternalId=="uid:parent")&&f.Children.Contains(child)),"graph receives other recorded parent family");
            Check(!graph.Any(f=>f.Parents.Any(p=>p.ExternalId=="uid:former")&&f.Children.Contains(child)),"graph never invents missing parent");
            Check(family.ImmediateFamilies(family.Find("uid:parent")!).Count(f=>f.Children.Contains(child))==1,"child stays in original family");
            Check(family.ExportDate==new DateTime(2026,12,3,12,52,43,273),"export date and time independent of filename");
            var newer=GedcomDocument.Read(new StringReader(fixture.Replace("Parent /Example/","Renamed /Example/").Replace("@P@","@P99@")));
            Check(family.IsSameTree(newer)&&newer.Find("uid:parent")?.Xref=="@P99@","stable identity across revised export");
            Check(!family.IsSameTree(doc),"unrelated tree rejected");
        }
        Check(PersonDateFormatting.Gedcom("20 FEB 1963","de")=="20.02.1963","German exact date");
        Check(PersonDateFormatting.Gedcom("20 FEB 1963","en")=="20 Feb 1963","English exact date");
        Check(PersonDateFormatting.Gedcom("ABT 1901","de")=="ca. 1901","approximate year retains precision");
        Check(PersonDateFormatting.Gedcom("BET 1900 AND 1902","en")=="between 1900 and 1902","date range retains precision");
        Check(PersonDateFormatting.CardDav("1963-02-20","de")=="20.02.1963","vCard uses same date convention");
    }
}
