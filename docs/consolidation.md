# Konsolidierung ab Alpha.154 (Stand Alpha.162)

Eine Verantwortung, eine führende Implementierung, ein verbindliches Regelwerk. Kein neuer globaler Lock, kein universeller Dienst.

| Verantwortung | Führende Implementierung / Stand |
| --- | --- |
| Vollständiger Datei-SHA-256 und verifizierte Metadaten-Hashtransition | ContentHashService, benutzt von Import/Snapshot, Metadaten, Galerie-/Ordnertransfer, dauerhaftem Publizieren und Undo. Die Katalogtransaktion bleibt atomar; formatbezogene und Pixel-Prüfsummen sind eigenständige Nachweise. |
| Interne Arbeitsdateien | CatalogMediaFormats: exakte reservierte GUID-Muster für .pcasa-metadata und .pcasa-edit, Ablehnung bei Auftragsannahme und revisionssichere Bereinigung historischer automatischer Aufträge. |
| Automatischer Datei- und Löschabgleich | Gemeinsames Ordnerpaket, vorhandene persistente Einzelrevisionen als Mitglieder. Alte echte Löschaufträge bleiben erhalten. |
| Katalogpublikation von Metadaten | MetadataCatalogRevision: gemeinsamer, revisionsgesicherter Dateistempel, EXIF-Publikation bzw. EXIF-Stempel und bestätigter Schreibnachweis für Tags, GPS und Aufnahmedatum; gemeinsame EXIF-Publikation auch beim Import, mit unverändertem Revisionsschutz. |
| Metadaten-Transport | MetadataFileWriter besitzt die gemeinsame Transportentscheidung und SHA-256-Nachweisbildung; ExifTool-Session führt nur den nativen Edit aus. Bestehende Format-/SMB-Abgrenzung unverändert. |
| Original-Schreibfehler | OriginalWriteFailurePolicy: nachgewiesene Struktur-/Integritätsfehler sofort parken, bestätigte Originalabwesenheit gesondert behandeln, Quellenfehler ohne Versuchszähler zurückstellen, sonst begrenzt erneut versuchen. Fehlerledger und Scheduler behalten ihre getrennten Zuständigkeiten. Keine automatische Reaktivierung alter Schreibfehler. |
| Dateirevision | SourceRevisionPolicy: identische Größen-/Zeitstempelregeln für Inventur und Scanner; explizite historische Ausnahme für Decoderfehler. |
| Auftragslöschung | Automatische Dateipakete werden gemeinsam in einer Transaktion verworfen, einschließlich ihrer Scheduler-Platzierungen. Gemeinsames CatalogWriteGate auch für Annahme, Quittierung, Abschluss und Bestandsprüfungs-Commit. Andere Löschoperationen werden bei Mehrfachauswahl sequenziell ausgeführt. |
| Auftragsannahme | AutomaticChangeAdmission verwirft eindeutig gegenstandslose neue Watcher-Meldungen vor der Persistenz: nicht katalogisierte Löschpfade, bereits wieder vorhandene lokale Pfade und inzwischen verschwundene, nicht katalogisierte lokale Datei- und Verzeichnisneuanlagen. Explizite Reparatur-/Hash-Aufträge, unbekannte Zustände und Fernzugriffe bleiben konservativ behandelt. |
| Nachweislich erledigte Reparaturen | GpsSourceIntegrityAudit nutzt dieselbe EXIF-/GPS-Evidenz beim Auffinden und erneuten Bewerten reiner Reparaturaufträge. Aktuelle Revision, Importzustand und offene Hash-Anforderungen werden geprüft; neue/zusammengefasste externe Änderungen bleiben erhalten. |
| EXIF-Lesesitzung | Ein ExifTool-Leser pro automatischem Dateipaket statt pro Datei, mit unverändertem Antwort-/Pfadschutz. Dateigenaue Ergebnisdiagnose. |
| Thumbnail-Reparatur | Gleiche gezielte Projektion wie manueller Vorschauwechsel; vorhandene Fehlerplatzhalter werden ersetzt, strukturelle Sortieränderungen bleiben dem normalen Galerieabgleich vorbehalten. |
| Ordnerkopie | Dateifortschritt nach unabhängiger Hash-Verifizierung, unveränderlicher Quell-/Zielpfad im TM, getrennte Messung von Kopie, Hash, Publikation und Katalogregistrierung. Native Kopiersemantik einschließlich Windows-Zusatzdatenströmen bleibt bis zum nachgewiesenen gleichwertigen Ersatz erhalten. |
| SQLite-Admission | Auch Bestandsprüfungs-Frontier und Verzeichnisregistrierung verwenden den vorhandenen CatalogWriteGate, nie über Netzwerk-I/O hinweg. |
| Automatische Altaufträge | Pro Pfad gemeinsam ausgewertete Änderungs-/Löschmeldungen, atomare revisionssichere Quittierung, unveränderte Dateien über den bestehenden Scanner-Schnellpfad, aggregierte Diagnose Automatic.PackageReconcile. Keine pauschale Löschung unbekannter Aufträge. |
| Auswahlmodell | GallerySelection verwaltet optional mitwachsende Gesamtauswahl in der Gesichtsprüfung, normale Galerie-Auswahl bleibt Momentaufnahme. |
| Dateizustand | SourceFilePresence: gemeinsame Prüfung für Dateien und Verzeichnisse. Fehlende Unterpfade nur bei expliziten Fehlermeldungen und erreichbarem Verzeichnis innerhalb einer vorhandenen überwachten Wurzel bestätigen. Keine Katalogentfernung bei unbekanntem Zustand. |
| Wiederaufnahme automatischer Aufträge | AutomaticRetryReadiness: zurückgestellte Identitäten bleiben sichtbar und bis zur vorhandenen Wiederholungsfrist nicht ausführbar. Der reguläre Monitor weckt sie wieder; keine zusätzliche Queue oder Timer. Sofort ausführen übergeht die Frist. Die Frist ist sitzungslokal; Neustart darf einmal neu prüfen. |
| Verschwundene Verzeichnisse | Bei nachgewiesener Abwesenheit Katalogbedarf prüfen; erledigte Verzeichnismeldung und zugehörigen Inventory-Cursor gemeinsam und revisionsgesichert entfernen. Keine pauschale Löschung, keine Änderung der überwachten Wurzel. |
| Eigene Dateiänderung vs. Referenzprüfung | Eigene Watcher-Meldung kann mit bestätigtem Receipt verworfen werden, auch wenn eine separate Inhaltsprüfung bereits dauerhaft vermerkt ist. Die Inhaltsprüfung selbst darf dadurch nicht ausfallen. |
| Fehlender oder abweichender Referenzhash | Explizit unterschiedliche Diagnose; keine ungeprüfte Übernahme. Einmalige gezielte Prüfung der alten Katalogrevision bleibt erforderlich. |

