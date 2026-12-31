# Stufe 1 – Nachinventur Alpha.280
Stand: 31.12.2026. **Prüfbericht, keine Implementierung und keine Stufenfreigabe.**

## Referenz und Verfahren

- Release-Identität: `0.1.0-alpha.280` (`PCasa.Version.props`).
- Bestätigter GitHub-main-Commit: `a568eea2e60e9f857de98e850c5e45551c734f37`, Tree `6dbde79d25fa4c3a6797c7b9c1e79cf8b2159b08`. Lokal gleicher Tree (Commit `6ecc7b9`).
- Historischer Vertrag: [consolidation.md](consolidation.md), insbesondere S1-01 bis S1-07 und Alpha.192; [sqlite-write-inventory.md](sqlite-write-inventory.md). GitHub-Vergleich Alpha.186 zu Alpha.280: 488 Commits, Dateiliste auf 300 begrenzt. Kein vollständiger historischer Diff vorgetäuscht.
- Vollständige aktuelle C#-Dateiliste unter src/: 337 Dateien. Roslyn-Syntaxinventur aller Transaktionsaufrufe, Schreibzulassungen, SQL-Literale und Auftragsannahmen; 130 BeginTransaction-Aufrufe, 318 auffällige Datei-/Methodengruppen. Prüfung der Transaktionsbesitzer, der von ihnen delegierten SQL-Helfer, des historischen Befundregisters und der neueren Pfade (virtuelle Ordner, portables RAW/JPG, Gesicht-XMP, Mehrfenster).
- [Quellstellenindex](stage1-alpha280-source-index.md) enthält die syntaktischen Fundstellen mit Zeilenreferenzen zum unveränderten Release. Keine semantische Callgraph- oder dynamische Beweisbehauptung: SQL kann zusammengesetzt sein, Methoden können überladen sein; Tests und Workflow-Skripte sind nicht im Produktionsdateizähler.
- Vier abgefragte GitHub-Push-Workflows für genau diesen Commit erfolgreich; [Release-Lauf](https://github.com/jjs-hamburg/PCasa/actions/runs/52992676541). Keine neuen Windows-, NAS- oder Mehrfenster-Praxistests in dieser Inventur. Grünes CI beweist nur die dort tatsächlich ausgeführten Tests.

## Verbindlicher Bestand – nicht nochmals umbauen

| Verantwortung | Befund am Referenzstand |
|---|---|
| SQLite-Schreibzulassung | `LocalDatabase:12–88,169 ff.`: ein normalisierter Datenbankpfad, ein Gate; keine zusätzliche Queue. Initialisierung besitzt das Gate, darunter Schemahelfer, Galerieprojektion, Medienableitungen und Face-Schema. Scan- und Cache-Sessions erwerben es pro Batch, nicht für die ganze Sitzung. Explizite lesende Snapshots sind deferred; Ausnahme N1 unten. |
| Scheduler | `PCasaScheduler:175–192,1281 ff.`: Session und dauerhafte Rezepte teilen die Annahmesequenz. Suche nach `EnqueueSessionWriteAsync`, `EnqueueDurablePackageAsync`, `EnqueueDurableRecipeAsync` unter src/ ergibt ausschließlich die Adapterdefinitionen; keine produktiven Aufrufer. Bestehende Adapter nicht als zweite Queue behandeln. |
| Mehrfenster | `MainWindow.xaml.cs:52–93`: zusätzliche Fenster übernehmen Datenbank, Scheduler und zentrale Host-Dienste. Keine zweite Initialisierung des Katalogs, keine eigene Schreibzulassung; Favoriten nutzen denselben Host-Zustand und Repository-Gate. Kein Grund für eine zweite Instanzstruktur. |
| Scan / RAW/JPG | `ImageCatalogRepository.CommitBatch:1114–1153`: Sammeln betroffener Ableitungen, Commit und Gate-Freigabe vor Benachrichtigung. Portables XMP bleibt führend für die Verknüpfung, DB ist Projektion. Alpha.280 hat keinen Anlass für globales Hashing oder erzwungene zusätzliche JPG-Scans allein aufgrund der früheren Bedienbeobachtung. |
| Katalog- und physische Operationen | SQL-Helfer mit übergebener Transaktion benutzen deren Besitzer. Verbindungs-PRAGMAs und private TEMP-Strukturen sind kein zweiter Schreibpfad. Wartung/Restore (`DatabaseMaintenance`) besitzt den separaten exklusiven Offline-Lebenszyklus und private Zielkataloge. Nicht in den laufenden Scheduler hineinziehen. |
| Metadaten / Revisionen | `MetadataCatalogRevision`, `ContentHashService`, `OriginalFileMutationReceipts` bleiben führend. Datum/GPS/Tag-Pfade erfassen den Dateistempel bereits vor Zulassung; gezielte Ausnahmen N2. RAW-Quellen unverändert, verifizierte XMP-Publikation auf der geeigneten Ableitung. Explizite Datumsoperationen und Undo haben andere fachliche Verträge als normale Bildbearbeitung. |
| Galerie / Cache | Scanpublikation und Cacheprojektion gehören zum vorhandenen Katalog. Galerie-Lesezugriffe bleiben unabhängig von Jobausführung. Keine Änderung der beruhigten Galerie, Vorschaucaches, Ordnersortierung oder GUI-Verträge in dieser Inventur. |

## Historische Befunde S1-01–07

| ID | Erhaltungscheck Alpha.280 (statisch) |
|---|---|
| S1-01 | `TagCatalogOperations.RestoreTagProjection:902 ff.` ist weiterhin der gemeinsame Wiederherstellungsvertrag, von `DiscardPendingImageEdits:988` und `DurablePackageJournal:908` benutzt. Unterschiedliche Eigentümer-/Revisionsgrenzen bleiben notwendig. Kein erneuter Umbau. |
| S1-02 | `TagCatalogOperations.PublishImportedTags:59 ff.` und Aufrufer in Scanner/Backfill nutzen die vorhandene additive, revisionsgebundene Regel. `ImageEditPreservesAnnotations` im Katalogtestbestand vorhanden. Externe ergänzende Tags und internes Bewahren sind keine zusammenzuwerfenden Schreibverträge. |
| S1-03 | Suche nach `metadata_hash_transition` und `face_reanalysis` im aktuellen src/ ergibt nur Schemaentfernung und Schema-Prüfung, keine Laufzeitnutzung. Alte Migrationen und Fehlerledger nicht wegen historischer Namen löschen. |
| S1-04 | `FaceCatalogRepository.FolderPathsChanged:515–525` behält den frühen Rücksprung für SelectedOnly bei. `ImageLocationChanged:528 ff.` ebenso. Manuelle Analyse bleibt an tatsächliche Quelle und expliziten Reset gebunden. |
| S1-05 | Keine produktiven Aufrufer der synchron wartenden Durable-/Session-Kompatibilitätseinstiege. Die geordnete Annahme bleibt notwendig. N3 betrifft nur die SQL-Priorität einer nachgelagerten automatischen Operation, nicht den Scheduler-Entwurf. |
| S1-06 | `ImageCatalogRepository.RelocateImage:744 ff.`, `UpdateLocation` und `CatalogRenameService` behalten das identitätserhaltende Relocate; physische Kopie und verifizierte Publikation haben getrennte Lebenszyklen. Alte Transfer-/Undo-Rezepte und Quarantäne nicht umdeuten. Keine neue dynamische Äquivalenzprüfung. |
| S1-07 | Gemeinsames `MetadataCatalogRevision` und revisionsgesicherte SQL-Updates bleiben vorhanden. `MainWindow.InfoDates:128–130`, `FilenameCaptureDateWriter:96–106`, `GpsCatalogOperations:139–153`, `TagCatalogOperations:376–386,815–818` materialisieren die Dateiattribute vor Admission. N2 betrifft die nachträglich hinzugekommenen Ausnahmen. |

## Konkrete neue Abweichungen

### N1 – Virtueller Ordner: reiner Leseplan reserviert SQLite-Schreibtransaktion

`src/PCasa.Core/Data/VirtualFolderRepository.cs:196–216`: `ReadPlan` startet `BeginTransaction()` ohne Schreibzulassung. `ReadPlanCore` liest ausschließlich die Ordner, Mitgliedschaften und ausstehenden Zuordnungen. Microsoft.Data.Sqlite verwendet auf einer schreibfähigen Verbindung standardmäßig eine nicht-deferred Transaktion; ein reiner Leseschritt beansprucht somit die Schreiberreservierung (anders als `Export:258` und `FavoriteRepository.ReadSource:110`). Aufrufer: `MainWindow.VirtualFolders:145,741`. Kein nachgewiesener Datenverlust; unnötige Konkurrenz zum tatsächlichen Writer.

**Gezielte Korrektur:** lesende Transaktion `deferred:true`; bestehendes `ReadPlanCore` und der revisionsgeprüfte Lösch-/Publikationspfad bleiben bestehen. Kein neues Gate für Lesezugriffe.
**Regression:** bei gehaltenem, noch nicht committedem Writer liest der Plan einen konsistenten bereits bestätigten WAL-Snapshot; anschließende revisionsgesicherte Mutation prüft weiterhin den aktuellen Zustand.

### N2 – Vier Metadatenpfade lesen Dateiattribute erst unter dem Schreibgate

`FileInfo(path)` lädt auf diesen Pfaden allein noch keine Attribute. Erst `Length`/Zeitstempelabfrage fordert die Dateiinformation an. `MetadataCatalogRevision.TryAdvanceStamp:37–39` materialisiert sie daher unter Gate und SQLite-Transaktion, wenn der Aufrufer das nicht vorher getan hat.

| Pfad | Nachweis |
|---|---|
| Portables XMP schreiben | `MainWindow.PortableDerivations.cs:58–64` |
| Bereits existierende portable Identität projizieren | dieselbe Datei :77–89, direkter erster Zugriff auf `info.Length` im SQL-Parameter |
| Vorhandene RAW/JPG-Beziehung ausdrücklich erneut publizieren | dieselbe Datei :140–146 |
| Gesicht-XMP schreiben | `MainWindow.FaceRegionWrites.cs:64–70` |

Bei einer verzögerten NAS-Antwort kann der gemeinsame Katalogschreiber warten, obwohl keine SQLite-Arbeit läuft. Verletzung des dokumentierten Gate-Vertrags; keine konkret gemessene Wartezeit beim Anwender. Die bereits korrekten Datum-/GPS-/Tag-Pfade zeigen das vorhandene Muster.

**Gezielte Korrektur:** dieselben Dateiattribute (einschließlich Erstellungszeit) vor Admission unter der bestehenden Source-Lease erfassen, vorhandenen Revisionsvergleich und Schreibbeleg unverändert verwenden. Minimaler Eingriff an vier Aufrufstellen, keine neue Metadatenklasse, kein parallel gepflegter Stempelvertrag, keine Verlagerung der physischen Schreibbestätigung. Vor Umsetzung prüfen, wie der vorhandene FileInfo-Snapshot bei Fehlern behandelt wird.
**Regression:** kontrolliert verzögerte Quellabfrage darf einen unabhängigen Katalogschreiber nicht blockieren. Bestehende CAS-/Hash-/XMP-Prüfungen bei alter Revision und konkurrierender Änderung, keine Änderung der Tags/Gesichter.

### N3 – Automatischer Inventurabschluss nutzt manuelle Schreibpriorität

`FolderScanner.cs:1291–1302`: vollständige Inventur (auch vom Monitor) ruft `VirtualFolderRepository.ResolvePendingAfterInventory` auf. Dort :399–403 wird der gleiche `ResolvePending()`-Einstieg verwendet wie bei ausdrücklichem Benutzerauftrag. :389–395 fordert dieser immer `manual:true` an; `CompleteInitialScan` dagegen nutzt normale Zulassung (`FolderRepository:2091 ff.`). Daneben fehlt hier die Weitergabe des bereits vorhandenen Scan-Abbruchsignals an die Zulassung. Das ist eine nachweisbare Zuordnung der automatischen Arbeit zur manuellen Zulassung, keine nachgewiesene Blockade.

**Gezielte Korrektur:** bestehende Auflösung mit Herkunft/Priorität und Abbruchtoken aufrufen; manuelle Auflösung bleibt manuell, automatische respektiert wartende manuelle Writer. `ResolvePendingCore` bleibt einzige Implementierung; erneute Prüfung im Transaktionskontext und atomare Zuordnung bleiben erhalten.
**Regression:** wartender manueller Writer vor automatischer Auflösung; manueller Aufruf weiterhin priorisiert; Abbruch vor Zulassung; ausstehende Pfad-/Hashzuordnung korrekt nach komplettem Erstimport. Keine neue Queue oder Timer.

## Beobachtung, keine freigegebene Änderung

- `MediaDerivationRepository.PlanDevelopedFolders:315–383` hält die manuelle Zulassung über das Lesen der beiden Ordner, die Zuordnungsplanung und eine SELECT-Abfrage pro passendem Ergebnis. Die RAW-Ordnerrolle wird innerhalb derselben Transaktion gesetzt. Der produktive Aufrufer `MainWindow.MediaDerivations:103–107` übergibt keinen Fortschrittscallback; kein belegter UI-Callback-Deadlock. Laufzeit/Gate-Haltedauer bei großen Ordnern messen. Abbruch muss weiterhin die Rolle vor Commit zurückrollen; keine vorsorgliche Zerlegung oder zweite Planungslogik.
- Vollständige historische Äquivalenz aller Transfer-, Undo-, Backup- und externen Publikationsfälle ist durch diese Quellinventur nicht dynamisch bewiesen; keine behauptete Wiederkehr eines früheren Fehlers. Der weiterhin relevante ChatGPT/EXIF-Speicherfehler ist per konkreter Original-/Kandidatdatei und Test nachzuweisen, nicht mit einer weiteren globalen Sonderlösung zu verwechseln.

## Nächster Schritt / Abnahme

1. Nur N1–N3 mit jeweiligen Regressionen beheben; vorhandene Funktionen wiederverwenden. Keine Änderung an Schema, Katalogformat, portabler RAW-Verknüpfung, Galerieprojektion, Schedulerarchitektur oder bereits konsolidierten Pfaden.
2. Bestehende Regressionen für S1-01–07, Schreibzulassung, Auftragsidentität/Annahme, Cancel/Replay, Metadatenerhalt, Move/Copy/Undo, Mehrfenster und Offlinequellen erneut in vollständigem CI prüfen. Zielgerichtete neue Tests gegen den unveränderten Alpha.280 zunächst rot, danach grün; kein pauschales Ignorieren einer Prüfung.
3. Praxisabnahme mit großer Galerie und NAS, konkurrierendem Scan/manuellem Auftrag, virtuellem Ordner, RAW/JPG auf zwei Rechnern, Speichern/Kopie/Undo. Reale Latenz und Fehlerszenarien prüfen. Keine Neuindizierung oder Migration allein zur Konsolidierung.
4. Erst dann Stufe 1 abschließen. Stufe 2 und Avalonia-Portierung werden durch diese Dokumentation nicht geändert.

**Status:** produktiver Code unverändert. Drei konkrete statische Abweichungen; eine messpflichtige Beobachtung; kein neues Release. Die CI/Praxisabnahme der gezielten Korrekturen steht aus.
