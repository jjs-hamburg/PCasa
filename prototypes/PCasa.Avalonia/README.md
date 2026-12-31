# PCasa Avalonia – visueller Machbarkeitsprototyp

Separates Testprojekt auf Basis von Alpha.277. Keine Installation oder
produktive Freigabe. Normaler PCasa-Katalog, Profile und Originalfotos
werden nicht geöffnet oder verändert.

## Ausführen

```sh
dotnet run --project prototypes/PCasa.Avalonia/PCasa.Avalonia.csproj
```

Alternativ das Test-Artefakt aus dem Workflow **Avalonia UI Prototype**
entpacken und PCasa.Avalonia.exe (Windows) bzw. das ausführbare
PCasa.Avalonia-Programm (macOS, passende Architektur) starten.
Die Testpakete benötigen die .NET 10 Runtime; sie sind nicht signiert und
nicht für die allgemeine Weitergabe als Release geprüft.

Die mitgelieferten Bilder sind die vorhandenen PCasa-Standardtexturen.
Über Datei → PCasa-Sicherung öffnen kann eine bestehende ZIP-Sicherung
angezeigt werden. Mitgesicherte Galerie-Vorschaubilder werden bei Bedarf
verifiziert und aus dem ZIP gelesen. Ohne gesicherte Vorschauen erscheinen
Platzhalter. Es erfolgt kein Öffnen der Originaldateien oder Ersetzen
des installierten Katalogs. Nur die temporäre Kopie der Datenbank wird
geöffnet, und zwar mit SQLite ReadOnly. Beim Schließen wird der
temporäre Arbeitsbereich entfernt. Bei großen Katalogen benötigt der
isolierte SQLite-Snapshot entsprechenden freien Speicherplatz; die
Packdateien werden seitenweise bei Bedarf ausgepackt. Windows-Pfade
dienen ausschließlich als Beschriftungen.

Bedienbar: Ordnerwahl, 80er-Seiten, Dateinamensfilter je Seite,
Thumbnail-Größe, Bildauswahl, Doppelklick, vorheriges/nächstes Bild,
Bildinfo, Promptkacheln und temporärer Prompteditor. Tags, Bearbeitungen,
API-Aufrufe, virtuelle Ordner, Live-TM, echte Viewer-Originalauflösung sowie
vollständige Galerievirtualisierung sind nicht Teil dieses UI-Prototyps.
Die Prototypen-Interaktionen sind zweckgebunden, keine zweite
Produktimplementierung. Keine Einstellungen werden gespeichert.

Headless-Renderer-Test (keine echte Desktop-/OS-Abnahme):
```sh
dotnet run --project prototypes/PCasa.Avalonia/PCasa.Avalonia.csproj -- --capture /tmp/pcasa-avalonia-captures
```

Erzeugt Screenshots der Galerie, Einzelbildansicht, des Promptdialogs und
der Galerie/Einzelansicht nach Öffnen eines im Test mit dem PCasa-Backup-
Writer erzeugten Backups. Der Test prüft Schreibschutz des Kataloges,
Packpfadgrenzen, ausgelesene Vorschauen und unveränderte ZIP-Bytes.
Der Workflow baut das isolierte Projekt, nicht die produktive WPF-Anwendung.
Siehe [Vorgehensplan](../../docs/avalonia-porting-plan.md).
