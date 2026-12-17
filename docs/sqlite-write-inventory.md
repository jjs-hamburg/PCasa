# Stufe 1 – SQLite-Schreibzugriffe (Alpha.162)

## Basis und Regel

Statische Inventur aller 281 C#-Quelldateien unter src/ auf Transaktionsbeginn, SQL-Schreibaufrufe und ausgewählte Aufrufstellen, Basis Alpha.161 (b26945ff49e363e47d3077112ad074dfc1486923). Das ist keine dynamische Vollständigkeitsgarantie. Keine Änderung des SQLite-Schemas, keine Neuerfassung des Katalogs.

Die führende Schreibzulassung ist LocalDatabase.EnterCatalogWrite: ein Gate je Datenbankpfad, manuelle Zulassung vor Hintergrundzulassung. Sitzungen mit bereits geöffneter Verbindung benutzen dasselbe Gate über EnterCatalogWriteForConnection. Gate erst vor dem Transaktionsbeginn, nach Commit/Rollback freigeben, niemals über Netzlaufwerkszugriffe, ExifTool oder Bilddekodierung halten. Bestehende SourceFileLocks und CacheLock behalten ihren fachlichen Schutz; Reihenfolge: Quell-/Cache-Schutz vor Schreibzulassung vor SQLite-Transaktion. Keine zweite Zulassung in SQL-Hilfsroutinen, die bereits eine Transaktion des Aufrufers erhalten. Lesesnapshots und TEMP-Tabellen benötigen keine Katalog-Schreibzulassung. Scheduler-Zustandslock nicht beim Warten auf Schreibzulassung halten.

## Inventur und Umstellung

| Bereich / Verantwortung | Stand Alpha.162 |
| --- | --- |
| LocalDatabase / CatalogWriteGate | Identische pfadbezogene Zulassung auch für bereits geöffnete Katalogverbindungen; Schema-Initialisierung separat. |
| ImageCatalogRepository / CatalogScanSession | Transaktionslebensdauer einschließlich Rollback an Gate gebunden; Verschiebungsintents zugelassen. |
| BrowseCacheRepository / BrowseCacheWriteSession | Gate für Indexmutationen und Batches; vorbereitete Pack-Anhänge vor dem SQLite-Commit. |
| BrowseThumbnailProfileRepository | Profiländerung zugelassen. |
| FolderRepository | Quellen, Pausierungen, Import-/Review-Cursor, Scan-Epochen und Ausschlussentscheidungen zugelassen; bestehende automatische Paketannahme und Quittierung unverändert. |
| FolderManagerSelectionService | Auswahl, Ausschluss und Bereinigung mit bestehendem CacheLock und Gate. |
| CatalogInventoryCheck | Kurze Frontier-Transaktionen bereits mit Gate; unverändert. |
| CatalogRenameService | Intents, Quelleninvalidierung und Pfad-Rebase zugelassen. |
| CatalogRemovalService | Kataloglöschung, Wartungsquittierung und kurze Packindex-Commits zugelassen; TEMP-Vorbereitung und physische Bereinigung getrennt. |
| DurableGalleryTransferJournal | Transfer-Quittierungen und Relocation-Intents zugelassen. Konstruktor-DDL separat prüfen. |
| DurablePackageJournal | Zustandswechsel, Retry, Cursor, Löschung und Migration zugelassen; UpdateActivePayload als gemeinsamer Rezept-Publikationspfad. |
| PCasaScheduler / SchedulerTaskOrderStore | Pause und Löschannahme ohne SQLite-Wartezeit im Zustandslock; bestehende Placement-Zulassung erhalten. Löschreservierung ist keine neue Auftragsidentität. |
| OriginalWriteFailureRepository | Fehlerledger, Löschung und bestehende Migrationen zugelassen. |
| TagCatalogOperations | Schreibabsicht, Unsicherheitsmarkierung und finale Bestätigung zugelassen; Originalzugriff bleibt außerhalb. |
| GpsCatalogOperations / FilenameCaptureDateWriter / explizite Datumsfelder | Finale revisionsgeschützte Metadatenpublikation zugelassen; native Bearbeitung davor. |
| PersonContactStore / PersonRegister / PersonTagOperations | Kurze Katalogmutationen zugelassen; Benachrichtigung nach Transaktionsabschluss. |
| FaceCatalogRepository / FacePersonOperations / FaceRegrouping | Bereits vorhandene Schreibzulassung und Vergleichslogik erhalten. |
| MetadataCatalogRevision / ContentHashService / OriginalFileMutationReceipts / FaceVectorGrouping / GalleryProjectionStore | Transaktionsinterne Helfer: kein zweiter Gate-Erwerb. |
| WPF-Bildpublikation / Rotation | Gemeinsamer Rezept-Publikationspfad statt doppelter SQL-Updates. |
| DatabaseMaintenance / LocalDatabase.Initialize | Sonderlebenszyklus (Start, exklusive Wartung, Wiederherstellung): nicht blind durch zusätzliche Transaktionsleases über Datei-I/O sperren. |

