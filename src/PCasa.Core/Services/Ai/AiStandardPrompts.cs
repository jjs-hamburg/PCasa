namespace PCasa.App.Services.Ai;

/// <summary>Provider-neutral, editable starter templates. Stable IDs identify
/// supplied entries even after the user renames or moves them.</summary>
public static class AiStandardPrompts
{
    private static Guid Id(int value) => new(value, 0x275, 0x41, 0x96, 0x19, 0x50, 0x43, 0x61, 0x73, 0x61, 0x00);

    public static AiPromptLibrary Create()
    {
        var groups=new List<AiPromptGroup>();
        void Group(int number,string title,params (int Id,string Title,string Description,string Text)[] prompts)
            =>groups.Add(new(Id(number),title,[],prompts.Select(p=>new AiPrompt(Id(p.Id),p.Title,p.Text,Description:p.Description)).ToList()));
        Group(1,"Restaurierung",
            (101,"Altes Foto restaurieren","Kratzer, Risse und Flecken entfernen.","Restauriere das Foto behutsam. Entferne Staub, Kratzer, Risse und Flecken. Erhalte Identität, Bildausschnitt und historische Details. Rekonstruiere beschädigte Stellen nur plausibel, ohne neue Motive hinzuzufügen."),
            (102,"Restaurieren + kolorieren","Historisches Schwarzweißfoto natürlich einfärben.","Restauriere und koloriere das Foto mit plausiblen, natürlichen Farben passend zur Epoche. Bewahre Gesichter, Kleidung, Komposition und fotografische Textur."),
            (103,"Verblasste Farben","Farbstiche und Alterung korrigieren.","Korrigiere verblasste Farben und alterungsbedingte Farbstiche. Stelle natürliche Kontraste und Farbtöne wieder her, ohne Details oder Bildinhalt zu verändern."));
        Group(2,"Optimierung",
            (201,"Belichtung optimieren","Lichter und Schatten ausgleichen.","Optimiere Belichtung, Weißabgleich und Tonwerte. Bewahre Details in hellen und dunklen Bereichen und vermeide übertriebene HDR-Effekte."),
            (202,"Rauschen reduzieren","Details und natürliche Textur bewahren.","Reduziere Bildrauschen und Kompressionsartefakte bei möglichst unveränderten Konturen, feinen Texturen und natürlicher Schärfe."),
            (203,"Farbstimmung","Gewünschte Farbstimmung anwenden.","Passe die Farbstimmung an: %Farbstimmung%. Bewahre natürliche Hauttöne, Motiv und Komposition."));
        Group(3,"Portraits",
            (301,"Natürliches Portrait","Dezente Portraitoptimierung.","Optimiere das Portrait mit natürlichem Licht und zurückhaltender Hautretusche. Identität, Gesichtsausdruck, Körperform und Hautstruktur bleiben erhalten."),
            (302,"Studio-Portrait","Studiolicht und Hintergrund nach Wunsch.","Erzeuge aus dem Portrait eine hochwertige Studioaufnahme. Verwende %Lichtstimmung% und einen Hintergrund in %Hintergrundfarbe%. Bewahre Identität, Gesichtszüge und Ausdruck."),
            (303,"Schwarzweiß-Portrait","Zeitloses monochromes Portrait.","Wandle das Portrait in ein ausdrucksstarkes Schwarzweißfoto mit fein abgestuften Grautönen, natürlicher Hauttextur und ausgewogenen Kontrasten um."));
        Group(4,"Retusche",
            (401,"Störendes Objekt entfernen","Objekt frei benennen.","Entferne folgendes störende Objekt: %Objekt%. Ergänze den freigelegten Hintergrund passend zu Perspektive, Licht und Textur. Lass den übrigen Bildinhalt unverändert."),
            (402,"Reflexionen reduzieren","Spiegelungen vorsichtig vermindern.","Reduziere störende Reflexionen und Spiegelungen. Bewahre die darunter erkennbaren Bilddetails; erfinde keine verdeckten Personen oder Texte."),
            (403,"Gezielte Änderung","Nur die beschriebene Stelle bearbeiten.","Ändere ausschließlich %Bildbereich% wie folgt: %Änderung%. Behalte alle übrigen Bildbereiche, die Perspektive und die Lichtstimmung bei."));
        Group(5,"Hintergrund",
            (501,"Hintergrund ersetzen","Neuen Hintergrund definieren.","Ersetze den Hintergrund durch %Hintergrund%. Erhalte das Hauptmotiv präzise; passe Beleuchtung und Kontakt-Schatten an und achte auf natürliche Kanten."),
            (502,"Freistellen","Motiv ohne Hintergrund, soweit das Modell Transparenz unterstützt.","Stelle das Hauptmotiv sauber frei. Bewahre feine Kanten, Haare und transparente Motivteile. Verwende einen transparenten Hintergrund, sofern das Ausgabeformat dies unterstützt."),
            (503,"Hintergrund beruhigen","Unruhige Umgebung dezenter gestalten.","Beruhige den Hintergrund durch dezente optische Unschärfe. Das Hauptmotiv bleibt scharf, unverändert und natürlich abgegrenzt."));
        Group(6,"Bildgestaltung",
            (601,"Filmlook","Fotografischen Charakter frei definieren.","Verleihe dem Foto folgenden fotografischen Filmlook: %Filmlook%. Passe Tonwerte, Farben und Körnung dezent an. Erhalte die dargestellte Szene."),
            (602,"Wetterstimmung","Licht und Wetter verändern.","Ändere die Wetter- und Lichtstimmung zu %Wetterstimmung%. Bewahre geographische Details, Motiv und Perspektive; gestalte Licht und Schatten konsistent."),
            (603,"Albumcover","Eigenständiges Cover aus einem vorhandenen Bild.","Gestalte aus dem Bild ein originelles quadratisches Albumcover für %Titel% mit der Stimmung %Stimmung%. Lass Raum für lesbare Typografie und bewahre das zentrale Motiv."));
        Group(7,"Bildgenerierung",
            (701,"Fotorealistische Szene","Neues Bild aus Motiv und Umgebung erstellen.","Erzeuge ein neues fotorealistisches Bild von %Motiv% in %Umgebung%. Verwende %Lichtstimmung%, eine stimmige Perspektive und glaubwürdige Details."),
            (702,"Illustration","Motiv und Darstellungsstil frei wählen.","Erstelle eine eigenständige Illustration von %Motiv% im Stil %Darstellungsstil%. Gestalte eine klare Komposition mit passender Farbpalette."),
            (703,"Abstrakter Hintergrund","Neuen Hintergrund mit Wunschfarben erzeugen.","Erzeuge einen abstrakten Hintergrund mit %Farben% und %Struktur%. Achte auf eine ausgewogene Komposition ohne Schrift oder Logos."));
        var library=new AiPromptLibrary(groups);
        library.Validate();
        return library;
    }

    public static int ImportInto(AiPromptLibrary library)
    {
        library.Validate();
        int added=0;
        foreach(var supplied in Create().Groups)
        {
            var group=library.AllGroups().FirstOrDefault(g=>g.Id==supplied.Id);
            var missing=supplied.Prompts.Where(p=>!library.AllGroups().SelectMany(g=>g.Prompts)
                .Any(existing=>existing.Id==p.Id||(existing.Title==p.Title&&existing.Text==p.Text))).ToArray();
            if(missing.Length==0)continue;
            if(group is null)
            {
                group=new AiPromptGroup(supplied.Id,supplied.Title,[],[]);
                library.Groups.Add(group);
            }
            group.Prompts.AddRange(missing);
            added+=missing.Length;
        }
        library.Validate();
        return added;
    }
}
