# PCasa 0.1.Alpha.85 – Gesichtserkennung und Personenregister

**Historisch: Ab Alpha.86 ist die Gesichtserkennung vollständig im normalen
Setup enthalten. Die unten beschriebene Zusatzinstallation entfällt.**


Erste umfassende Praxis-Testversion der Gesichtserkennung. Die bisherigen
Foto-, Tag- und Ordnerfunktionen bleiben unabhängig davon nutzbar.

## Einmalige Installation der Gesichtserkennung

1. PCasa Alpha.85 über das normale Setup installieren bzw. aktualisieren.
2. PCasa vollständig beenden.
3. Im PCasa-Programmverzeichnis (standardmäßig `C:\Program Files\PCasa`)
   den Unterordner `face-setup` öffnen.
4. `Install-PCasaFaceRuntime.cmd` per Rechtsklick als Administrator ausführen.
5. Nach erfolgreicher Prüfsummenprüfung PCasa erneut starten.
6. Im Ordnermanager oder Ordner-Kontextmenü die Gesichtserkennung für
   zunächst einen kleinen Testbestand aktivieren; bei Bedarf
   „Gesichtserkennung jetzt ausführen“ im Ordner-Kontextmenü wählen.

Der normale Installer enthält nur das Installationsskript und die
Manifeste, nicht die Intel-Binärdateien. Der separate Download bezieht
die festgelegten Originaldateien direkt von Intel und PyPI. Kein Python,
keine PATH-Änderung, kein zusätzlicher Upgrade-Dialog. Die endgültige
Weiterverteilungsprüfung bleibt offen. Der Download ist einmalig; intakte
installierte Dateien bleiben bei weiteren PCasa-Updates erhalten.

## Funktionsumfang

- Ordnerbezogene, standardmäßig deaktivierte Gesichtserkennung mit
  vererbbaren Regeln und expliziten Unterordner-Ausnahmen.
- Lokale Erkennung und Gruppierung mit Intel OpenVINO; Ergebnisse,
  Korrekturen und Wiederaufnahmezustand in der PCasa-Datenbank.
- Integration in den vorhandenen Scheduler und Importpfad.
- Personenfilter mit Buchstabenregister, bekannten und unbekannten
  Gruppen, manueller Korrektur, Zusammenführung und Namenszuordnung.
- Personentags bleiben normale Bildtags; keine automatische Übertragung
  erkannter Namen in Originaldateien.
- Personenregister mit strukturierten Namen, Bildstatistik und
  expliziten Verknüpfungen zu CardDAV und GEDCOM.
- CardDAV: optionale HTTPS-Konfiguration, geschützte Zugangsdaten,
  Adressbuchauswahl, Lesen, Anlegen und bedingtes Speichern von Kontakten.
  Unterstützte Felder können bearbeitet werden; andere bleiben erhalten.
- GEDCOM: optionale lokale Datei (5.5.1/7), lesender Zugriff,
  Namensvorschläge einschließlich weiterer Vornamen, Rufnamen,
  alternativer Namen, Geburtsdaten und Familienbeziehungen.

## Empfohlene erste Abnahme

Zunächst einen überschaubaren lokalen Ordner mit Einzelporträts und
Gruppenfotos auswählen. Erkennungsqualität, falsche Gruppierungen,
Wiederaufnahme nach Neustart und Reaktion der Galerie während der
Verarbeitung prüfen. Danach einen größeren Bestand und einen NAS-Ordner
testen. CardDAV-Verbindung und Schreibkonflikte mit einem echten
Adressbuch sowie GEDCOM-Zuordnungen mit einem realen Export prüfen.

CI prüft den Programmcode und die echte native Inferenz einschließlich
des lokalen Installationswegs, ersetzt aber keine Abnahme mit realen
Fotos, Kontakten oder GEDCOM-Dateien. Die noch nicht freigegebene
Weiterverteilung der nativen Bibliotheken ist nicht Bestandteil dieses
Releases.

Siehe [technische Dokumentation](face-recognition.md) und
[OpenVINO-Installationsdetails](openvino-runtime-candidate.md).