## Nachweise und noch offene Freigabe

Regression SharedWriteAdmission: dieselbe Katalogdatei über zwei LocalDatabase-Instanzen, blockierter Journal-Schreiber bei offenem Scan-Batch, paralleles Lesen, Freigabe nach Rollback, Abbruch beim Warten, nachfolgender Commit. Bestehende Regression PromotionCompletionAdmission und weitere Scheduler-/Katalogtests bleiben erhalten.

Vor Abschluss der Stufe 1 noch prüfen: synchrone dauerhafte Auftragsannahme aus WPF (unter Erhalt der Annahmeidentität und LIFO-Reihenfolge), weitere UI-Aufrufstellen, Lebenszyklus von Initialisierung/Wartung/Restore und die Verzeichnisbereinigung PruneMissingCreatedDirectories, deren Existenzprüfung noch innerhalb der Transaktion liegt. Keine Abschwächung dieser Existenzprüfung auf Verdacht. Die statische Inventur ersetzt weder Build noch Laufzeittests; Praxistest mit großer Datenbank und konkurrierender Gesichtszuordnung/Import/TM-Aktion erforderlich. Stufe 2 beginnt erst nach Freigabe von Stufe 1.

## Nachinventur 12.12.2026 (Basis 52a071ca)

- `FolderRepository.PruneMissingCreatedDirectories`: bestätigter Gate-Bypass. Die Löschtransaktion beginnt unmittelbar mit `db.BeginTransaction()` ohne `EnterCatalogWrite`; zudem befindet sich `Directory.Exists(candidate)` innerhalb der Transaktion. `RegisterCreatedDirectory` verwendet dagegen bereits die gemeinsame Zulassung. Eine sichere Korrektur muss Neuregistrierung und zwischenzeitliches Wiederanlegen berücksichtigen; eine bloße Verlagerung der Existenzprüfung oder ein zusätzlicher Gate-Erwerb um den bisherigen Block reicht nicht aus. Kein Löschen bei unbekanntem Quellenzustand.
- `PCasaScheduler.EnqueueDurableRecipeAsync`: `journal.Put` läuft vor `Task.Run` synchron auf dem Aufrufer. `MainWindow.EditSession.SaveEdits` ruft die Methode auf dem Dispatcher auf. Die gemeinsame Annahme muss asynchron werden, ohne die bestehende Annahmeidentität, Reihenfolge, Wiederherstellung und Fehlerbehandlung zu ändern. Die Navigation ist vom eigentlichen Schreiben und von einer blockierten Annahme zu entkoppeln; bei Fehlern darf eine noch nicht dauerhaft angenommene Bearbeitung nicht verloren gehen. Siehe verbindliche Anforderung in `consolidation.md`.
- Status: Befunde nachgewiesen, noch nicht implementiert oder durch Regressionstests freigegeben. Keine Freigabe von Stufe 1.

## Alpha.163 – Umsetzungsschritt (Stufe bleibt offen)

