# <img src="assets/mediawizz.png" width="40" alt=""> MediaWizz

*[English version](README.md)*

MediaWizz kümmert sich unter Windows um eine große Videosammlung. Es läuft als Dienst im Hintergrund, führt über jede Mediendatei Buch und wird sie vermessen, prüfen und taggen, ohne jemanden beim Schauen zu stören.

Geplant, in dieser Reihenfolge:

1. **Grundgerüst** (fertig): Dienst, Tray-Symbol, Kommandozeile, Datenbank, Änderungsjournal, Lastschutz, Einstellungsfenster
2. **Vermessen** (fertig): technische Daten je Datei, eine versteckte `.movie.yaml` pro Ordner
3. **Prüfen** (fertig): Abspielbarkeit (vollständiges Dekodieren), CRC32 im NTFS-Stream, in `.sfv` und Datenbank, Alarm bei schleichenden Bitfehlern, Explorer-Rechtsklick
4. **Home Assistant** (fertig): Status per MQTT oder Webhook, Befehle
5. **Tags** (fertig): fester Wortschatz, Synonyme, `movie.nfo` für Kodi und Plex, Bearbeiten-Fenster
6. **Explorer-Spalte** (diese Version): Tags als Spalte und in den Eigenschaften
7. **Sichten**: Kontaktbögen und gezielte Vorschauen

## Was es heute kann

- Überwacht die gewählten Ordner. Junctions darunter werden verfolgt. So lassen sich Genres zwischen Laufwerken (RAID-Gehäusen) verschieben, ohne dass sich ihre Pfade ändern; die Datenbank führt jede Datei unter diesem logischen Pfad.
- Erfährt von neuen, geänderten, umbenannten, verschobenen und gelöschten Dateien über das NTFS-Änderungsjournal des jeweiligen Laufwerks, statt zu suchen. Ein Laufwerk wird nur dann komplett durchgegangen, wenn es neu ist, sein Journal zurückgesetzt wurde oder Dateien samt Ordner verschwunden sind.
- Eine Datei, die nach dem Verschieben auf einem anderen Laufwerk auftaucht, wird zur Nachprüfung vorgemerkt. Dateien auf einem nicht erreichbaren Laufwerk werden nie als gelöscht markiert.
- Vermisst neue und geänderte Dateien mit MediaInfo: Codec, Auflösung, Bildrate, Bitrate, Bits pro Pixel, Encoder, Tonspuren und Dateien, die zu früh enden. Das läuft in einem eigenen Programm, eine kaputte Datei kann den Dienst also nicht mitreißen. Findet MediaInfo nichts Abspielbares oder keine Dauer, oder wird es mit einer Datei nicht fertig, wird zusätzlich ffprobe gefragt (es gehört zu ffmpeg und muss daneben liegen); eine Datei, die beide nicht lesen können, zählt als Problem.
- Schreibt die Ergebnisse eines Ordners in eine versteckte `.movie.yaml` darin (Name einstellbar, oder keine). Sie wandern mit dem Ordner mit und werden wieder eingelesen, statt neu zu messen.
- **Prüft jedes Video vollständig**, wenn gewünscht: ffmpeg spielt jede Datei von Anfang bis Ende ohne Ausgabe ab. Eigenheiten des Containers, die niemand bemerkt, zählen nicht; echte Fehler werden nach Stellen gezählt. Das Urteil lautet *ok*, *minor* (wenige kurze Fehler), *damaged* (beschädigt) oder *unplayable* (nicht abspielbar). Auch Dateien, die lange vor ihrer angegebenen Laufzeit enden, werden gefunden.
- **Überwacht den Inhalt** mit einer CRC32 je Datei, die im selben Durchgang entsteht. Sie steht in der Datenbank, im NTFS-Stream `CRC32` der Datei (wie bei RapidCRC; die Zeitstempel bleiben unverändert) und in einer `.sfv` pro Ordner. Fremde Listen werden nur ergänzt. Sind Größe und Datum gleich, der Inhalt aber nicht, schlägt MediaWizz Alarm; eine abweichende ältere Prüfsumme wird gemeldet und nie überschrieben. Verglichen wird erneut nach dem Verschieben auf ein anderes Laufwerk und sonst alle 180 Tage.
- „Mit MediaWizz prüfen“ im Explorer-Menü von Mediendateien und Ordnern. Das Tray-Symbol meldet das Ergebnis und listet die Probleme.
- **Lastschutz.** Leerlauf heißt freie Kapazität, nicht „niemand am Rechner“: Ein Laufwerk bleibt unberührt, solange andere Programme viel davon lesen (eine Kopie, eine Sicherung; Vorgabe 20 MB/s). Bei ausgelastetem Prozessor und in Ruhezeiten ruht alles, und weiter geht es erst nach einer ruhigen Phase. MediaWizz selbst läuft mit niedrigster Prozessor- und E/A-Priorität; ein Film, der vom selben Laufwerk abgespielt wird, bekommt seine Daten deshalb zuerst und ist kein Grund anzuhalten.
- Sichert seine Datenbank täglich (die letzten 7 bleiben).

