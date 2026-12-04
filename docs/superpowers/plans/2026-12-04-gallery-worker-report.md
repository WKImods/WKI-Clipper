# Galeriewerkstatt für WKI Clipper 0.21.0

## Änderungen

- `MediaLibrary` liest Dateigröße, Änderungsdatum und freien Speicher im Hintergrund. Die Ansicht zeigt die Bibliothekssumme, das Trefferintervall und bedienbare Seiten mit je 24 Medien. Sortierbar sind beide Zeit- und Größenrichtungen.
- Filterabfragen nutzen nach einem Scan dieselbe Dateiliste. Die Textsuche wartet 250 ms. Wechsel von Suche, Filter oder Seite und das Entladen der Galerie entwerten alte Ergebnisse und brechen deren Vorschauarbeit ab.
- Die Dateizeilen behalten die etablierten Aktionen und Metadatenschlüssel. Der Hintergrundreload wartet bei laufender Notizbearbeitung. Weitere Aktionen enthalten den externen Player, Schnitt, bestehende Discord-Ziele und Papierkorb.
- `MediaPreviewService` liest mit einem FFmpeg-Prozess sowohl die Metadaten als auch ein PNG-Standbild. Der geteilte Dienst lässt einen Prozess gleichzeitig zu, begrenzt Decoder- und Filterthreads auf je einen, setzt nach dem Start niedrige Priorität und beendet den Prozess nach Abbruch oder sechs Sekunden. Der Cache ist auf 16 MiB PNG-Daten und 512 Einträge begrenzt und unterscheidet Pfad, Dateilänge, UTC-Änderungsdatum und Vorschaugröße.
- `MediaPreviewWindow` nutzt WPF-Wiedergabe mit Play/Pause, Position und Lautstärke. Bilder erhalten eine Vorschau bis 1280 × 720, GIFs ein beschriftetes Standbild. Bei Windows-Wiedergabefehlern zeigt das Fenster das FFmpeg-Standbild, sofern verfügbar, und bietet für MP4/MOV den vorhandenen Einzelbildeditor an.

## Verifikation

- RED: Die ersten vier Tests wurden vor der Implementierung angelegt. Der Build meldete die erwarteten fehlenden Galerie- und Vorschautypen.
- GREEN: Alle vier Starttests bestanden. Nach Integration der Ansicht umfasste der gezielte Lauf 137 Tests mit 0 Fehlern. Zehn Fälle aus `MediaLibraryTests` decken 215 Dateien, Suche und Filter, Cache-Identität und Verdrängung, Abbruch, serialisierte Dekodierung, beschädigte und fehlende Dateien sowie synthetische MP4-, PNG-, JPEG- und GIF-Dateien ab. Die FFmpeg-Fälle liefen mit der lokal gefundenen Gyan-Version 8.1.
- Befehl für den gezielten Lauf: `dotnet test WKI_Clipper.Tests --artifacts-path .release-build/gallery --filter 'FullyQualifiedName~MediaLibraryTests|FullyQualifiedName~ReloadDeferral|FullyQualifiedName~GalleryMeta|FullyQualifiedName~GalleryDelete'`
- Ein früherer isolierter Lauf über die Baseline plus Galerie ergab 156 bestandene Tests. Der zu breite Zusatzfilter `~RowNote` enthielt auch vorhandene Fokus-Tests mit temporärem WPF-Testfenster. Der abschließende gezielte Lauf schloss diesen Filter aus.
- Die WKI-App, Windows-Mediaplayer-Wiedergabe und Codec-Verhalten, Navigations-/Transport-Gesten und Live-Spielbetrieb blieben ungetestet. Ebenso keine Desktopaufnahme und keine Aufnahme-/OBS-Aktion.