- Interne Bildbearbeitung: Kataloglookup und dauerhafte Rezeptannahme verlassen den Dispatcher; Annahme und Ausführung sind getrennte Tasks. Ein Klick während der noch nicht bestätigten Annahme wird gemerkt, um einen nicht persistierten Entwurf nicht zu verlieren. Nach Annahme wartet die Rückkehr nicht auf das Originalschreiben. Kein neuer Scheduler, keine neue Auftragsidentität. Andere Rezeptaufrufer bleiben unverändert und sind weiterhin zu prüfen.
- Verzeichnisbereinigung: gemeinsame Schreibzulassung, bestätigte Abwesenheit und Wiederholungsprobe vor der Transaktion; CAS auf Registrierungszeit schützt zwischenzeitliche PCasa-Neuregistrierung. Keine Dateisystemabfrage in der Löschtransaktion. Externe Dateisystemänderungen nach der Probe sind nicht atomar mit SQLite; weitere Prüfung der Registrierungspfade ist erforderlich.
- Neue Regressionen: AsyncRecipeAdmission, CreatedDirectoryPruneAdmission. Build und Praxistest ausstehend; keine Stufenfreigabe.

Alpha.163 Korrektur: WPF-Smoke-Test modelliert getrennt die noch nicht persistierte Annahme (Entwurf erhalten, Galerie-Rückkehr vormerken) und den bereits angenommenen laufenden Schreibauftrag (Navigation zulässig, Entwurf nicht erneut rendern). Bearbeitungswerkzeuge sind während der Annahme und bei laufendem Auftrag derselben Bild-ID gesperrt. Vorgemerkter Galerie-Rücksprung erfolgt vor dem Abschlussbeobachter, auch bei bereits abgeschlossenem Ausführungstask. Kein Test entfällt. Erster Lauf: Build erfolgreich, WPF-Test scheiterte am bisherigen Ein-Flag-Modell; neue Freigabe ausstehend.

Alpha.164: neue Ordnerkopie verwendet vorhandene persistente Transfer-Receipts statt weiterer Auftragsidentitäten. Zielregistrierung vor Dateikopie, alle Dateisystemoperationen außerhalb SQLite-Schreibtransaktionen. Temporäre Dateisperren nutzen bestehenden Retry (HResult 32/33); automatischer Wiederanlauf derselben Identität, keine modale Meldung im gemeinsamen Dateiaktionspfad. Chronologische Abhängigkeiten für die drei getesteten Bildoperationen werden vor Ausführung aus dem Journal ermittelt. Weitere Pfadabhängigkeiten und UI-Abschlusslatenz bleiben offen. Regressionen ProgressiveFolderCopyRegression, FileLockRetryRegression und ImageFileDependencyRegression hinzugefügt; nicht lokal ausgeführt. Kopierabschluss vermeidet den redundanten vollständigen Baumaufbau, wenn das Ziel bereits dargestellt ist; Folder.CopyProjectionTiming misst Galerie und Baum separat.

Alpha.165: physische Löschung verwendet die zentrale CatalogRemovalService-Transaktion statt ChangeExclusion. Dateisystem-Abwesenheitsprüfung vor SQLite, Quellen-Generation und Scan-Epoche sowie pfadbezogene Katalog-/Regel-/Inventarbereinigung im gemeinsamen Write-Commit. Legacy-Reparatur auf explizite Wiederanlage und passenden abgeschlossenen Löschauftrag beschränkt; jüngere Regeln bleiben geschützt. Keine globale Migration. Tests PhysicalFolderDeleteRecreationRegression und LegacyPhysicalDeleteRepairRegression ergänzt. Build und Praxistest ausstehend.

Alpha.166: explizite Aktualisierung eines nachweislich fehlenden Unterordners verwendet CatalogRemovalService.RemoveMissing mit Quellen-Generation und die bestehende revisionierte PruneMissingCreatedDirectories-Routine mit Teilbaumbeschränkung. Keine globale Löschung von Ausschlussregeln, keine Negativannahme bei Offline-Quelle. Ordnerprojektion liest persistierte Leerordnerregistrierungen außerhalb Dispatcher; veraltete asynchrone Projektionsergebnisse werden verworfen. Unveränderte zentrale Schreibzulassung. Tests ScopedCreatedDirectoryPrune und VerifyDialogInteraction hinzugefügt. Reale UI-Latenz und ursprünglicher Rename-Zielzustand bleiben bis zur Praxis offen.