## Einrichten

Das Release-Zip in einen Ordner nach Wahl entpacken, z. B. `D:\Programme\MediaWizz`, dann in einer Eingabeaufforderung als Administrator:

```
mwz install
mwz install --data E:\Data\MediaWizz
```

Mit der ersten Form liegen Datenbank, Einstellungen, Protokolle und Sicherungen in `C:\ProgramData\MediaWizz`, mit der zweiten anderswo. `install` richtet den Dienst ein (verzögerter automatischer Start, Neustart nach Absturz) und startet das Tray-Symbol bei jeder Anmeldung. Mit `--protect` können danach nur noch Administratoren etwas im Programmordner ändern. Das empfiehlt sich auf einem Rechner mit mehreren Benutzern: Außerhalb von `C:\Program Files` lässt Windows meist jeden schreiben, und wer das Programm austauschen kann, bekommt Systemrechte. `mwz uninstall` entfernt beides und lässt den Datenordner stehen.

Danach im Tray-Symbol **Einstellungen…** öffnen und die zu überwachenden Ordner eintragen.

## Einstellungen

Alles, was eine bestimmte Sammlung betrifft, ist Einstellung und nicht Programmcode. Das Einstellungsfenster (Tray-Symbol → Einstellungen…) hat diese Seiten:

- **Allgemein**: Sprache (wie Windows, Deutsch, Englisch), Datenordner
- **Sammlung**: überwachte Ordner, überall auszulassende Ordnernamen, Endungen von Mediendateien, Name der Ergebnisdatei
- **Ordnerstruktur**: wie die Ordner unterhalb eines überwachten Ordners aufgebaut sind
- **Prüfen**: Videos vollständig prüfen, Prüfsummen und ihre Ablage, ffmpeg
- **Lastschutz**: Prozessorgrenze, Lesegrenze für andere Programme, ruhige Phase, Ruhezeiten
- **Home Assistant**: Verbindung über MQTT oder Webhook
- **Tags**: der Tag-Wortschatz, Ablage der Tags, `.nfo`
- **Explorer**: Tags als Spalte

Die Einstellungsdatei `mediawizz.yaml` im Datenordner gehört dem Dienst; das Fenster bittet den Dienst ums Speichern. Von Hand bearbeiten geht, solange der Dienst gestoppt ist.

### Ordnerstruktur

Die Muster gelten relativ zu jedem überwachten Ordner und werden von oben nach unten probiert; das erste passende gilt. Platzhalter stehen in spitzen Klammern: `<Genre>`, `<Series>` und `<Movie>` haben eine Bedeutung, jeder andere Name (etwa `<Label>`) wird für spätere Regeln aufgehoben. Ein Ordnername darf Text und Platzhalter mischen.

```yaml
layouts:
- pattern: <Genre> (<Label>)\<Movie>
  kind: Movie
  genre_as_tag: true
- pattern: <Genre>\<Series>\<Movie>
  kind: Movie
  genre_as_tag: true
  series_as_tag: true
- pattern: <Genre>\<Movie>
  kind: Movie
  genre_as_tag: true
part_folders:
- CD?
- VIDEO_TS
```

`kind` ist `Movie` (ein Film pro Ordner) oder `Clips` (ein Ordner mit losen Dateien). Ordner innerhalb eines Filmordners, die Teile davon enthalten (CD1, VIDEO_TS, BDMV …), stehen unter `part_folders`; sie gehören zum Film darüber. Im Einstellungsfenster lässt sich ein Ordner gegen die Muster ausprobieren.

### Prüfen

```yaml
check:
  playback: true            # jede Datei vollständig abspielen, Fehler festhalten
  checksums: true           # CRC32
  checksum_stream: true     # NTFS-Stream CRC32
  checksum_sfv: true        # .sfv pro Ordner
  verify_after_days: 180    # 0: nie
  ffmpeg: D:\Tools\ffmpeg.exe
  threads: 6
```

