# PCasa – Avalonia-Prototyp und Konsolidierungsfahrplan

Ausgangsstand: Alpha.277, 31.12.2026. Dieser Plan ergänzt den siebenstufigen
[Fahrplan](consolidation.md); er ersetzt keine bereits vereinbarten Abnahmeregeln.

## Unverhandelbare Leitplanken

- Die bestehende Windows-/WPF-Version bleibt vollständig erhalten; `main`,
  Versionsnummer, reguläre Windows-Releases und Installer bleiben unangetastet.
- Prototyp in eigenem Branch und Projekt; separate Test-Artefakte, keine
  produktive Installation. Keine automatische Ablösung von WPF.
- Keine parallele fachliche Implementierung: Core, Imaging, Datenbank-Schema,
  Scheduler, Format-/Metadatenregeln, Promptbibliothek und Cacheformat bleiben
  die führenden gemeinsamen Implementierungen.
- Kein Redesign: PCasa-Farbpalette, Readex Pro, Abstände, Kacheln, Symbole,
  Verläufe und getrennte Schatten-/Textflächen erhalten.
- Keine produktiven Daten, Einstellungen, Schlüssel oder laufenden Jobs
  in der experimentellen Anwendung übernehmen. Der Prototyp darf den bestehenden
  PCasa-Katalog und Cache **nur lesend** öffnen. Kein Backup-Import, keine
  Kopie, keine Initialisierung, Migration, Reparatur oder Originalzugriffe;
  keine produktiven Diagnose-Logschreibvorgänge. SQLite WAL-Koordination
  bleibt bei parallelem Betrieb erforderlich.
- Änderungen an bestehenden fachlichen Diensten bleiben bis zur gesonderten
  Abnahme auf dem Entwicklungsbranch. Keine Redundanzen erzeugen, nur um
  die Oberfläche schnell nachbauen zu können.

## Stufe 0 – Machbarkeitsprototyp

Ziel ist eine echte Avalonia-Oberfläche, keine HTML-Mockup- oder WPF-Kopie.
Testgegenstand: kompakte Ordnerleiste, Galerie, Einzelbildansicht,
Bildinfo-Reiter, Prompt-Kapseln und Scroll-/Auswahlverhalten. Originale
PCasa-Farbwerte und Schriften werden referenziert, Standard-Prompts kommen
direkt aus Core. Prototyp übernimmt die Leisten und Glyphen aus dem vorhandenen WPF-MainWindow.xaml
und verwendet denselben kompakten Galerieindex und gepackten Cache im ReadOnly-Modus.
Windows-Pfade müssen nicht erreichbar sein.
Einzelbildansicht zeigt die Cache-Vorschau, keine RAW-Entwicklung.
Keine Schreib-, API-, Gesichts- oder Hintergrundjobs.

Ergebnisartefakte: Windows-Testanwendung, macOS-Testpakete nach erfolgreichem
Build, auf Linux headless gerenderte Vergleichsbilder der Avalonia-Oberfläche.
Native Darstellung und Bedienung anschließend auf einem echten Windows- und
Mac-Rechner prüfen. Headless-Screenshots ersetzen dies nicht.

## Verbindliche Verhaltensinventur

[Funktions- und Verhaltensinventur Alpha.279](avalonia-function-behavior-inventory.md)
mit [Quellindex](avalonia-wpf-source-inventory.md) ergänzt die Abnahmeregeln.
Vor produktiver UI-Portierung die WPF-Verträge im dann aktuellen Stand
abgleichen; keine optische Portierung ohne Verhalten, insbesondere
Galerieruhe, Live-Edge-Publikation, Ankererhalt und Cachepriorisierung.
Der Intel-Mac-Prototyp ist im LAN mit bestehendem Katalog praktisch bestätigt;
der reine Lesetest erfordert keine Schreib- oder Scanner-Zweitimplementierung.

## Reihenfolge der Konsolidierung

| Stufe | Inhalt | Zeitpunkt |
|---|---|---|
| 1 | SQLite-Schreibzugriffe | dokumentierten Abschlussstand und neue Schreibwege seit letzter Inventur prüfen; keine Wiederholung bereits nachgewiesener Arbeit |
| 2 | Datei-Lese-, Schreib- und Kopiervorgänge | vor der produktiven UI-Portierung; gemeinsame Regeln, OS-spezifische I/O-Adapter |
| 3 | Cache- und Invalidierungsmechanismen | vor UI-Portierung; gleiche Pack-/Indexidentität, Größen, Invalidierungen |
| 4 | Auftragserzeuger und Scheduler | vor UI-Portierung; ein Journal, eine Auftragsidentität, keine zweite Queue |
| 5 | Fachliche Dienste | vor UI-Portierung; fachliche Logik aus WPF-Code-behind in führende gemeinsame Dienste lösen |
| 6 | GUI-Funktionen | mit Avalonia-Portierung kombinieren; keine zusätzliche vollständige WPF-UI-Refaktorierung |
| 7 | Redundante Altimplementierungen | nach nachgewiesener Funktionsgleichheit und Abnahme entfernen |

Nach jeder Stufe: vollständige Inventur, Commit-Zwischenstände, Regressionen,
Windows-CI und Großkatalog-Praxisabnahme entsprechend dem ursprünglichen
Fahrplan. Nicht allein aufgrund eines erfolgreichen Builds zur nächsten
Stufe wechseln. Vor Stufe 2 den tatsächlichen Abschlussstatus von Stufe 1
im aktuellen Quellstand abgleichen; die ältere Dokumentation bleibt als
Historie erhalten.

## Plattformabhängige Grenzen

- Dateipfade und NAS: Laufwerksbuchstaben/UNC versus macOS-Mounts unter
  /Volumes und Linux-Mounts; explizite Zuordnung und Offline-Semantik.
  Identität, Groß-/Kleinschreibung und Unicode-Normalisierung prüfen.
- Native ExifTool-/libvips-/RAW-/OpenVINO-Laufzeiten je Zielarchitektur
  verifizieren; keine ungeprüfte Übernahme der Windows-Binärdateien.
- Windows DPAPI -> plattformspezifische sichere Schlüsselablage; kein Export
  von Geheimnissen in Klartext. Finder/Explorer, Drag & Drop, externe
  Programme, Zwischenablage, Freigabe und Video über kleine OS-Adapter.
- WPF, Direct3D, CefSharp und native Windows-Shell durch geeignete
  Avalonia-Plattformlösungen ersetzen; Verhalten statt Implementierungen
  kopieren. Gleiche Geschäftslogik und Tests.
- Portables Backup mit kontrollierter Pfadzuordnung, vollständigem
  Datenbestand und verifizierten Cache-/Metadatenregeln erst nach den
  einschlägigen Konsolidierungsstufen als produktive Funktion freigeben.

## Freigabeentscheidung

Ein funktionierender Prototyp ist keine Produktfreigabe. Erst nach
nachgewiesener Funktionsgleichheit, Test mit großen Katalogen (ca. 770.000
Bilder), Galerie-/Viewer-Latenzen, Netzwerk-/Offline-/Speicher- und
Recovery-Tests, vollständigen Lizenznachweisen und ausdrücklicher
Benutzerfreigabe wird über den Wechsel der Windows-Oberfläche entschieden.
Bis dahin ist WPF die produktive Windows-Version. Mac Apple Silicon zuerst,
Intel-Mac nach separatem Test; Linux anschließend. Keine feste
Terminzusage vor Auswertung des Prototyps.
