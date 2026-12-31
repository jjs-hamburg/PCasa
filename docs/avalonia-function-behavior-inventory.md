# PCasa – Funktions- und Verhaltensinventur für die Plattformportierung

Referenz: produktives Windows Alpha.279, Commit [5f070fcc](https://github.com/jjs-hamburg/PCasa/commit/5f070fccb7883ff4996e4a8b3e567c1aafe0d0c1), 31.12.2026.
Die Tabelle ist die verbindliche funktionale Abnahmegrundlage neben
[Architektur](architecture.md), [Konsolidierung](consolidation.md),
[Galerie](gallery.md), [Scheduler-Vertrag](taskmanager-scheduler-contract.md)
und [SQLite-Schreibinventur](sqlite-write-inventory.md). Der
[Quellindex](avalonia-wpf-source-inventory.md) erfasst sämtliche WPF-XAML-
Ereignisbindungen, MainWindow-Teilklassen, weitere Anwendungsquellen und
Regressionsdateien des Referenzstands; er dient als Vollständigkeitskontrolle
auch für dynamische Menüs und versteckte/kontextabhängige Funktionen.

**Keine Abnahme durch visuelle Ähnlichkeit.** Die nachstehenden Fälle müssen
mit demselben fachlichen Ergebnis, gleicher Datenintegrität und vergleichbarem
interaktivem Verhalten auf jeder Zielplattform nachgewiesen werden. Ein
bestehender Testname oder eine Quelle ist kein Nachweis eines bestandenen
Plattformtests. Neue Windows-Releases werden vor Portierungsbeginn gegenüber
dem Referenzcommit abgeglichen; keine stillschweigende Verwerfung späterer
Änderungen. Die Inventur ist ein dokumentierter Ausgangsstand, keine Behauptung,
dass schon alle Detailverträge portiert oder praktisch abgenommen sind.

## A. Galerie, Index und Darstellung

Quellnamen ohne Verzeichnispräfix beziehen sich auf
`src/PCasa.App/MainWindow.<Name>.cs`; sonst sind Klassen oder Dateien genannt.
`P` bedeutet nur lesender Prototyp (Teilumfang); `K` Konsolidierung vor Portierung;
`U` produktive Avalonia-UI und Praxisabnahme. Alle Fälle bleiben verpflichtend,
auch wenn eine Testfunktion vorläufig deaktiviert ist.

| Verantwortung / Fundstelle | Verbindliches Verhalten / Abnahmeszenario | Stufe |
| --- | --- | --- |
| Start, StartupViewport, BrowseGallery, InitialScan | Großkatalog sofort aus vorhandenem kompaktem Index/Cache anzeigen, zuletzt gültigen Ordner/Bildanker wiederherstellen, kein blockierendes vollständiges Einlesen; erste sichtbare Bilder priorisieren. | P/K/U |
| BrowseGallerySurface, BrowseThumbnailPageCache, PackedThumbnailReader | Virtuelle Galerie statt UI-Element pro Foto; Seiten/Ranges bilden, Änderungen im Dispatcher bündeln, sichtbare Seiten vor richtungsbezogenem Prefetch, überlappende Aufträge nicht abbrechen, begrenzter LRU/Bytecache, Bildidentität statt Dateiname. Schnelle Scrollserien mit Last und Richtungswechsel testen. | P/K/U |
| GalleryNavigation, LiveGalleryCommit, GalleryAttributeFilter | Galerieruhe: nur geänderte Ordneridentitäten vormerken; bestehender Ordner darf bei Scanpublikation ausschließlich am eigenen sichtbaren Anfang/Ende aktualisiert werden. Fremder Ordneranfang legitimiert keine Aktualisierung. In der Mitte bleibt die Galerie ruhig; neuer Ordner gesonderte Einfügung. Grenze relativ zum Viewport und Bildanker erhalten; bei Viewer, Personenzuordnung, Transfer, Dubletten oder Filterpublikation keine unerlaubte Hintergrundpublikation. Test: drei Ordner gleichzeitig einlesen, zwischen Mitte/Anfang/Ende wechseln, Bildposition und Selektion messen. | K/U |
| GalleryNavigation, GalleryInput, GalleryScrollbar, GalleryBookmarks | Symbolnavigation für vorherigen/nächsten Ordner, Anfang/Ende von Galerie und Ordner; Zeilen-/Seitenbewegung und Geschwindigkeitsgriff mit Maus, Touchpad und Tastatur; explizite Navigation hat Vorrang vor altem Restore-/Startup-Anker. | P/U |
| GallerySorting, GalleryDateFilter, GalleryAttributeFilter, GalleryPersonFilter, Tags | Name, Aufnahmedatum, Erstellungs-/Änderungsdatum, Größe, Dimension; Richtung, Datums-/Eigenschafts-/Personenfilter und exakte Tags/Name, Suchbereiche Alle/Ab hier/Ordner/Galerieansicht, NOT. Filterung und Suche ohne Warten auf Scanner; kein Verlust der vorherigen Galerieposition. | P/K/U |
| GalleryInput, GalleryDragDrop, BrowseGallerySurface, GallerySelection | Einzel-, Mehrfach-, Bereichs- und Rechteckauswahl, Ctrl/Shift, Maus-/Tastaturverhalten, Mehrfachdrag mit richtiger Auswahl; keine ungewollte Selektion beim Scrollen oder beim Öffnen. | U |
| GalleryAppearance, Appearance, WorkspaceLayout | Größe/Abstand/Dateiname, Status- und Favoritenicons, Hintergrund, Schatten ohne Schatten auf Schrift/Icons, Schrift- und Sprachwahl, stabile Sidebarbreite, tatsächliche Monitorarbeitsfläche (Alpha.279), HiDPI/Tastaturfokus. | P/U |
| FolderCounts, FolderStatus, FolderViewModes, AllFolders, FolderContext | Kompakter Baum und flache Ansicht, Drive-/Root-Gruppierung, direkte Bildzahlen, kleine Vorschaubilder, Erreichbarkeits-/Scanstatus, bedarfsgerechte Unterordner, Auswahl/Scrollposition; unerreichbare Quellen im Katalog belassen, Galerie entsprechend bestehender Offline-Semantik; keine negativen Dateisystemschlüsse. | P/K/U |
| GalleryFileOperations, GalleryHousekeeping, DuplicateKeep | Duplikatsuche Dateidaten/Pixel/Name und Suchumfang; Gruppen mit Pfaden, Behalten-Auswahl, Löschoption nur für ausgewählte Gruppen, Ergebnis-/Filterbehandlung. Keine Originaldatei ohne ausdrücklichen Auftrag löschen. | K/U |
| Favorites, FavoriteFolders, VirtualFolders, VirtualGallery, VirtualPlacement | Favoriten-DB-Status, Stern, Space-Toggle, physische/virtuelle Favoritenverzeichnisse und Platzierung; virtuelle Ordner frei verschiebbar oder oben/unten gebündelt bei Erhalt der freien Position, Auswahl bleibt beim Moduswechsel; blaue Schrift, normale Galerie/Scroll-/Suchsemantik, ausschließlich Zugehörigkeiten beim virtuellen Löschen entfernen, Export/Import ergänzend. | K/U |
| GpsMap, GpsFilmstrip, GpsFullscreenImage, GpsClipboard, GpsEdit, Gpx | GPS-Icon, Karten-/Sidebar-/Filmstripnavigation, Koordinaten schreiben/löschen/kopieren, GPX Import; Karte und Foto synchron, native Karten-/Browserkomponente austauschbar ohne neue fachliche Regeln. | K/U |

## B. Dateien, Katalog, Aufträge und Recovery

| Verantwortung / Fundstelle | Verbindliches Verhalten / Abnahmeszenario | Stufe |
| --- | --- | --- |
| Database, FolderManagerWindow, FolderRepository, LocalDatabase, CatalogPathPolicy | Gemeinsamer Katalog, überwachte Wurzeln ohne überschneidende Wurzeln; explizite Wurzel-/Ordnerverwaltung, Ein-/Ausschlüsse und tatsächliche Dateiidentität; DB-Schema additive idempotente Migration mit passender Ready-Marke und IDs/Metadaten/Aufträgen erhalten. | K/U |
| ManualFolderScan, BackgroundScan, ScanFolderDiscovery, InitialScan, FolderScanner, CatalogInventoryCheck, SourceRevisionPolicy | Sofortiges manuelles erneutes Einlesen/Bestandscheck, unveränderte Größe/Zeitstempel nutzen statt unnötiger SHA-Bildung; Aktualisierungen des Dateistempels bei Metadaten-/Relationenschreiben; Offline/SMB/fehlend sicher unterscheiden; DB/Cache unabhängig vom normalen Dateizugriff. | K/U |
| FolderInlineRename, FolderTransfer, FolderRemoval, GalleryFileOperations, DurableGalleryTransfer | Ordner anlegen, umbenennen, Ausschneiden/Kopieren/Einfügen, aus PCasa entfernen vs auf Datenträger löschen; Transfer zwischen Fenstern, sichtbare Zielmarkierung und dynamisches Autoscroll auf Baumrand, Aufklappen eines Ziels, Pause/Abbruch nach aktueller Datei, Konfliktentscheidung für alle, keine unbeabsichtigte Änderung an Originalen. | K/U |
| PCasaScheduler, DurablePackageJournal, SchedulerTaskOrderStore, TaskManager, WriteErrors | Ein Scheduler, dauerhafte Auftragsidentität und LIFO/Prio manuell vor automatisch; Wiederanlauf, pausieren/fortsetzen, umsortieren, jetzt ausführen, abbrechen/löschen; laufend/wartend/fehlerhaft/abgearbeitet separat, Fehlerfilter und gezielte Löschung. Fehlgeschlagene Speicherjobs blockieren keinen anderen Auftrag und hinterlassen keinen aktiven fehlerhaften Job; GPS-/Tag-Schreibfehlerledger separat. | K/U |
| DurableImagePublish, DurableExternalWrites, SaveConflicts, Undo, MetadataFileWriter, MetadataCatalogRevision | Staging/Validierung/atomare Publikation, ursprüngliche EXIF/IPTC/XMP und Tags/Personen schützen, Revision/Hash/Datum bestätigen, keine stille Datenvernichtung; Undo kann bewusst Metadaten wiederherstellen. Fehler/Abbruch/Recovery führen nicht zu Verlust von Original oder Jobidentität. | K/U |
| Database, PendingShutdown, BackupRestoreOptionsFlow, DB-/Schema-Tests | Sicherung Einstellungen/Daten wählbar, Restore auch offline, unverifizierte Pfade nicht erzwingen, nicht ausgewählte Laufwerke mit Daten behalten/Überwachung aus; Pfad-/Profilzuordnung, Favoriten/virtuelle Ordner/GEDCOM, Recovery-Integrität; geordnetes Schließen mit aktiven Jobs, keine hängenbleibenden Prozesse. | K/U |
| WorkspaceWindows, WorkspaceLayout, PendingShutdown | Mehrere Fenster mit unabhängiger Auswahl, gemeinsamem Katalog/Scheduler/Cachebudget; neues Fenster aus Ordner oder Titelleiste, nebeneinander/Undo, fensterübergreifende Ziele und Transfers, externe Bearbeitung nur in einem Fenster; Schließen eines Nebenfensters beendet nicht den Prozessdienst. | K/U |

## C. Viewer, Bearbeitung und Metadaten

| Verantwortung / Fundstelle | Verbindliches Verhalten / Abnahmeszenario | Stufe |
| --- | --- | --- |
| PhotoViewer, GifViewer, Slideshow, EditComparison, Comparison | Einzelbildnavigation aus aktuellem Such-/Galeriekontext einschließlich virtueller Ordner, Animation GIF optional in Galerie, Zoom passend/100%, Mausrad nach Einstellung, A/B-Vergleich, Diashow im tatsächlichen Kontext, Rotation sofort sichtbar. Keine ungewollte Rückkehr in Galerie bei aktiver externer Sitzung. | P/K/U |
| EditorPanels, Crop, AdvancedTone, AutoImage, EditSession, GalleryRotation, Undo | Zuschneiden und Begradigen in voller zulässiger Auflösung, Panoramen/hohe Abmessungen, kumulative Farb-/Ton-/Detailregler und Auto; ±45°-Begradigung, Undo/Redo, Übernehmen/Speichern/Kopie, kein unbeteiligtes Tag-/Gesichts-/GPS-Verändern. XMP-Regionen geometrisch korrekt transformieren und verifizieren; transparente PNG/RAW/PSD/Video formatgerecht. | K/U |
| ExternalEditors, DurableExternalWrites, Panorama, MediaDerivations, PortableDerivations | Externe Programme mit konfigurierbaren Icons/Übergabe, Ergebnisse als Original oder Kopie, bei Kopie Ergebnis weiter in Einzelvorschau, Abbruch/Stop ohne Sitzungsverlust; RAW/Panorama mit mehreren Ergebnissen, korrekte Orientierung und Namen, portable RAW-JPG/PSD/PAN-Relationen ohne DB-Abhängigkeit, RAW unverändert; Änderung des Zeitstempels für Aufnahme der Relationsmetadaten am anderen Rechner. | K/U |
| GalleryInformation, InfoBatch, InfoDates, CaptureDates, Rename, RegexHelp | Seitenleisten-Reiter Bildinfo/Datum/Dateiname, Stapelbearbeitung, kopieren/übernehmen, optional Jahr/Datum/Uhrzeit, Datum A→B, Vorlagen und RegEx-Hilfe, bedingte Nummerierung, RAW-JPG-Paare, Ergebnisvorschau; keine unbeabsichtigten Namenskollisionen oder Änderungen anderer Metadaten. | K/U |
| Tags, GalleryFaceCorrection, FaceRegionWrites, MetadataFileWriter | Tags lesen/schreiben und exakte Namens-/Personensuche; Personenregion bei Klick mit genau einem Rahmen, korrekte Rotation/Beschnitt, Fehlerbehandlung und Schreibjournal; externe nicht mutierende Bildbearbeitung bewahrt vorhandene Informationen. | K/U |
| Ai, Core/Services/Ai | KI global an-/abschaltbar, Anbieter/Modell unabhängig von Promptwahl, aktuelle Modell-/Preisinfo, Guthabenlinks je Anbieter, Schlüssel sicher und maskiert, resizable Dialog, Promptbibliothek mit Themen, Tooltips/Beschreibungen, Standardprompts, Import/Export, Drag/Drop, leere Platzhalter zulässig, Prompt optional anzeigen, spontanes Editieren und separater Prompt-Editor, feste Speichern-/Ausführen-Leiste; KI-Ergebnis nutzt gemeinsamen Metadaten-/Speicherpfad und aktuelles Modell im Namen ohne redundantes -Kopie. | P/K/U |
| FaceRecognition, ManualFaceReview, FacePreviews, PeopleWorkspace, PersonView, PersonRegister, FaceWorkMenu | Personengruppen zusammenführen/benennen, Drag&Drop und Mehrfachzuordnung, Kein Gesicht/Ignorieren, eindeutige Personennamen, Ergebnisse sofort in UI, offene Aufträge löschen, Gruppen während Analyse stabil, Erkennungsstatus/Regionen und persistente Zuordnung erhalten. Keine ungeprüfte Modellmigration. | K/U |
| ContactSync, PersonRegister, GedcomZoom, Core CardDavClient/GedcomDocument | CardDAV bidirektional und abschaltbar, eindeutige Verknüpfungen, Titelbilder, lebende Kontakte, kein GEDCOM-Name überschreiben, GEDCOM read-only Familienansicht/Import-Zuordnungen/Restore; persönliche Daten und Zugangsdaten schützen. | K/U |

## D. Querschnitt und Abschlusskriterien

- Menüs, Kontextmenüs (auch dynamisch), Dialoge, Tooltips, Tastaturkürzel,
  Drag/Drop, Fokus/Return/Escape, Sprachen und Warntexte anhand des
  Quellindexes und der tatsächlichen Windows-Oberfläche abgleichen; keine
  ausgeblendete Funktion als abgenommen behandeln. Hilfedialoge, Updatehinweis,
  Lizenzinformationen und Teilen ebenfalls einschließen.
- Native Komponenten (ExifTool, libvips/RAW, OpenVINO, WPF/D3D, CEF,
  Windows-Shell/DPAPI) hinter passende OS-Adapter; fachliche Regeln, Tests,
  DB- und Cacheformat bleiben gemeinsam. Keine neuen parallelen Dienste.
- Regressionen pro Zeile: bestehende Core-/Catalog-/WindowSmoke-Tests
  identifizieren und wo nötig plattformneutral ausführen, UI-Szenario auf
  Windows/Intel-Mac (später weitere Zielplattformen) mit Großkatalog,
  Offline-/Netzwerk-/DPI-/Mehrfenster-/IO-Ausfällen belegen; Zeitwerte und
  sichtbare Resultate erfassen. Keine Lösch-/Schreibtests an produktiven Daten.
- Prototyp-Grenze: nur lesender Direktzugriff auf DB und Cache. Windows lokal
  mit bestehender WAL-Koordination; Mac SMB nur geschlossener Windows-Katalog.
  Live-Scan/Publikation kann der Prototyp nicht real ausführen, daher wird hier
  kein zweiter Scanner oder Scheduler zu Testzwecken gebaut. Der Live-Edge-
  Vertrag bleibt ausdrückliches Abnahmekriterium für die Konsolidierung und
  echte UI-Portierung. Tatsächlicher Mac-Test mit Großkatalog und
  Cache-Vorschauen ist vom Anwender bestätigt; neue Scrollkorrektur separat
  abnehmen. WPF Alpha.279 bleibt produktiv.
