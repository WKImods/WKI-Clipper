# Windows-App-Lautstärke für WKI Clipper 0.21.0

## Änderungen

- Das Audio-Widget bietet **Aufnahme** und **App-Lautstärke** als getrennte Reiter. Bestehende Aufnahmeoptionen bleiben erreichbar. Die Texte erklären die Wirkung von Windows-Wiedergabepegeln, Systemton, Spiel-Audio und separater Mikrofonspur in Deutsch und Englisch.
- Der Mixer folgt dem Windows-Standardgerät oder zeigt die Sitzungen eines explizit gewählten aktiven Wiedergabegeräts. Bei entfernter Auswahl zeigt er den Verbindungsstatus. Mehrere Sitzungen einer App werden gruppiert und einzeln gesteuert. Systemsounds sowie Prozesse ohne lesbaren Namen erhalten passende Bezeichnungen.
- Lautstärke und Stummschaltung verwenden Geräte-ID und die eindeutige Sitzungsinstanz. Systemwechsel oder beendete Sitzungen verwerfen veraltete Änderungen. Der Mixer verwendet vorhandene NAudio-Typen und ergänzt direkte Core-Audio-Aufrufe für die kontrollierte Freigabe der COM-Referenzen. Geräte-, Sitzungs- und Enumerationsreferenzen werden direkt nach ihrer Verwendung freigegeben.
- Die Aktualisierung läuft im Sekundentakt bei sichtbarem Mixer. Reiterwechsel, Ausblenden, Minimieren oder Entladen stoppen den Timer und geben das Backend frei. Auch der bestehende Aufnahmepegel pausiert bei ausgeblendetem Aufnahme-Reiter.
- Dateien unter diesem Arbeitspaket sind SystemAudioMixer.cs, SystemAudioMixerWindows.cs, SystemAudioMixerView.cs, AudioSettingsView.xaml, AudioSettingsView.xaml.cs und SystemAudioMixerTests.cs.

## Verifikation

- **RED.** Die ersten sechs Fake-Backend-Fälle schlugen mit unveränderter Schnittstelle und fehlender Implementierung im isolierten Testprojekt erwartungsgemäß fehl. Der danach ergänzte Gruppierungstest meldete zunächst die fehlende Gruppierungsmethode.
- **GREEN.** Sieben Fake-Backend-Fälle bestanden im isolierten Testprojekt unter .release-build/mixer/isolated. Abgedeckt sind Lautstärkebegrenzung, NaN, gezieltes Mute, Gruppierung, Aktualisierung bei Standardgeräte- und Sitzungswechsel, veraltete Bedienelemente und Freigabe.
- **Native Leseprobe.** Fünf aktive Endpunkte mit lesbarem Anzeigenamen und vier benannte Sitzungen am Standard-Endpunkt. Ein explizit gewählter Endpunkt entsprach der Abfrage. Eine fehlende Geräte-ID lieferte den Status für getrennte Geräte und keine Sitzungen.

## Offene Livetests

Interaktiver Test mit Testaudiositzungen für den Slider, Stummschaltung, gleichzeitige Änderungen im Windows-Mixer, Ab- und Wiederanstecken eines Geräts sowie tatsächliche Wiedergabe- und Aufnahmeeffekte. Die Entwicklung hat keine Wiedergabepegel verändert, keine Audioaufnahme gestartet und keine native Oberfläche bedient.
