# PCasa – meine Bildzentrale

Ich habe PCasa ursprünglich ausschließlich für mich selbst entwickelt. Ich mochte die schnelle, intuitive Fotoverwaltung von Picasa, wollte aber eine moderne Lösung, mit der ich auch sehr große Fotosammlungen zuverlässig organisieren und bearbeiten kann.

Im Mittelpunkt stehen für mich die Kontrolle über meine Bilder und die Datenbank, kurze Wege und die freie Wahl meiner Bildbearbeitungsprogramme. PCasa ist aus meinem eigenen Arbeitsalltag entstanden – nicht als kommerzielles Produkt.

## Was PCasa für mich besser oder anders macht als Picasa

- **Volle Kontrolle über die Datenbank:** Ordner sofort einlesen oder aktualisieren, statt auf automatische Scans zu warten. Sicherung, Wiederherstellung und Wartung der Datenbank.
- **Nicht erreichbare Ordner bleiben sichtbar:** Auch bei getrennten Netzlaufwerken bleibt die katalogisierte Ordnerstruktur erhalten.
- **Ordnung direkt auf dem Datenträger:** Dateien und Ordner umbenennen, kopieren und verschieben; der Katalog wird entsprechend aktualisiert.
- **Große Fotosammlungen:** Durchgehende, schnelle Galerie mit lokalem Vorschaubild-Cache, auch für Netzlaufwerke und NAS.
- **Mehrere Fenster:** Ordner vergleichen und fensterübergreifend Dateien und Ordner organisieren.
- **Offene Bildverwaltung:** Metadaten direkt in unterstützten Bilddateien statt ausschließlich in der Datenbank; RAW-Originale bleiben unverändert.
- **Freie Bildbearbeitung:** Externe Programme mit ihren eigenen Presets sowie optional KI-Bildbearbeitung direkt aus PCasa heraus.

## Funktionen

| Bereich | Funktionen |
|---|---|
| Galerie & Betrachter | Durchgehende Galerie, flexible Vorschaubildgrößen, Einzelbildansicht, Diashow, animierte GIFs |
| Organisation | Physische und virtuelle Ordner, Favoritenordner, Drag & Drop, Mehrfachauswahl, Stapelumbenennung |
| Suche & Filter | Dateinamen, Tags, Datum, Bildmerkmale, Ordnerbereich und Duplikatsuche |
| Metadaten | EXIF, IPTC/XMP, Tags, Datumsbearbeitung, GPS und interaktive Karte |
| Personen | Gesichtserkennung, Personenverwaltung, CardDAV- und GEDCOM-Anbindung |
| Bildbearbeitung | Zuschneiden, Begradigen, Drehen, Tonwerte, Undo/Redo, externe Editoren |
| RAW & Panorama | RAW-Vorschauen, datenbankunabhängige RAW/JPG-Verknüpfungen, Übernahme externer RAW-Entwicklungen und Panoramen |
| KI | Optionale Bildbearbeitung und Bildgenerierung mit ChatGPT und Gemini, Promptbibliothek mit Platzhaltern, Serienverarbeitung |
| Hintergrundaufgaben | Zentraler Taskmanager, priorisierte und wiederaufnehmbare Aufträge, Fortschritts- und Fehleranzeige |
| Datenbank | Lokaler Katalog, Bestandsprüfung, Backup, Restore und Optimierung |

## Download

**[Aktuelle Windows-Versionen (Releases)](https://github.com/jjs-hamburg/PCasa/releases)** · [Entwicklungsstand und Tests](https://github.com/jjs-hamburg/PCasa/actions)

PCasa läuft unter Windows x64 (.NET 10 / WPF) und bietet eine deutsche und englische Oberfläche. Ein plattformübergreifender Avalonia-Prototyp befindet sich in Entwicklung; die Windows-Version wird unabhängig davon weitergeführt.

**Hinweis:** PCasa ist in aktiver Alpha-Entwicklung. Bitte insbesondere vor Dateioperationen und Wiederherstellungen eine Sicherung der eigenen Fotosammlung vorhalten.

[Architektur](docs/architecture.md) · [Datenhaltung](docs/database.md) · [Technik und Build](docs/technology.md) · [Lizenz](LICENSE)
