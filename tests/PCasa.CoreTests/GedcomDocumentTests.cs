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
    }
}
