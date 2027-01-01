# PCasa – ein Picasa-inspirierter Fotomanager

Ich habe jahrelang nach einer Fotoverwaltung gesucht, die Picasa für meine Anforderungen ersetzen könnte. Da ich keine passende Alternative gefunden habe, habe ich PCasa selbst entwickelt – ausschließlich für meinen eigenen Bedarf.

![PCasa – Galerie, Ordnerbaum und GPS-Karte](docs/screenshots/pcasa-gallery.webp)

## Was PCasa anders macht

- **Datenbank:** Ordner lassen sich jederzeit gezielt einlesen und aktualisieren. Bestandsprüfung, Sicherung und Wiederherstellung sind Bestandteil der Anwendung.
- **Nicht erreichbare Ordner** bleiben mit ihrem katalogisierten Bestand sichtbar.
- **Ordnerverwaltung:** Ordner lassen sich direkt in PCasa umbenennen, kopieren und verschieben. Beim Umbenennen und Verschieben wird der Katalog direkt aktualisiert, ohne die Bilder neu einzulesen. Das erleichtert die Organisation großer Fotosammlungen.
- **Mehrere Fenster** mit fensterübergreifenden Datei- und Ordneroperationen.
- **Metadaten** werden, soweit vom Dateiformat unterstützt, direkt in den Bilddateien gespeichert. RAW-Originale bleiben unverändert.
- **Bildbearbeitung:** Neben grundlegenden internen Korrekturen können externe Bearbeitungsprogramme und optional KI-Anbieter eingebunden werden.
- **Lokale Datenhaltung:** Keine Cloud-Anbindung erforderlich; lokale Laufwerke, Netzlaufwerke und NAS werden unterstützt.

## Funktionen

| Bereich | Funktionen |
|---|---|
| Galerie | Durchgehende Galerie, Vorschaubilder, Einzelbildansicht, Diashow, animierte GIFs |
| Organisation | Physische und virtuelle Ordner, Favoriten, Drag & Drop, Mehrfachauswahl, Stapelumbenennung |
| Suche | Tags, Dateinamen, Datums- und Bildfilter, Duplikatsuche |
| Metadaten | EXIF, IPTC/XMP, Tags, Datumsbearbeitung, GPS-Karte und GPX-Import |
| Personen | Gesichtserkennung, Personenverwaltung, CardDAV- und GEDCOM-Anbindung |
| Bildbearbeitung | Zuschneiden, Begradigen, Drehen, Tonwerte, Undo/Redo, externe Editoren |
| RAW & Panorama | RAW-Vorschauen, datenbankunabhängige RAW/JPG-Verknüpfungen, Übernahme externer RAW-Entwicklungen und Panoramen |
| KI (optional) | ChatGPT und Gemini, Bildbearbeitung und Bildgenerierung, Promptbibliothek mit Platzhaltern, Serienverarbeitung |
| Taskmanager | Priorisierung und Wiederaufnahme von Hintergrundaufträgen, Fortschritts- und Fehleranzeige |
| Datenbank | Bestandsprüfung, Backup, Restore, Optimierung |

## Download

[Windows-Installer (Releases)](https://github.com/jjs-hamburg/PCasa/releases) · [Entwicklungsstand und Tests](https://github.com/jjs-hamburg/PCasa/actions)

**Plattform:** Windows x64 (.NET 10 / WPF) · **Sprachen:** Deutsch und Englisch · **Status:** Alpha

Ein plattformübergreifender Avalonia-Prototyp wird separat erprobt.

[Architektur](docs/architecture.md) · [Datenhaltung](docs/database.md) · [Technik und Build](docs/technology.md) · [Lizenz](LICENSE)