Alpha.167: AdmitDurableRecipeAsync und neuer AdmitDurablePackageAsync teilen eine kurze geordnete asynchrone Annahmekette. Kein zweiter Scheduler; die Annahmekette wartet nur auf das Journal, niemals auf die Ausführung. Dispose wartet auf eingereichte Annahmen vor Ende der DB-Lebensdauer. Weitere WPF-Aufrufer umgestellt (CaptureDates, FolderContext, Rename, GalleryFileOperations, ManualFolderScan); Transfer-Journal-Pruning verlässt Dispatcher. Sync-Aufrufer, Rotations-/Shutdown-Interaktion und Lebenszyklus-Wartung/Restore bleiben gesondert nachzuweisen. OrderedAsyncAdmissionRegression ergänzt, nicht lokal ausgeführt. Kein Abschluss der Stufe 1.

Alpha.168: zusätzliche UI-Rezept- und Paketannahmen (externe Bearbeitung, Panorama, GPS, Tags, Gesamtscan, Rotation, EXIF-Datum, Importfehler, GPX, Undo, Fehlerwiederholung) auf die vorhandene geordnete asynchrone Annahme umgestellt. Session-Annahmen aus ContactSync, FaceRecognition, FaceWorkMenu teilen dieselbe Sequenz. LocalDatabase.Initialize und DurableGalleryTransferJournal-Konstruktor-DDL verwenden das per-Katalog-Gate; interne Schemahelfer bleiben unter der Zulassung des Aufrufers. Offline-Optimierung/Restore/Reset besitzen nach bestätigtem Elternprozessende den bestehenden prozessübergreifenden Desktop-Mutex, der bereits während der Übergabe offen gehalten wird. Kein Gate über ZIP- oder Originaldatei-I/O. Regressionen für Initialisierung und gemeinsame Session-/Durable-Sequenz ergänzt. Noch offene Freigabe: verbleibende nicht direkt in MainWindow aufgerufene Dienst-/UI-Schreibpfade, Prüfung der shutdown-sicheren Lebensdauer und der Write-Gate-Umgehungen im gesamten aktuellen Quellbaum, CI und konkurrierender Großkatalog-Praxistest. Keine Freigabe allein aufgrund der statischen Befunde.


Alpha.169: Ordnerkopierziel von Überwachungszuordnung entkoppelt, vorhandene Transfer-Receipts und Schreibzulassung beibehalten; physische-only Kopien ohne Katalogregistrierung (OwnerId 0, kein Schemawechsel). WPF-Regression ergänzt. Vollständige aktuelle Nachinventur aller Schreib-/Shutdown-Pfade, CI und Großkatalog-Praxistest weiterhin nicht als erledigt nachgewiesen. Keine Freigabe von Stufe 1.

## Alpha.170 – Abschlusskandidat Stufe 1

Statische Nachinventur auf festem Stand Alpha.169 (`64b619975873e60af9ef2dc0767dd4a1be601598`): sämtliche 282 C#-Quelldateien unter src/ abgerufen und auf direkte Transaktions-/SQL-Schreibzugriffe, Katalogverbindungen und Auftragsannahme durchsucht. Treffer nach Aufrufkontext untersucht; reine Textsuche ist kein dynamischer Vollständigkeitsbeweis.