Alpha.160: Geparkte Auftragsfehler werden in einer eigenen Ansicht derselben Scheduler-Projektion gezeigt; Einzeldateiaktionen nutzen den vorhandenen Schreibfehlerdialog. Nur explizite Wiederholungsanforderungen oder erkannte Transportfehler erhalten automatische Fristen. Die Rezeptkonstruktion darf Ausführungsfehler nicht erneut quittieren. Ein exakter vorhandener SHA-256-Nachweis kann eine historische Verifikationsvormerkung ohne erneute Dekodierung bestätigen; fehlende oder abweichende Referenzen behalten den abgesicherten Katalogabgleich. Beim nachgewiesenen MPF-Zweibildprofil darf auch die bearbeitete Arbeitsdatei ihre zwei relocierbaren Indexfelder rekonstruieren, sofern die übrige Indexidentität, Bilddaten und Metadatenprüfungen unverändert bleiben. Externe Speicherentscheidungen können nach einem geparkten Fehler über dieselbe persistente Identität wiederholt oder verworfen werden.

Alpha.161: Echte einmalige Hochstufungen werden im vorhandenen Scheduler-Order-Ledger erkannt; Abschluss unpromoteter Jobs hat keinen Datenbankzugriff. Reihungs-, Hochstufungs- und Pausierungsänderungen werden über den bestehenden CatalogWriteGate außerhalb des Scheduler-Zustandslocks gespeichert. Reine historische Reparaturmeldungen bleiben in derselben Paketidentität auf Idle-Priorität; gemischte Pakete bearbeiten tatsächliche Änderungen zuerst. Eine bereits mit dem aktuellen Decoder geprüfte unveränderte Fehlerrevision erledigt auch einen alten reinen Decoder-Receipt ohne erneute Dekodierung. Ein bestätigter Metadatenwechsel ohne gültigen Nachweis markiert einen vorhandenen Hash zur gezielten Verifikation. Fehlende historische Hashs werden weiterhin nur bei konkretem Verarbeitungsbedarf sicher aufgebaut, nicht durch eine globale Migration. Namensabgleich liest den bounded reference frontier einmal pro Transaktion; die Schwellenwerte und gespeicherten Vergleichspaare bleiben unverändert. Tag-/Personen-Vervollständigung verwendet die vollständigen Treffer der bestehenden Suchsemantik und virtualisierte, scrollbar erreichbare Listen.

Manuelle Auftragsidentitäten, Schreibfehler, MPF-Schutz, Transaktions-/Generationsschutz und unabhängige Rückleseprüfung der übertragenen Datei bleiben erhalten. Keine pauschale Datenbankbereinigung oder Neuindizierung.

## Weiterer Inventur- und Konsolidierungsumfang

Direkter gegenüber abgesichertem Metadaten-Schreibpfad (Entscheidung zentralisiert, Format- und Leistungs-/Sicherheitsvergleich noch offen), weitere Katalogpublikationen, vollständige Inventur übriger SQLite-Schreibtransaktionen (inkl. Scheduler-Journal und UI-Schreibpfade), übrige Dateizugriffe und Cache-Entscheidungen, GUI-Auswahl/Befehle/Filter/Vorschauen sowie Personen-/Gesichtsdienste. Alte Implementierungen erst nach nachgewiesener Aufruf- und Testabdeckung entfernen. Dieser Stand umfasst sechs abgrenzbare Konsolidierungsstufen, keine vollständige Refaktorierung der Anwendung.

## Verbindlicher Konsolidierungsfahrplan

1. SQLite-Schreibzugriffe (Alpha.162: Inventur und erste durchgängige Umstellung; Prüfung der restlichen Sonderpfade und Praxistest offen).
2. Dateilese-, Schreib- und Kopiervorgänge.
3. Cache- und Invalidierungsmechanismen.
4. Auftragserzeuger und Scheduler.
5. Fachliche Dienste.
6. GUI-Funktionen.
7. Nachweislich redundante Altimplementierungen entfernen.

Die Stufen werden nacheinander bearbeitet. Pro Stufe: Quellcode-Inventur, Verantwortlichkeit, Umstellung, Regressionstests, dokumentierte Ausnahmen und Praxistest vor dem Übergang zur nächsten Stufe. Die SQLite-Inventur ist in [sqlite-write-inventory.md](sqlite-write-inventory.md) dokumentiert. Keine Änderung der Auftragsidentität, keine neue Scheduler-Warteschlange und kein Katalogneuaufbau in Alpha.162.
