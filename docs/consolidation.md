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

Direkter gegenüber abgesichertem Metadaten-Schreibpfad (Entscheidung zentralisiert, Format- und Leistungs-/Sicherheitsvergleich noch offen), weitere Katalogpublikationen, vollständige Inventur übriger SQLite-Schreibtransaktionen (inkl. Scheduler-Journal und UI-Schreibpfade), übrige Dateizugriffe und Cache-Entscheidungen, GUI-Auswahl/Befehle/Filter/Vorschauen sowie Personen-/Gesichtsdienste. Alte Implementierungen erst nach nachgewiesener Aufruf- und Testabdeckung entfernen. Dieser Stand umfasst sieben abgrenzbare Konsolidierungsstufen, keine vollständige Refaktorierung der Anwendung.

## Verbindlicher Konsolidierungsfahrplan

1. SQLite-Schreibzugriffe (Alpha.162: Inventur und erste durchgängige Umstellung; Prüfung der restlichen Sonderpfade und Praxistest offen).
2. Dateilese-, Schreib- und Kopiervorgänge.
3. Cache- und Invalidierungsmechanismen.
4. Auftragserzeuger und Scheduler.
5. Fachliche Dienste.
6. GUI-Funktionen.
7. Nachweislich redundante Altimplementierungen entfernen.

Die Stufen werden nacheinander bearbeitet. Pro Stufe: Quellcode-Inventur, Verantwortlichkeit, Umstellung, Regressionstests, dokumentierte Ausnahmen und Praxistest vor dem Übergang zur nächsten Stufe. Die SQLite-Inventur ist in [sqlite-write-inventory.md](sqlite-write-inventory.md) dokumentiert. Keine Änderung der Auftragsidentität, keine neue Scheduler-Warteschlange und kein Katalogneuaufbau in Alpha.162.

## Verbindliche Abschlussregel (12.12.2026)

Keine Vertagung innerhalb einer Konsolidierungsstufe, unabhängig von der zunächst vermuteten Bedeutung eines Befunds. Eine Stufe gilt erst als abgeschlossen, wenn:

- der gesamte relevante Quellcode untersucht wurde;
- sämtliche festgestellten Redundanzen und Umgehungen beseitigt wurden;
- alle betroffenen Aufrufpfade überprüft wurden;
- bewusst unterschiedliche Implementierungen technisch begründet und dokumentiert sind;
- keine offenen Restarbeiten mehr existieren;
- die Regressionstests bestanden sind;
- der Praxistest erfolgreich war.

Vollständigkeit vor Entwicklungstempo; die Zahl erforderlicher Releases ist unerheblich. Auch bereits konsolidierte Bereiche werden auf verbliebene Altimplementierungen überprüft. Ein zentraler Mechanismus, den nicht alle relevanten Routinen benutzen, ist keine abgeschlossene Konsolidierung. Stufe 1 bleibt offen; Stufe 2 beginnt erst nach vollständiger Freigabe.

### Aktueller Befund: Navigation nach Bildspeicherung

Anforderung: Nach dem Speichern einer Bildbearbeitung muss ein Klick aufs Bild die Rückkehr zur Galerie ohne Warten auf die eigentliche Schreiboperation erlauben. Im Stand Alpha.162 ruft `MainWindow.EditSession.SaveEdits` den Scheduler `EnqueueDurableRecipeAsync` auf; dieser führt `journal.Put` synchron vor dem Start des Hintergrundtasks aus. Damit besteht trotz des Methodennamens ein synchroner SQLite-Annahmepfad aus WPF. `ConfirmCropExit` erlaubt dagegen grundsätzlich die Navigation bei einem laufenden internen Speicherauftrag, unterscheidet aber nicht sauber zwischen noch nicht dauerhaft angenommener und bereits persistierter Bearbeitung. Diese Befunde sind in Stufe 1 zu untersuchen und abzusichern; die konkrete Laufzeitursache der gemeldeten Verzögerung ist noch nicht nachgewiesen. Keine zweite Auftragsidentität, keine Aufgabe des dauerhaften Journals, keine Verlustmöglichkeit bei abgelehnter Annahme. Der bestehende Doppelklick-/Zoom-Vertrag bleibt erhalten. Regression: Navigation bei blockierter SQLite-Schreibzulassung und bei langsamem Originalschreiben, Fehler bei Annahme, Neustart/Wiederherstellung, keine Doppelannahme, keine ungefragte Rückkehr in den Viewer nach Jobabschluss. Weitere Dateitransport- und Cachepfade werden gemäß Fahrplan untersucht, nicht als Ersatz für die Beseitigung der UI-/SQLite-Kopplung in Stufe 1.