| Befund | Korrektur / Nachweis |
| --- | --- |
| SchedulerTaskOrderStore: DDL/Migration und Startbereinigung ohne gemeinsame Zulassung; öffentliche Mutationsmethoden konnten die Zulassung des Scheduler-Aufrufers umgehen. | Gemeinsames pfadbezogenes Gate auch hier; explizite interne UnderAdmission-Methoden nur für den bereits zugelassenen Scheduler. Pause-Aufhebung und Bereinigung in derselben Transaktion. InitializationWriteAdmission prüft sämtliche öffentlichen Mutationspfade unter konkurrierender Zulassung. |
| FaceDecisionCommitter und FaceAnalysisScheduler verwendeten eigene Task.Run-/Lock-Annahme. | Eine gemeinsame Annahmekette, keine zweite Queue. Rezeptvorbereitung/Identitätsprüfung in derselben geordneten Annahme; Callback und Ausführung außerhalb der Kette. Bestehende synchron benannte Kompatibilitätseinstiege delegieren an die gemeinsame Annahme. |
| Explizite Personverknüpfungen, Personentag-Klassifikation, Ordnermanager, Explorer-Aufnahme, Überwachungsentfernung und Ausschlussentscheidungen benutzten generische Enqueue/Run-Aufrufe. | Dieselbe nichtpersistente Session-Annahme; bestehende fachliche Transaktionen, Publikationsgrenzen und Identitäten bleiben erhalten. Auch Tag-Fehlerverwerfen verwendet die gemeinsame Session-Annahme. |
| Neun Commit-Benachrichtigungspfade in FaceCatalogRepository/FacePersonOperations hielten das Schreibgate nach Commit noch während der Benachrichtigung. | Gate vor Beobachtern freigeben; Commit vor Benachrichtigung erhalten. FacePersonOperationsTests prüft erneuten Gate-Erwerb im Beobachter. |
| Programmende sperrte die asynchrone Annahme erst bei DisposeAsync, nachdem GracefulShutdown bereits Dispatch eingefroren hatte. | Annahmesperre am Beginn des Shutdown; bereits eingereichte Annahmen vor GracefulDrain/Dispose bis zu ihrem Commit-/Fehlerabschluss abwarten, keine neue Annahme nach Sperre. ShutdownAdmissionRegression prüft blockierte Zulassung, Ablehnung und Erhalt des bestätigten Rezepts. |

Bewusste Abgrenzung: Leseverbindungen und verbindungslokale TEMP-Tabellen benötigen kein Schreibgate; SQL-Helfer mit übergebener Transaktion benutzen die Zulassung des Transaktionsbesitzers. Start-/Offline-Wartung nutzt die bereits konsolidierte exklusive Prozessübergabe. Hintergrund-Scans, Cachearbeit und technische Folgeoperationen bleiben beim bestehenden Besitzer und verwenden die gemeinsame SQL-Zulassung, ohne eine neue manuelle Auftragsidentität zu erzeugen. Die Reihenfolge- und Shutdown-Änderungen sind keine neue fachliche Ausführungsqueue. Keine Schemaänderung und keine Neuerfassung des Katalogs.

Abnahme: Die genannten statischen Korrekturen und Regressionen sind gemeinsam Bestandteil von Alpha.170. CI, tatsächliche Laufzeit-/Deadlock-Prüfung mit konkurrierenden Operationen und Großkatalog-Praxistest sind nicht ausgeführt; Stufe 1 ist erst nach erfolgreicher Abnahme freigegeben. Stufe 2 wurde nicht begonnen.

Alpha.171: Kopier-Receipt-Identität von änderbarer Katalogregistrierung getrennt; bestätigte physische Löschung beendet betroffene alte Rezepte über denselben Scheduler ohne zusätzliche Queue. Externe und interne Bildbearbeitung verwenden dieselbe Navigationsgrenze nach journalbestätigter Annahme. Hintergrundpublikation der Gesichtsprüfung während Haltegeste verzögert, nicht die Erkennung. Ergänzende WPF-/Katalogregressionen; CI und Praxisabnahme ausstehend.

Alpha.172: direkte Ordneranlage und gemeinsame verifizierte physische Kopierroutine; bestehende v2-Rezepte und Receipt-IDs unverändert. Deferred-Journal protokolliert Kopierfehler erst nach Transaktionscommit und Freigabe des Schreibgates. Taskmanager fragt bestehende Fehlerprojektion explizit neu ab; keine zusätzlichen persistenten Auftragsidentitäten. Regression für Fehlerprojektion nach Scheduler-Neustart. CI/Praxisabnahme ausstehend.


Alpha.185: vollständige manuelle Scanannahme über dieselbe geordnete asynchrone Annahmekette. Prüfung der fachlichen Identität vor neuer Journalaufnahme, Hochstufung über bestehendes Order-Ledger. Die nachgewiesenen Legacy-Dubletten werden vor Rekonstruktion unter LocalDatabase.EnterCatalogWrite in einer kurzen Transaktion bereinigt, der gültige Scanbeleg bleibt unter seiner alten Identität. Erstimport bleibt eine eigene persistente Verpflichtung und wird bei derselben Root-Anforderung priorisiert statt doppelt eingereiht. Keine Schreibzulassung auf Dispatcher, keine neue Scheduler-Ausführungsqueue oder Änderung des Bildbestands. Regressionen RepeatedManualScanAdmission und LegacyManualScanConsolidation ergänzt. Die statische Prüfung des geänderten Scan-/Prioritätspfads ersetzt keine vollständige erneute Quellbauminventur oder erfolgreiche Windows-CI und NAS-Praxisabnahme.


