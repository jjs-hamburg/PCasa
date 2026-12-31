# PCasa – Avalonia-Prototyp und Konsolidierungsfahrplan

Erstfassung: Alpha.277; aktualisierte Referenz: Windows Alpha.279, 31.12.2026.
Dieser Plan ergänzt den siebenstufigen
[Fahrplan](consolidation.md); er ersetzt keine bereits vereinbarten Abnahmeregeln.

## Unverhandelbare Leitplanken

- Die bestehende Windows-/WPF-Version bleibt vollständig erhalten; `main`,
  Versionsnummer, reguläre Windows-Releases und Installer bleiben unangetastet.
- Prototyp in eigenem Branch und Projekt; separate Test-Artefakte, keine
  produktive Installation. Keine automatische Ablösung von WPF.
- Keine parallele fachliche Implementierung: Core, Imaging, Datenbank-Schema,
  Scheduler, Format-/Metadatenregeln, Promptbibliothek und Cacheformat bleiben
  die führenden gemeinsamen Implementierungen.
- Eigenständiges PCasa-Design im Anwendungsinhalt: Farbpalette, Readex Pro,
  Abstände, Kacheln, Symbole, Verläufe und getrennte Schatten-/Textflächen
  erhalten. Systemoberflächen und Bedienkonventionen folgen der Zielplattform,
  nicht einer optischen Kopie der WPF-Fensterrahmen.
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

### Ergebnis und Grenze des Machbarkeitstests

Der Anwender hat den lesenden Zugriff auf den bestehenden PCasa-Katalog und
Cache über SMB auf einem Intel-Mac mit macOS 15.7.4 sowie grundsätzlich
vergleichbare Performance auf Windows und Mac bestätigt. Funktionsgleichheit
ist ausdrücklich **nicht** nachgewiesen. Gemeldet sind unter anderem die
fehlende Rückkehr aus der Einzelansicht per Bildklick und teilweise
abweichende Ordnerbildzahlen. Beide Befunde sind bei der produktiven
Portierung anhand der WPF-Navigations- und Zählverträge zu reproduzieren und
durch Regressionen abzusichern; ihre Ursachen sind noch nicht nachgewiesen.
Der Prototyp bleibt als lesender Referenz- und Performance-Test erhalten.
Keine weitere vollständige Funktionsnachbildung im Prototyp; nur gezielte
Machbarkeitstests, falls eine konkrete Plattformfrage dies erfordert.

## Native Plattformoberfläche als verbindliche Vorgabe

Eine gemeinsame Avalonia-Anwendungsoberfläche und gemeinsame fachliche
Dienste; kleine, klar begrenzte Plattformadapter für Systemintegration.
Die nativen Oberflächen sind kein zweiter fachlicher UI-Zweig: Befehle,
Auswahl, Navigation, Parameter, Validierung und Datenhaltung bleiben gemeinsam.

| Bereich | Windows | macOS |
|---|---|---|
| Hauptmenü | Menü im Fenster gemäß Windows-Konvention | Native systemweite Menüleiste mit App-, Datei-, Bearbeiten-, Fenster- und Hilfe-Konventionen; kein zweites Menü im Fenster |
| Fensterrahmen | Windows-Titelleiste/Steuerelemente rechts | Native Ampelknöpfe links, Schließen/Minimieren/Zoom bzw. Vollbild |
| Maximieren/Vollbild | Windows-Arbeitsfläche; Taskleiste respektieren | Native macOS-Fenster- und Vollbildmechanik (einschließlich Spaces und Rückkehr); Dock/Menüleiste gemäß Systemverhalten |
| Mehrfenster | PCasa-Fensterbefehle und Anordnung/Undo | Dieselben Befehle in nativer Fensterintegration; macOS-typische Fenster-/App-Lebensdauer |
| Tastatur/Fokus | Strg-/Windows-Konventionen | Cmd-/Option-/macOS-Konventionen und Standardbefehle; keine blinde Ersetzung sämtlicher Strg-Tasten |
| Datei-/Ordnerdialoge, Öffnen/Freigeben | Systemdialog, Explorer, Windows-Shell | Native Dialoge, Finder, macOS-Systemdienste |
| Einstellungen, Beenden, Info | Windows-typische Menüs | App-Menü, Anwendungseinstellungen, Cmd+, / Cmd+Q; App- und Fenster-Schließen getrennt behandeln |
| Galerie, Ordnerbaum, Viewer, Seitenleisten und PCasa-Dialoginhalte | PCasa-Design | Dasselbe PCasa-Design und dieselben fachlichen Funktionen |

