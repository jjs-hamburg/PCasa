# KI-Bildbearbeitung in PCasa

Unter **Optionen → KI-Bildbearbeitung** können ChatGPT (OpenAI Images
API) und Gemini (Gemini Developer API) unabhängig aktiviert werden.
API-Schlüssel werden mit dem vorhandenen Windows-Benutzer-DPAPI-Dienst
verschlüsselt; die Schlüsseldatei gehört nicht zur Datensicherung.

In der Einzelbildansicht öffnet das KI-Werkzeug den kompakten Dialog.
Die Bildmodelle werden über den jeweiligen Anbieter ermittelt. Es gibt
einen Prompt-Editor für Bibliotheks- und freie Prompts. Modelle stehen in zwei kompakten Spalten; die Info-Schaltfläche nennt die genaue Modell-ID und geprüfte Preis-/Funktionsinformationen. Prompt-Schaltflächen verwenden einen zentralen, parametrisierbaren Kapselstil. Themen lassen
sich aufklappen, Prompts auswählen und direkt ausführen. Rechtsklick
bietet Verwaltungsfunktionen; Ziehen sortiert Themen bzw. verschiebt
Prompts. Umschalt+Ziehen verschachtelt ein Thema.
Import ergänzt die Bibliothek mit unabhängigen IDs. Export und
Datensicherung enthalten nur die Bibliothek, keine API-Schlüssel.

Bei Bildbearbeitung wird der vorhandene orientierte Fotoexport
verwendet; Metadaten werden vor der Übertragung entfernt. JPEG ohne
Alphakanal wird als JPEG übertragen. PNG bleibt PNG (auch ohne
Transparenz); andere dekodierte Formate werden als PNG übertragen.
Der Alphakanal wird nicht auf einen Hintergrund reduziert. Bei
Generierung wird überhaupt kein Ausgangsbild übertragen. Die
Originaldatei wird vor einer ausdrücklichen Speicherentscheidung
nicht verändert. Ein anderes Ausgabeformat wird als neue Datei
gespeichert; RAW-Originale bleiben geschützt. Bei Generierung wird
der physische Ordner des ausgewählten Bildes als Ziel verwendet,
jedoch keine Originalmetadaten oder Personenbezüge übertragen.
Die Ausgabe erscheint in der normalen Einzelbildansicht; bei Bearbeitung steht der vorhandene Vorher/Nachher-Vergleich zur Verfügung. Beim neu erzeugten Bild entfällt der Vergleich. Die Prompt-Schaltfläche erlaubt das Speichern des ausgeführten Prompts, als Kopie oder unverändert/verwerfen. Der Dateinamensvorschlag enthält das tatsächlich verwendete Modell und die Prompt-Überschrift.
Bei Namenskollisionen muss der neue Vorschlag bestätigt werden.

KI-Aufrufe werden über den bestehenden Scheduler ausgeführt.
Der Fortschrittsbalken ist indeterminate; die Phasen Übergabe,
Verarbeitung und Antwort zeigen tatsächliche Übergänge. Bei
Abbruch oder Verbindungsfehler können bereits Kosten entstanden
sein. Ein API-Aufruf wird nicht automatisch wiederholt. Der
anschließend ausdrücklich akzeptierte Speicherauftrag verwendet
die bereits vorhandene persistente externe Ergebnisübernahme;
nur diese kennt eine automatische Wiederaufnahme nach Neustart.
Die Job-Historie enthält tatsächlich ausgeführten Prompt und
Modell, niemals den API-Schlüssel.

Die Preisabschätzung enthält, soweit bekannt, veröffentlichte
Standardtarife (Stand 29.12.2026). Bild-Ausgabe allein ist nicht
der Gesamtpreis. Die Verbrauchsanzeige berücksichtigt die
vom Anbieter gelieferten Nutzungsdaten, soweit bepreisbar.
Ein optionales lokales Monatslimit prüft vor jeder Übergabe
die automatisch geschätzten Ausgabekosten und den bisher erfassten Verbrauch. Bei nicht vollständig bekannten Kosten ist eine ausdrückliche Bestätigung nötig; keine manuell eingestellte Kostenreserve.
Es ist kein hartes anbieterseitiges Kostenlimit. Andere
API-Verwendungen, Steuern, Preisänderungen oder zusätzliche
Anbieterkosten kann PCasa nicht kontrollieren. Unklare
Abbrüche bleiben reserviert.

API-Referenzen:
- https://developers.openai.com/api/docs/guides/image-generation
- https://developers.openai.com/api/docs/pricing
- https://ai.google.dev/gemini-api/docs/image-generation
- https://ai.google.dev/gemini-api/docs/pricing