## Alpha.187 – Nachinventur und Abschlusskandidat Stufe 1

Fester Prüfstand Alpha.186 (`129df4c5ec7e768a87a74eb921e311fa0ee6fc42`). Der aktuelle Git-Baum enthält 284 C#-Dateien unter src/. Vergleich der Blob-IDs mit der dokumentierten Alpha.169-Gesamtinventur: 206 Dateien unverändert, 78 neue/geänderte Dateien erneut abgerufen und statisch auf Transaktionsbeginn, SQL-Schreibzugriffe, Auftragsannahme sowie direkte Hash-/Dateioperationen untersucht. Treffer nach Verantwortlichkeit und Aufrufkontext abgegrenzt. Keine Behauptung einer dynamischen Vollständigkeitsgarantie.

- Schreibtransaktionen der Katalogrepositorien, Scheduler-/Quellen-/Dateipaket-Journale und Gesichtsdienste benutzen die vorhandene pfadbezogene Schreibzulassung; reine Lese-Snapshots, verbindungslokale TEMP-Tabellen, transaktionsinterne Helfer und Schema-Initialisierung unter der Zulassung des Besitzers sind begründete Unterschiede. Keine zweite globale Zulassung.
- Explizite EXIF-Datumsbearbeitung hatte erneut eine eigene EXIF-Upsert-Implementierung erhalten. Diese ist entfernt; dieselbe MetadataCatalogRevision.PublishExif wie bei den übrigen Metadatenoperationen, unter unverändertem revisions- und hashgeschütztem Commit. Die absichtlich geänderte Dateiänderungszeit und die Aktualisierung gültiger Thumbnail-/Tag-Stempel bleiben spezifisch für diese Operation.
- Sieben nachgewiesene Benachrichtigungspfade hielten die Schreibzulassung nach Commit während des Beobachteraufrufs: explizite Datumsfelder, Datum aus Dateiname, GPS (Original und RAW-Katalog), Ableitungen und die zwei Detach-Operationen. Zulassung vor Benachrichtigung freigeben; die beiden Detach-Pfade verlassen auch CacheLock. Keine zusätzliche Transaktion und kein veränderter Commitumfang.
- Zentraler ContentHashService übernimmt die noch direkt in ExternalEditTransaction, PanoramaTransaction und MainWindow.ExternalEditors berechneten vollständigen Datei-Hashes. Die beiden kopierenden Hash-Schleifen nutzen denselben Streaming-Transfer mit identischem Fortschrittsrhythmus, vorhandenen Dateileases und temporärer Flush-Policy. Format-/Pixel-Hashes und Hashes von Schlüsseln bleiben bewusst getrennt.
- Externe Metadatenübernahme kopiert ausschließlich die bisher vorgesehenen Metadatengruppen ohne Orientation, ImageWidth, ImageHeight, ExifImageWidth, ExifImageHeight (alle Gruppen). Die Geometrie des Resultats bleibt einschließlich fehlender Tags unverändert, ohne Rotation oder Formatheuristik.
- Regressionen: EXIF-/XMP-Orientierung fehlt/1/8 bei anders ausgerichteter Quelle; explizite Geometrie, komprimierte Ergebnisbytes und Aufnahmedaten; unverändertes Original; Streaming-Fortschritt und identischer Digest; Beobachter kann nach GPS-Commit die gemeinsame Schreibzulassung erwerben. Bestehende Regressionen bleiben erhalten.

Die Inventur bezieht sich auf Stufe 1 (SQLite und die bereits vereinbarten zentralen Pfade), nicht auf eine vollständige semantische Prüfung aller sieben Stufen. Kein Stufenabschluss ohne erfolgreiche Windows-CI und Praxisabnahme. Stufe 2 nicht begonnen.