Die konkrete Avalonia-Anbindung erst anhand der verwendeten Version und
der tatsächlichen Plattform-APIs festlegen. Native Möglichkeiten bevorzugen;
keine nachgemalten Ampelknöpfe oder künstliche Mac-Menüleiste. PCasa-spezifische
Fensterbefehle (neues Fenster, Anordnung/Undo) passend integrieren, ohne
Systemelemente zu duplizieren. Alle Bedienkonventionen und Übergänge auf
echten Windows- und Mac-Rechnern prüfen, einschließlich Mehrfenster,
Vollbildwechsel, Menübefehlen, Tastaturkürzeln und HiDPI.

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

## Nächster Arbeitsschritt und Übergang zur Portierung

1. **Stufe 1 abschließend nachinventarisieren.** Ausgangspunkt ist die aktuelle
   produktive WPF-Version, die ältere SQLite-Inventur und der dokumentierte
   Abschlusskandidat Alpha.192 (damals CI grün, Praxisabnahme offen).
   Alle seitdem neu hinzugekommenen/geänderten Schreib- und Annahmepfade
   abgleichen (u. a. KI-/externe Ergebnisübernahme, virtuelle Ordner,
   portable RAW-Verknüpfungen, Mehrfensterbetrieb und Taskmanager).
   Nur belegte Restarbeiten korrigieren; keine Wiederholung bereits
   nachgewiesener Konsolidierung. Abschlussnachweis und Praxisabnahme
   nach ursprünglichem Fahrplan; Stufe 2 nicht vor dessen Freigabe.
2. **Stufen 2–5 nacheinander in der produktiven Windows-Codebasis**
   abschließen, jeweils mit portablem gemeinsamen Vertrag, Tests und
   normalen Windows-Releases. Windows-spezifische Zugriffe dort abgrenzen,
   wo sie tatsächlich bestehen. Keine plattformabhängige I/O- oder
   Scheduler-Zweitimplementierung. Keine rein vorsorgliche Komplettrefaktorierung.
   Neue fachliche Änderungen in der Inventur nachführen.
3. **Stufe 6 und produktive Avalonia-Portierung gemeinsam**: aktuelle
   führende gemeinsame Dienste nutzen; zunächst native Menü-/Fensterhülle
   und Katalog/Galerie/Viewer einschließlich Zähl-/Navigationsverträgen,
   anschließend die übrigen Funktionen nach Inventur in überprüfbaren
   Bereichen. Gemeinsame Präsentations-/Befehlslogik von WPF unabhängiger
   machen, nicht zwei vollständige GUI-Konsolidierungen durchführen.
   WPF bleibt die produktive Windows-Oberfläche, Avalonia bis zur Freigabe
   separat. Schreibende Avalonia-Tests nur mit separaten Testkatalogen und
   Testdateien, nicht dem produktiven SMB-Katalog.
4. **Stufe 7**: Altpfade erst nach nachgewiesener Gleichwertigkeit und
   Abnahme entfernen. Die bestehende produktive Windows-Version bleibt
   bis zur ausdrücklichen Entscheidung über eine Ablösung erhalten.

Der nächste Entwicklungsauftrag ist daher keine weitere vollständige
Prototyp-Runde, sondern der nachgewiesene Abschluss von Stufe 1 bzw. der
Start von Stufe 2, falls Stufe 1 nach Prüfung bereits vollständig erfüllt
ist. Die Machbarkeit auf Intel Mac ist belegt; weitere Plattformtests
während der Konsolidierung bleiben gezielt und getrennt.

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
Bis dahin ist WPF die produktive Windows-Version. Intel-Mac (bereits
vorhandenes Praxis-Testgerät) und Apple Silicon jeweils auf realer Hardware
und mit den passenden nativen Abhängigkeiten abnehmen; aus dem Intel-
Machbarkeitstest keine Apple-Silicon-Freigabe ableiten. Linux anschließend. Keine feste
Terminzusage vor Auswertung des Prototyps.
