# Konsolidierung ab Alpha.154

Eine Verantwortung, eine führende Implementierung, ein verbindliches Regelwerk. Kein neuer globaler Lock, kein universeller Dienst.

| Verantwortung | Führende Implementierung / Stand |
| --- | --- |
| Vollständiger Datei-SHA-256 und verifizierte Metadaten-Hashtransition | ContentHashService, benutzt von Import/Snapshot, Metadaten, Galerie-/Ordnertransfer, dauerhaftem Publizieren und Undo. Die Katalogtransaktion bleibt atomar; formatbezogene und Pixel-Prüfsummen sind eigenständige Nachweise. |
| Interne Metadaten-Arbeitsdateien | CatalogMediaFormats: exaktes reserviertes GUID-Muster, Ablehnung bei Auftragsannahme und revisionssichere Bereinigung historischer automatischer Aufträge. |
| Automatischer Datei- und Löschabgleich | Gemeinsames Ordnerpaket, vorhandene persistente Einzelrevisionen als Mitglieder. Alte echte Löschaufträge bleiben erhalten. |
| Dateizustand | SourceFilePresence: nachweislich vorhanden, nachweislich fehlend, unbekannt. Keine Katalogentfernung bei unbekanntem Zustand. |
| Eigene Dateiänderung vs. Referenzprüfung | Eigene Watcher-Meldung kann mit bestätigtem Receipt verworfen werden, auch wenn eine separate Inhaltsprüfung bereits dauerhaft vermerkt ist. Die Inhaltsprüfung selbst darf dadurch nicht ausfallen. |
| Fehlender oder abweichender Referenzhash | Explizit unterschiedliche Diagnose; keine ungeprüfte Übernahme. Einmalige gezielte Prüfung der alten Katalogrevision bleibt erforderlich. |

Manuelle Auftragsidentitäten, Schreibfehler, MPF-Schutz, Transaktions-/Generationsschutz und unabhängige Rückleseprüfung der übertragenen Datei bleiben erhalten. Keine pauschale Datenbankbereinigung oder Neuindizierung.

## Weiterer Inventur- und Konsolidierungsumfang

Direkter gegenüber abgesichertem Metadaten-Schreibpfad, gemeinsame Katalogpublikation pro Revision, übrige Dateizugriffe und Cache-Entscheidungen, GUI-Auswahl/Befehle/Filter/Vorschauen sowie Personen-/Gesichtsdienste. Alte Implementierungen erst nach nachgewiesener Aufruf- und Testabdeckung entfernen. Dieser Stand ist eine erste abgrenzbare Konsolidierung, keine vollständige Refaktorierung der Anwendung.
