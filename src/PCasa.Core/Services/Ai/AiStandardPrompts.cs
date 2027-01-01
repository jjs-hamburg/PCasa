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
        Group(8,"Fun",
            (801,"Karikatur","Humorvolle Überzeichnung markanter Gesichtszüge.","Gestalte das Portrait als freundliche, humorvolle Karikatur. Überzeichne charakteristische Gesichtszüge spielerisch, ohne die Wiedererkennbarkeit zu verlieren. Keine verletzende Darstellung."),
            (802,"Comicfigur","Das Motiv als eigenständige Comicfigur.","Verwandle das Motiv in eine originelle Comicfigur mit klaren Konturen, ausdrucksstarker Mimik und lebendiger Farbgebung. Bewahre erkennbare Eigenheiten des Originals."),
            (803,"Actionfigur","Die Person als Sammlerfigur in Blisterverpackung.","Gestalte die Person als detaillierte Sammler-Actionfigur in einer originellen Blisterverpackung. Beschrifte die Verpackung mit %Name%. Ergänze passende Accessoires: %Accessoires%."),
            (804,"Miniaturwelt","Das Foto als detailreiches Miniaturdiorama.","Gestalte das Motiv als handgefertigtes Miniaturdiorama mit kleinen Kulissen, glaubwürdigen Materialien, Makro-Tiefenschärfe und liebevollen Details."),
            (805,"Zeitreise","Eine Person in einer frei wählbaren Epoche.","Versetze die Person in die Epoche %Epoche%. Gestalte Kleidung, Umgebung und fotografische Anmutung passend zur Zeit. Erhalte Identität und Gesichtsausdruck."),
            (806,"Rollenwechsel","Eine Person übernimmt einen neuen Beruf oder eine Rolle.","Inszeniere die Person als %Rolle oder Beruf% in einer passenden Umgebung. Verwende glaubwürdige Kleidung, Licht und Requisiten. Bewahre Gesichtszüge und Ausdruck."),
            (807,"Kostümwechsel","Eine Person in einem Wunschkostüm.","Kleide die Person in folgendes Kostüm: %Kostüm%. Gestalte Stoffe, Falten und Beleuchtung natürlich passend zur Aufnahme. Bewahre Gesicht, Pose und Körperform."),
            (808,"Filmplakat","Originelles Kinoplakat mit eigenem Titel.","Gestalte ein originelles Kinoplakat auf Grundlage des Fotos. Filmtitel: %Filmtitel%. Genre: %Genre%. Nutze dramatische Beleuchtung, eine klare Komposition und gut lesbare Typografie."),
            (809,"Zeitschriftencover","Originelles Magazincover mit eigenem Titel.","Gestalte ein hochwertiges, frei erfundenes Zeitschriftencover aus dem Foto. Magazinname: %Magazinname%. Überschrift: %Überschrift%. Verwende ein klares, eigenständiges Layout."),
            (810,"Mensch als Tier","Spielerische Verwandlung in ein Tier.","Verwandle die Person in ein fantasievolles %Tier%. Übertrage erkennbare Gesichtszüge, Ausdruck und Persönlichkeit auf den tierischen Charakter. Gestalte die Szene freundlich und humorvoll."),
            (811,"Tier als Mensch","Ein Haustier als menschlicher Charakter.","Interpretiere das Tier als menschlichen Charakter. Übertrage seine typischen Farben, seinen Blick und seine Persönlichkeit auf Kleidung, Gesichtsausdruck und Haltung. Bewahre seine erkennbare Eigenart."),
            (812,"Historisches Gemälde","Portrait im Wunsch-Malstil.","Verwandle das Portrait in ein eigenständiges historisch anmutendes Gemälde im Malstil %Kunststil%. Verwende passende Maltechnik, Lichtführung und Texturen. Erhalte die Wiedererkennbarkeit."),
            (813,"Wackelkopf","Eine lustige Wackelkopffigur aus dem Portrait.","Gestalte die Person als originelle Wackelkopffigur mit übergroßem Kopf, kleinem Körper, detailreichem Sockel und charmantem Gesichtsausdruck wie bei einer Sammlerfigur."),
            (814,"Verrückte Welt","Eine absurde, surrealistische Bildumgebung.","Versetze das Hauptmotiv in eine originelle, absurde und surrealistische Welt. Verwende überraschende Größenverhältnisse, spielerische Perspektiven und eine stimmige traumhafte Atmosphäre. Zusätzliche Idee: %Idee%."));
        Group(9,"Mehrfachverarbeitung",
            (901,"Fotoserie kolorieren","Konsistente natürliche Farben für eine historische Serie.","Koloriere die Zielaufnahme naturgetreu. Gleiche die Farben wiederkehrender Personen, Kleidung, Gebäude, Fahrzeuge und Gegenstände anhand der übrigen Aufnahmen ab. Bewahre individuelle Beleuchtung, Identität, Bildausschnitt und historische Details."),
            (902,"Kolorieren mit Referenzbildern","Vorhandene Farbfotos als Farbvorlage.","Koloriere die Zielaufnahme naturgetreu. Verwende die Referenzbilder als Farbvorlage für wiederkehrende Motive und Materialien. Bewahre Identität, Bildausschnitt, Beleuchtung und historische Details."),
            (903,"Fotoserie restaurieren","Abgestimmte behutsame Restaurierung.","Restauriere die Zielaufnahme behutsam. Entferne Staub, Kratzer, Risse und Flecken; stimme die Restaurierung auf die Serie ab. Bewahre Gesichtszüge, Texturen, Bildausschnitt und historische Details."),
            (904,"Farben harmonisieren","Farbstimmung innerhalb der Serie abstimmen.","Harmonisiere Farbpalette und Farbstimmung der Zielaufnahme mit der Serie. Bewahre natürliche Hauttöne, Motiv, Bildausschnitt und die individuelle Lichtsituation."),
            (905,"Belichtung harmonisieren","Belichtung und Kontrast abstimmen.","Harmonisiere Belichtung, Kontrast und Tonwerte der Zielaufnahme mit der Serie. Bewahre lokale Lichtverhältnisse und Details in Lichtern und Schatten."),
            (906,"Weißabgleich harmonisieren","Farbtemperatur innerhalb der Serie abstimmen.","Stimme den Weißabgleich der Zielaufnahme auf die Serie ab. Bewahre die tatsächliche Lichtsituation und natürliche Farben, insbesondere Hauttöne."),
            (907,"Bildstil vereinheitlichen","Gemeinsame Bildästhetik für eine Serie.","Gestalte die Zielaufnahme mit einer zur Serie passenden fotografischen Ästhetik: %Bildstil%. Harmonisiere Farben, Tonwerte und Textur, ohne Motiv, Identität oder Ausschnitt zu verändern."),
            (908,"Bildstil übertragen","Bildästhetik aus Referenzaufnahmen übernehmen.","Übertrage nur die fotografische Bildästhetik der Referenzen auf die Zielaufnahme: Farbpalette, Tonwerte und Textur. Übertrage keine Motive, Personen oder Bildkompositionen."));
        var series=groups[^1].Prompts;
        for(int i=0;i<series.Count;i++)
            series[i]=series[i] with {Mode=i is 1 or 7?AiProcessingMode.References:AiProcessingMode.Series};
        var library=new AiPromptLibrary(groups);
        library.Validate();
        return library;
    }

    public static int ImportInto(AiPromptLibrary library,bool seriesOnly=false)
    {
        library.Validate();
        int added=0;
        foreach(var supplied in Create().Groups.Where(g=>!seriesOnly||g.Id==Id(9)))
        {
            var group=library.AllGroups().FirstOrDefault(g=>g.Id==supplied.Id);
            var missing=supplied.Prompts.Where(p=>!library.AllGroups().SelectMany(g=>g.Prompts)
                .Any(existing=>existing.Id==p.Id||(existing.Title==p.Title&&existing.Text==p.Text&&existing.Mode==p.Mode))).ToArray();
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
