# PCasa Avalonia – visueller Machbarkeitsprototyp

Separates Testprojekt auf Basis von Alpha.277. Keine Installation oder produktive
Freigabe. Die WPF-Produktion auf `main` bleibt unverändert.

## Starten

Test-Artefakt aus **Avalonia UI Prototype** entpacken und PCasa.Avalonia.exe
(Windows) bzw. PCasa.Avalonia (macOS, passende Architektur) starten. .NET 10
Runtime erforderlich. Bei genau einer vorhandenen PCasa-Datenbank im bekannten
LocalAppData-/ProgramData-Verzeichnis wird diese automatisch nur lesend geöffnet.
Bei mehreren oder abweichender Lage: **Datei → PCasa-Datenbank öffnen (nur lesend)**,
`pcasa.db` auswählen. Der Cache (`browse-cache`, `thumbnails`) muss im selben
Datenverzeichnis liegen. Keine Sicherung, Kopie oder erneute Indexierung notwendig.
Unter macOS einen lokal erreichbaren Katalog mit seinem Cache wählen; die
ursprünglichen Windows-Bildpfade sind lediglich Beschriftungen.

## Sicherheitsgrenze

SQLite Mode=ReadOnly, query_only, keine Initialisierung oder Migration, keine
Schreibverbindung, keine Scheduler-/Watcher-Instanz, kein Originalzugriff,
keine Cache-Erzeugung oder seiteneffektbehaftete Reparatur, keine produktive
Logdatei. Kurze Repository-Lesezugriffe und vorhandene Packdateien mit
FileAccess.Read und FileShare.ReadWrite/Delete. SQLite-Koordination im WAL/SHM
ist weiterhin erforderlich, wenn die produktive Anwendung gleichzeitig läuft;
Leser können kurzfristig Checkpoints verzögern. Kein `immutable=1` auf einer
aktiv beschriebenen Datenbank. Fehlende Vorschauen sind Platzhalter.

## Umfang

Originales WPF-MainWindow.xaml als Vorlage für Hauptmenü, Titelleiste, Suche,
Filter, Sortierung, Ordnerleiste, Galerienavigation, Viewerwerkzeuge, Statusleiste
und Seitenleisten. Originale Glyphengeometrien, Palette, Schrift, Maße und
Beschriftungen werden projiziert; Avalonia rendert nativ. WPF-Bindings und
Templates können nicht exakt ausgeführt werden. Dynamisch erzeugte Inhalte
werden separat visualisiert. Native Pixelgleichheit ist Gegenstand der Abnahme,
nicht durch den Build allein belegt.

Die originalen Viewbox-/Canvas-Glyphen werden zentral übersetzt; die Kopfzeile
verwendet den dynamischen Platzbedarf von Register und Ordneransicht. Der
Ordnerbaum hat wie WPF 22px hohe Zeilen, 20px hohe Header und 17×14px
Vorschaurahmen. Sichtbare Header lesen die alphabetisch erste Cache-Vorschau
(36px Dekodierbreite) über den gleichen Packleser. Strukturordner und fehlende
Cachebytes behalten ein Ordnersymbol. Die Regler haben 2px Schiene, 12px
sichtbaren Griff und 20×24px Trefferbereich. Die Galerie verwendet die
22px-Bildscrollleiste mit Seiten-/Zeilenschritten und Geschwindigkeitsgriff
anstelle einer Positionsscrollleiste; ihre Statussymbole sind plattformneutrale
Vektoren (u.a. GPS, Tags, Gesichter, Restore, RAW/PSD/PAN). Schatten liegen
hinter Bildern, nicht unter Beschriftungen oder Icons. Vorhandenes
`appearance.json` wird für Größe, Abstand, Statussymbole, Beschriftungen und
Schatten nur gelesen, nicht verändert; ohne Einstellung wird im Prototyp
"Dezent" angezeigt. Andere persönliche Einstellungen bleiben unportiert.

Die Galerie liest den gemeinsamen kompakten Produktionsindex, sortiert mit
GalleryFolderOrdering und fordert Packpositionen/Vorschaubilder für die sichtbaren
Zeilen an, ohne einen zweiten Katalog oder vollständige Thumbnail-Dekodierung.
Die Vieweransicht arbeitet nur mit Cache-Auflösung. Auswahl, Ordnersprung,
Dateinamenfilter, einfache Eigenschaftsfilter, Sortierung, Größe/Abstand,
Seitenleisten und Bildwechsel sind Testinteraktionen. Keine produktive
Bildbearbeitung, Tags-/GPS-Schreibfunktionen, Gesichtserkennung, externe Programme,
KI-API oder virtuellen Ordner. Kein vollständiger Leistungsparitätsnachweis.

Headless-Test: `dotnet run --project prototypes/PCasa.Avalonia/PCasa.Avalonia.csproj -- --capture /tmp/pcasa-avalonia-captures`

Der Test erstellt eine isolierte SQLite-Datenbank mit dem echten PCasa-Schema,
füllt echte Packbytes, prüft den Read-only-Zugriff bei gleichzeitigem WAL-Schreiber,
abweichende uncommittete Daten, verweigerte Schreibversuche und unveränderte
Datenbank-/Cachebytes. Anschließend rendert er UI-Screenshots und prüft angeordnete Vektorsymbole, Regler, kompakte Ordnerheader, echte Vorschaubilder, überlappungsfreie Register sowie unveränderte Darstellungsdatei. Native Windows- und
Mac-Abnahme sowie der Test mit dem Großkatalog stehen separat an.
