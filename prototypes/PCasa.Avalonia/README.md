# PCasa Avalonia – visueller Machbarkeitsprototyp

Separates Testprojekt auf Basis von Alpha.277. Keine Installation oder produktive
Freigabe. Die WPF-Produktion auf `main` bleibt unverändert.

## Starten

Test-Artefakt aus **Avalonia UI Prototype** entpacken. Windows:
PCasa.Avalonia.exe starten (.NET 10 Runtime erforderlich). macOS: passende
Intel-Testpaket **osx-x64** auswählen (Apple Silicon ist nicht Teil dieses Testlaufs),
das enthaltene tar.gz entpacken und **PCasa Avalonia.app** öffnen.
Die Mac-App enthält .NET 10; keine zusätzliche Runtime-Installation. Als
ad-hoc signierter interner Testbuild ist sie nicht Apple-notarisiert.

### Mac im LAN

1. Windows-PCasa vollständig beenden und für die Dauer des Mac-Tests geschlossen lassen.
2. Unter Windows den Datenordner PCasa mit **Leserechten** für den benötigten
   Benutzer als SMB-Freigabe bereitstellen:
   `%LOCALAPPDATA%\PCasa` bei persönlicher Installation oder
   `%PROGRAMDATA%\PCasa` bei Installation für alle Benutzer.
   Der richtige Ordner enthält `pcasa.db`, `browse-cache` und ggf. `thumbnails`.
3. Im Mac-Finder mit Cmd+K die Freigabe verbinden (z. B. smb://RECHNERNAME/PCasa).
4. **Datei → PCasa-Datenverzeichnis öffnen (nur lesend)** und den verbundenen
   PCasa-Ordner auswählen. Kein Kopieren, Importieren oder Einlesen der Originalbildordner.

Der Cache liegt im gleichen Datenverzeichnis. Die gespeicherten Windows-Pfade
dienen im Prototyp als Beschriftungen; es erfolgt kein Originaldateizugriff und
keine Pfadzuordnung ist für diesen Test erforderlich.

Windows: Bei genau einer vorhandenen PCasa-Datenbank im bekannten
LocalAppData-/ProgramData-Verzeichnis wird diese automatisch nur lesend geöffnet.
Bei mehreren oder abweichender Lage den Datenordner über das Dateimenü wählen.

## Sicherheitsgrenze

SQLite Mode=ReadOnly, query_only, keine Initialisierung oder Migration, keine
Schreibverbindung, keine Scheduler-/Watcher-Instanz, kein Originalzugriff,
keine Cache-Erzeugung oder seiteneffektbehaftete Reparatur, keine produktive
Logdatei. Kurze Repository-Lesezugriffe und vorhandene Packdateien mit
FileAccess.Read und FileShare.ReadWrite/Delete. Unter Windows bleibt der bisherige lokale WAL-Lesemodus erhalten.
Mac: Nur geschlossene und vollständig checkpointete Kataloge; SQLite öffnet
diese ohne Sperren oder SHM-Erzeugung mit `immutable=1`. Sind WAL-, SHM- oder
Rollback-Journaldateien vorhanden, wird der Zugriff abgelehnt. Windows-PCasa
darf während des Tests nicht erneut gestartet werden. Keine Journaldateien
manuell löschen. Fehlende Vorschauen sind Platzhalter.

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

Der Offline-Test prüft zusätzlich einen Windows-Katalog mit Laufwerksbuchstaben,
einem Freigabenamen mit Leerzeichen und #, ohne Schreibrecht auf den Datenordner,
verweigerten Schreibzugriff und Ablehnung bei offenem WAL. Die macOS-CI startet
das tatsächlich ausgelieferte App-Bundle auf der jeweiligen Architektur und
prüft die Screenshots; echte SMB-Verbindung und interaktive Mac-Abnahme bleiben
ein separater Test im LAN.