Alpha.163: Asynchrone SQLite-Annahme für interne Bildbearbeitung mit getrenntem Annahme- und Abschluss-Task. Vor Annahme bleibt der Entwurf erhalten; ein bereits gewünschter Galerie-Rücksprung wird nach Annahme ausgeführt, ohne auf Dateioperation und Katalogisierung zu warten. Verzeichnisbereinigung nutzt bestätigte Abwesenheit außerhalb der Transaktion und eine revisionsgebundene Löschung unter der bestehenden Schreibzulassung. Übrige WPF-Annahmepfade, Lebenszyklusprüfung, sofortiger Rücksprung auch bei blockierter Annahme und externe Bearbeitung bleiben offene Befunde derselben Stufe. Keine Freigabe, bis Regressionen und Praxis bestätigt sind.

## Alpha.164 – Messwertbasierte Korrektur der Ordnerkopie und Dateisperren

Praxistest Alpha.163: Galerie-Rücksprung beim internen Speichern ohne Delay bestätigt. Ordnerkopie S: → C: 14 Dateien, 124,404 s Materialisierung, davon 102,215 s Quellenhash; lokale Katalogisierung 3,160 s. Neue Kopieraufträge verwenden das zentrale Copy/Hash-Verfahren für nachweislich einfache Datenströme und den nativen Pfad bei zusätzlichen Streams, besonderen Attributen oder fehlendem Nachweis. Altrezepte und Ordner-Verschieben behalten atomare Gesamtbaum-Semantik; dieselbe verifizierte Dateikopierfunktion wird verwendet. Neue Ordnerkopien erhalten einen sichtbaren, atomar angelegten Zielordner, ein persistiertes Manifest und vorhandene GalleryTransfer-Receipts je Eintrag. Geprüfte Dateien werden einzeln veröffentlicht/katalogisiert; Wiederanlauf überspringt indexierte Einträge, unklare Zielkollisionen werden nie überschrieben. Nach Beginn nur pausierbar, um offene Eigentumsnachweise nicht zu verwerfen. Win32 32/33 führen über vorhandenen Scheduler-Retry zur erneuten Ausführung derselben Identität. Speichern, Löschen und Umbenennen wahren die chronologische Reihenfolge bei gemeinsamen Pfaden. Keine neue Queue. Der Kopierabschluss vermeidet einen erneuten kompletten Baumaufbau bei bereits dargestelltem Ziel; getrennte Zeitmessung Folder.CopyProjectionTiming. Vollständige pfadbezogene Auftragsabhängigkeiten aller übrigen Auftragstypen, reale UI-Latenz nach Abschluss und Wiederverwendung vorhandener Katalogdaten sind noch nicht nachgewiesen; Stufe 1 bleibt offen, keine Freigabe ohne Praxis und CI.

## Alpha.165 – Physisches Löschen und Wiederanlage

Alpha.164-Praxis: Kopieren nach Pictures\\1999-04 scheitert vor Materialisierung an der Zielprüfung. Vorheriger erfolgreicher physischer Löschauftrag für genau diesen Zielpfad ist im Log belegt; die alte Routine erzeugte eine persistente Ausschlussregel. Die konkrete SQLite-Regel ist nicht aus dem Log beweisbar. Physische Unterordnerlöschung bestätigt zuerst die Dateisystemabwesenheit, entfernt anschließend im gemeinsamen Katalogcommit die pfadgebundenen Einträge/Regeln und invalidiert alte Scans. Keine neue Ausschlussregel, keine Änderung an Geschwister-/Vorfahrenregeln. Bei ausdrücklich erneut angelegten/kopierten, nachweislich abwesenden Zielen mit überwachtem Elternordner dürfen alte Regeln nur bei passendem abgeschlossenem physischem Löschrezept und ohne neuere Regelentscheidung bereinigt werden. Ohne Nachweis keine automatische Aufhebung. Eine ausdrücklich wiederholte identische Kopie reaktiviert das bestehende Rezept, sofern vorhanden; nur ungestartete identische zurückgestellte Dubletten werden verworfen. Bestehende progressive Kopie bleibt erhalten. Regressionen für Löschen/Neuanlage und Legacy-Nachweis hinzugefügt; CI und Praxis ausstehend, Stufe 1 bleibt offen.