[ffmpeg](https://ffmpeg.org) liegt nicht bei; nötig ist Version 6.1 oder neuer. Ohne Pfad sucht MediaWizz im eigenen Ordner und im PATH. Der Dienst startet ffmpeg unter dem Konto LocalService ohne Privilegien und mit niedriger Integritätsstufe. Ein präpariertes Video oder ein ausgetauschtes ffmpeg bekommt so keine Systemrechte; der Ordner von ffmpeg muss dafür für alle Benutzer lesbar sein. Eine vollständige Prüfung liest jedes Byte einmal: Bei einer großen Sammlung dauert das Tage bis Wochen. Sie pausiert und läuft weiter, wie es der Lastschutz vorgibt.

### Lastschutz

```yaml
load:
  cpu_limit_percent: 60
  foreign_read_limit_mb_per_second: 20
  resume_after_seconds: 120
  quiet_hours:
  - 18:00-23:30
```

### Tags

Tags kommen aus einem Wortschatz, damit aus Tippfehlern keine Tags werden. Jedes Wort hat eine Art (`genre`, `term` für Unterbegriff, `performer`, `studio`, `series`, `free`), kann Synonyme haben und als Unterbegriff ein übergeordnetes Tag. An den Dateien steht immer der richtige Name, Synonyme führen dorthin. Genre und Serie können aus den Ordnernamen kommen (siehe Ordnerstruktur).

```yaml
tags:
  vocabulary:
  - name: Drama
    kind: genre
    synonyms: [Schnulzen]
  - name: Gerichtsfilm
    kind: term
    parent: Drama
  stream: true      # NTFS-Stream xdg.tags der Datei
  descript: true    # descript.ion, sichtbar in Take Command und Dateimanagern
  nfo: create       # off, update (nur vorhandene Dateien), create
```

Die Mediendateien selbst werden nie verändert, ihre Zeitstempel bleiben. Die Tags stehen auch in der Ergebnisdatei des Ordners und kommen von dort zurück. Der Stream an der Datei hat immer Vorrang: Ändert ein anderes Programm dort die Tags, oder kommt eine Datei in die Sammlung, die schon Tags hat, ziehen Datenbank, `descript.ion` und `.nfo` nach. Ein verschwundener Stream wird neu geschrieben, etwa nachdem die Datei mit einer Kopie überschrieben oder durch eine ersetzt wurde, was jeden Stream entfernt; Tags entfallen nur, wenn allein der Stream von einer Datei entfernt wurde, die ihn hatte. Eine Datei, die aus einer Sicherung oder Schattenkopie zurückgeholt wird, bringt den Stream von damals mit, und auch der hat dann Vorrang. Auch Videos außerhalb der Sammlung lassen sich taggen; ihre Tags stehen dann nur im Stream. Für Kodi und Plex landen sie in der `.nfo` eines Films, Genres als `<genre>`, alle anderen samt übergeordneten als `<tag>`; fremde Einträge bleiben stehen. Ein Film ohne `.nfo` bekommt beim Taggen eine kleine `movie.nfo`. Kodi und Plex suchen ihn dann nicht mehr online; wer das möchte, wählt `update`.

Das Fenster öffnet sich über das Explorer-Menü (**Tags bearbeiten…**), für eine oder viele Dateien und Ordner. Tippen filtert den Wortschatz, Enter hakt den markierten Treffer an; ein neues Wort muss man ausdrücklich aufnehmen. Der Wortschatz selbst steht in den Einstellungen auf der Seite **Tags**.

### Explorer

Der Explorer kann die Tags in seiner Spalte **Markierungen**, im Detailbereich und im Infotext zeigen. Die Seite **Explorer** der Einstellungen schaltet das für alle Benutzer ein (mit Abfrage eines Administrators), `mwz explorer on` tut dasselbe.

Eine zweite Einstellung lässt die Spalte in der Detailansicht von selbst erscheinen, für den angemeldeten Benutzer: Neue Ordner bekommen sie von vornherein, und sie wird in den gespeicherten Ansichten der Sammlung und von Videoordnern ergänzt. Alle anderen gespeicherten Ansichten bleiben, wie sie sind. Vorher wird eine Kopie in `%LOCALAPPDATA%\MediaWizz` abgelegt.

Technisch ist das ein Eigenschaftshandler (`MediaWizzShell.dll`), der den Stream `xdg.tags` liest und alles andere wie Dauer und Auflösung an den Handler von Windows weiterreicht. Solange er aktiv ist, kann der Explorer Eigenschaften von Videodateien nicht bearbeiten: Das würde in die Dateien schreiben. Was vorher eingetragen war, wird gesichert und kommt mit `mwz explorer off` oder `mwz uninstall` zurück. Ein Windows-Update kann seine eigenen Handler wiederherstellen; der Dienst bemerkt das beim nächsten Start.

### Home Assistant

Einer von zwei Wegen, auf der Seite **Home Assistant**:

- **MQTT** (braucht einen Broker, z. B. das Add-on Mosquitto; Home Assistant ab 2024.12). MediaWizz meldet sich als Gerät an: Sensoren für Zustand, Dateien, noch zu Vermessendes und zu Prüfendes, Probleme und jedes Laufwerk, dazu ein Schalter zum Anhalten und eine Ereignis-Entität für Prüfergebnisse.
- **Webhook**: schickt dieselben Zahlen und Ereignisse als JSON (`event_type` ist `state`, `problem` oder `finished`) an einen Webhook-Auslöser. Keine Befehle.

Das Passwort wird für das Dienstkonto verschlüsselt, nie wieder herausgegeben und muss neu eingegeben werden, wenn sich Broker, Port, Verschlüsselung oder Benutzer ändern. Dateinamen stehen nur in Problem-Ereignissen, nicht im Zustand eines Sensors.

```yaml
home_assistant:
  connection: mqtt          # none, mqtt, webhook
  broker: homeassistant.local
  port: 1883
  user: mediawizz
  topic: mediawizz
  commands: true
```

Topics, mit dem klein geschriebenen Rechnernamen als `<pc>`:

| Topic | Inhalt |
|---|---|
| `mediawizz/<pc>/state` | alle Zahlen (retained) |
| `mediawizz/<pc>/available` | `online` oder `offline` (retained) |
| `mediawizz/<pc>/event` | `problem` mit Pfad, Art und Einzelheiten; `finished` nach einer von Hand verlangten Prüfung |
| `mediawizz/<pc>/folder` | ein Ordner mit neuen Ergebnissen, auch ein neuer, umbenannter oder verschwundener; relativ zum überwachten Ordner |
| `mediawizz/<pc>/command` | `pause`, `resume` oder `{"command": "check", "path": "Drama/Ein Film", "id": "1"}` |
| `mediawizz/<pc>/result` | Antwort auf einen Befehl, mit dessen `id` |

Ein Pfad ist relativ zu einem überwachten Ordner oder vollständig, und nur Pfade innerhalb der Sammlung werden angenommen. Mehr geht über MQTT nicht; `commands: false` schaltet auch das ab.

## Kommandozeile

```
mwz status      was der Dienst gerade tut, je Laufwerk
mwz pause       alle Arbeiten anhalten
mwz resume      fortsetzen
mwz check PFAD  Datei oder Ordner sofort prüfen
mwz problems    Dateien mit Problemen auflisten
mwz accept PFAD jetzigen Inhalt einer Datei als richtig übernehmen
mwz tags [PFAD]         Tags einer Datei oder eines Ordners; ohne PFAD der Wortschatz
mwz tag PFAD TAG…       Tags hinzufügen (--new: auch Wörter, die im Wortschatz fehlen)
mwz untag PFAD TAG…     Tags entfernen
mwz retag ALT NEU       ein Tag überall umbenennen oder mit einem anderen vereinen
mwz find TAG            Dateien mit einem Tag
mwz write-tags PFAD     Tags erneut an alle Stellen schreiben
mwz import-tags PFAD    Tags aus VideoTags, descript.ion oder KDE übernehmen
mwz explorer            Tag-Spalte im Explorer: on, off, show, hide, test DATEI, restart
mwz settings    Pfad der verwendeten Einstellungsdatei
mwz version
```

Befehle und Optionen sind englisch. Die Meldungen erscheinen auf einem deutschen Windows auf Deutsch, sonst auf Englisch.

## Bauen

.NET-10-SDK. `dotnet build` baut alles (auch unter Linux, zur Kontrolle); `dotnet test tests/MediaWizz.Tests` führt die Tests aus. Jeder Push auf `main` wird auf GitHub gebaut; ein Tag `v*` veröffentlicht ein Release-Zip.

## Lizenz

MediaWizz ist freie Software unter der [GNU General Public License v3.0](LICENSE): Man darf es nutzen, ändern und weitergeben; weitergegebene geänderte Fassungen müssen unter derselben Lizenz und mit Quellcode bleiben. Verbindlich ist der englische Lizenztext.

MediaWizz verwendet die Bibliothek [MediaInfo](https://mediaarea.net/MediaInfo), Copyright (c) 2002-2026 MediaArea.net SARL (BSD-2-Klausel).
