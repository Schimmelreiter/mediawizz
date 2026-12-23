using System.Globalization;

namespace MediaWizz;

/// <summary>
/// User-facing texts. German on a German Windows (or when set in the settings),
/// English everywhere else. Keys and command names stay English.
/// </summary>
public static class Text
{
    private static string _language = Detect(null);

    public static string Language => _language;

    /// <summary>Sets the language: "de", "en" or "auto"/null for the Windows display language.</summary>
    public static void Use(string? setting) => _language = Detect(setting);

    internal static string Detect(string? setting)
    {
        if (setting is "de" or "en")
            return setting;
        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "de" ? "de" : "en";
    }

    public static string Get(string key, params object[] args)
    {
        var table = _language == "de" ? German : English;
        if (!table.TryGetValue(key, out var text) && !English.TryGetValue(key, out text))
            text = key;
        return args.Length == 0 ? text : string.Format(CultureInfo.CurrentCulture, text, args);
    }

    /// <summary>One line about a check result: where the file ends, how many places are faulty, the first message.</summary>
    public static string Describe(FileReport? file)
    {
        if (file?.Check is not { } check)
            return "";
        static string Clock(double seconds) => TimeSpan.FromSeconds((long)seconds).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
        var parts = new List<string>();
        if (check.EndsEarly)
            parts.Add(Get("describe.ends", Clock(check.Decoded ?? 0), Clock(file.Duration ?? 0)));
        if (check.Spots > 0 && check.Result != PlayState.Unplayable)
            parts.Add(Get("describe.spots", check.Spots));
        if (check.Messages.Count > 0)
            parts.Add(check.Messages[0]);
        return string.Join("; ", parts);
    }

    /// <summary>The reason a file could not be measured, in the language of the user. Reports keep it in English.</summary>
    public static string MeasureError(string error) => error switch
    {
        "empty file" => Get("measure.empty"),
        "not a known media format" => Get("measure.unknown"),
        "no result within the time limit" => Get("measure.timeout"),
        "the file crashes the measuring program" => Get("measure.crash"),
        "not readable" => Get("measure.unreadable"),
        _ => error,
    };

    internal static IReadOnlyCollection<string> GermanKeys => German.Keys;
    internal static IReadOnlyCollection<string> EnglishKeys => English.Keys;

    private static readonly Dictionary<string, string> English = new()
    {
        ["state.running"] = "Working",
        ["state.idle"] = "Watching",
        ["state.ready"] = "ready",
        ["state.walking"] = "listing files",
        ["state.measuring"] = "measuring",
        ["state.checking"] = "checking",
        ["hint.ffmpeg"] = "ffmpeg.exe was not found, so files are not played. Set its path in the settings (Checking).",
        ["status.tocheck"] = "To be checked: {0:N0} ({1:0.0} TB)",
        ["status.problems"] = "Problems: {0:N0}",
        ["notice.good"] = "{0}: no faults",
        ["notice.bad"] = "{0}: faulty, see the list of problems",
        ["notice.done"] = "Check finished: {0:N0} files, {1:N0} with problems",
        ["notice.corrupt"] = "{0}: the content has changed by itself. The drive or the file is damaged.",
        ["check.outside"] = "Not part of the watched collection: {0}",
        ["check.nothing"] = "Nothing to do for {0}",
        ["check.requested"] = "{0:N0} files will be checked next.",
        ["check.accepted"] = "The present content is now taken as good.",
        ["shell.check"] = "Check with MediaWizz",
        ["problem.damaged"] = "damaged",
        ["problem.unplayable"] = "not playable",
        ["problem.mismatch"] = "differs from older checksum",
        ["problem.corrupt"] = "content changed by itself",
        ["problem.unreadable"] = "not readable",
        ["measure.empty"] = "empty file",
        ["measure.unknown"] = "no known media format",
        ["measure.timeout"] = "no result within the time limit",
        ["measure.crash"] = "crashes the measuring program",
        ["measure.unreadable"] = "no usable answer from the measuring program",
        ["describe.ends"] = "ends at {0} of {1}",
        ["describe.spots"] = "faults in {0:N0} places",
        ["problems.title"] = "MediaWizz – problems",
        ["problems.none"] = "No problems found.",
        ["problems.file"] = "File",
        ["problems.kind"] = "Problem",
        ["problems.detail"] = "Details",
        ["problems.show"] = "Show in Explorer",
        ["problems.again"] = "Check again",
        ["problems.accept"] = "Accept present content",
        ["tray.problems"] = "Problems ({0:N0})…",
        ["settings.check"] = "Checking",
        ["settings.check.playback"] = "Check videos completely for playability and faults",
        ["settings.check.checksums"] = "Compute checksums (CRC32) and watch for changed content",
        ["settings.check.stream"] = "Store the checksum with the file (NTFS stream, as RapidCRC does)",
        ["settings.check.sfv"] = "Keep a checksum list (.sfv) in every folder",
        ["settings.check.verify"] = "Verify checksums again after (days, 0 = never)",
        ["settings.check.ffmpeg"] = "ffmpeg.exe (empty: search in PATH)",
        ["settings.check.threads"] = "Processor threads per video",
        ["settings.browse"] = "Browse…",
        ["state.paused"] = "Paused",
        ["state.offline"] = "Service not running",
        ["reason.user"] = "paused by hand",
        ["reason.quiet"] = "quiet hours",
        ["reason.cpu"] = "processor busy ({0:0} %)",
        ["reason.reads"] = "other programs are reading ({0:0.0} MB/s)",
        ["reason.settling"] = "calm again, going on in {0:0} s",
        ["reason.offline"] = "volume offline",
        ["status.files"] = "Known files: {0:N0}",
        ["status.queue"] = "To be measured: {0:N0}",
        ["settings.folderfile"] = "Name of the hidden results file in each folder (empty: none)",
        ["status.volume"] = "{0}: {1}",
        ["tray.pause"] = "Pause",
        ["tray.resume"] = "Resume",
        ["tray.log"] = "Open log",
        ["tray.settings"] = "Settings…",
        ["tray.exit"] = "Exit tray",
        ["settings.title"] = "MediaWizz settings",
        ["settings.general"] = "General",
        ["settings.collection"] = "Collection",
        ["settings.load"] = "Load protection",
        ["settings.tags"] = "Tags",
        ["settings.language"] = "Language",
        ["settings.language.auto"] = "Windows display language",
        ["settings.datadir"] = "Data folder",
        ["settings.roots"] = "Folders to watch",
        ["settings.exclude"] = "Folder names to skip",
        ["settings.extensions"] = "Media file extensions",
        ["settings.cpu"] = "Pause when the processor is busier than (%)",
        ["settings.reads"] = "Pause a volume when other programs read more than (MB/s)",
        ["settings.resume"] = "Resume after a calm period of (seconds)",
        ["settings.quiet"] = "Quiet hours, one per line (e.g. 18:00-23:30)",
        ["settings.add"] = "Add…",
        ["settings.remove"] = "Remove",
        ["settings.save"] = "Save",
        ["settings.cancel"] = "Cancel",
        ["settings.saved"] = "Settings saved.",
        ["settings.invalid"] = "Not saved: {0}",
        ["settings.noservice"] = "The MediaWizz service is not running, so settings cannot be loaded or saved.",
        ["cli.usage"] = """
            MediaWizz command line

            Usage: mwz <command> [options]

            Commands:
              status                 Show what the service is doing
              pause                  Pause all work
              resume                 Resume work
              check PATH             Check a file or folder of the collection now
              problems               List files with problems
              accept PATH            Take the present content of a file as good
              tags [PATH]            Show the tags of a file or folder, without PATH the whole vocabulary
              tag PATH TAG…          Add tags (--new: also words the vocabulary does not have yet)
              untag PATH TAG…        Remove tags
              retag OLD NEW          Rename a tag everywhere; OLD stays as a synonym
              find TAG               List the files with a tag
              write-tags PATH        Write the tags to all places again, e.g. missing movie.nfo files
              import-tags PATH       Take over tags from VideoTags, descript.ion or KDE
              explorer               State of the tags column in Explorer
              explorer on|off        Offer the column (administrator)
              explorer show|hide     Show it in the details view by itself
              explorer test FILE     What Explorer gets to see for a file
              explorer restart       Restart Explorer
              settings               Show the settings file in use
              install [--data DIR] [--protect]
                                     Register the service and the tray (administrator)
              uninstall              Remove the service and the tray autostart (administrator)
              version                Show the version
            """,
        ["cli.unknown"] = "Unknown command: {0}",
        ["cli.noservice"] = "The MediaWizz service is not running.",
        ["cli.paused"] = "Paused.",
        ["cli.resumed"] = "Resumed.",
        ["cli.admin"] = "This needs an administrator command prompt.",
        ["cli.installed"] = "Service installed and started. Data folder: {0}",
        ["cli.unprotected"] = "The program folder could not be protected, so other users can change the program: {0}",
        ["cli.uninstalled"] = "Service removed. The data folder was left in place: {0}",
        ["cli.failed"] = "Failed: {0}",
        ["event.new"] = "new",
        ["event.changed"] = "changed",
        ["event.moved"] = "moved",
        ["event.deleted"] = "deleted",
        ["event.renamed"] = "renamed",
        ["error.settings"] = "Settings file {0} is invalid: {1}",
        ["layout.tab"] = "Folder layout",
        ["layout.pattern"] = "Pattern",
        ["layout.kind"] = "Contains",
        ["layout.genre"] = "Genre as tag",
        ["layout.series"] = "Series as tag",
        ["layout.up"] = "Up",
        ["layout.down"] = "Down",
        ["layout.parts"] = "Part folders inside a movie (wildcards * and ?), one per line",
        ["layout.help"] = "Patterns are relative to each watched folder and tried from top to bottom. Placeholders in angle brackets: <Genre>, <Series>, <Movie>; any other name (e.g. <Label>) is kept for later rules. A folder name may mix text and placeholders, e.g. <Genre> (<Label>).",
        ["layout.test"] = "Try a folder (relative to a watched folder):",
        ["layout.none"] = "No pattern matches.",
        ["layout.match"] = "Pattern {0}: {1}",
        ["kind.Movie"] = "Movies",
        ["kind.Clips"] = "Clips",
        ["ha.tab"] = "Home Assistant",
        ["ha.connection"] = "Connection",
        ["ha.none"] = "None",
        ["ha.mqtt"] = "MQTT (device with sensors, takes commands)",
        ["ha.webhook"] = "Webhook (sends only)",
        ["ha.broker"] = "Broker",
        ["ha.port"] = "Port",
        ["ha.tls"] = "Encrypted connection (TLS)",
        ["ha.user"] = "User",
        ["ha.password"] = "Password",
        ["ha.password.again"] = "The password belongs to the previous broker and user. Please enter it again.",
        ["ha.topic"] = "First part of the MQTT topics",
        ["ha.prefix"] = "Discovery prefix of Home Assistant",
        ["ha.commands"] = "Accept commands: pause, resume, check",
        ["ha.url"] = "Webhook address",
        ["ha.test"] = "Test connection",
        ["ha.testing"] = "Connecting…",
        ["ha.works"] = "The connection works.",
        ["ha.connected"] = "connected",
        ["ha.connecting"] = "connecting",
        ["ha.timeout"] = "no answer",
        ["ha.refused"] = "user or password refused",
        ["ha.lost"] = "connection lost",
        ["ha.state"] = "State",
        ["ha.files"] = "Files",
        ["ha.to_measure"] = "To be measured",
        ["ha.to_check"] = "To be checked",
        ["ha.to_check_tb"] = "To be checked (size)",
        ["ha.problems"] = "Problems",
        ["ha.volume"] = "Volume {0}",
        ["ha.event"] = "Check result",
        ["ha.paused"] = "Paused",
        ["held.None"] = "ready",
        ["held.User"] = "paused by hand",
        ["held.QuietHours"] = "quiet hours",
        ["held.Cpu"] = "processor busy",
        ["held.ForeignReads"] = "other programs are reading",
        ["held.Settling"] = "waiting for calm",
        ["tags.unknown"] = "The vocabulary has no tag '{0}'. Add it with --new.",
        ["tags.unknown.similar"] = "The vocabulary has no tag '{0}'. Did you mean: {1}? Otherwise add it with --new.",
        ["tags.changed"] = "Tags changed in {0:N0} files.",
        ["tags.none"] = "No tags.",
        ["tags.automatic"] = "automatic: {0}",
        ["tags.free"] = "not in the vocabulary",
        ["kind.Genre"] = "Genre",
        ["kind.Term"] = "Sub-term",
        ["kind.Performer"] = "Performer",
        ["kind.Studio"] = "Studio",
        ["kind.Series"] = "Series",
        ["kind.Free"] = "Free tag",
        ["shell.tags"] = "Edit tags…",
        ["tags.title"] = "MediaWizz – tags",
        ["tags.filter"] = "Type to filter, Enter ticks the highlighted match",
        ["tags.selected"] = "{0:N0} items selected",
        ["tags.files"] = "{0:N0} files",
        ["tags.new"] = "new",
        ["tags.add"] = "Add “{0}” as a new tag",
        ["tags.chosen"] = "Chosen: {0}",
        ["tags.name"] = "Tag",
        ["tags.kind"] = "Kind",
        ["tags.parent"] = "Belongs to",
        ["tags.synonyms"] = "Synonyms (commas)",
        ["tags.count"] = "Files",
        ["tags.help"] = "Files carry the name of a tag; synonyms lead to it. “Belongs to” names the tag above a sub-term. A new name here is carried over to the files, and the old one stays as a synonym.",
        ["tags.suggest"] = "Add genres from the folder names",
        ["tags.stream"] = "Store tags with the file (NTFS stream xdg.tags)",
        ["tags.descript"] = "Store tags in descript.ion (Take Command, file managers)",
        ["tags.nfo"] = "Tags for Kodi and Plex (.nfo, movies only)",
        ["nfo.off"] = "none",
        ["nfo.update"] = "only where an .nfo exists",
        ["nfo.create"] = "create a movie.nfo where there is none",
        ["tags.outside"] = "Not part of the collection: the tags are kept with the file only.",
        ["tags.outside.some"] = "{0:N0} of them are not part of the collection: their tags are kept with the file only.",
        ["tags.nostream"] = "{0}: the tags could not be stored ({1}). Only NTFS drives can hold them.",
        ["explorer.tab"] = "Explorer",
        ["explorer.column"] = "Show tags in Explorer (column “Tags”, details pane, tool tip)",
        ["explorer.show"] = "Show the column by itself in the details view",
        ["explorer.help"] = "The first setting is for all users and needs an administrator. The second is for the current user: new folders get the column by default, and it is added to the saved views in the collection and in video folders. A copy of all views is kept in %LOCALAPPDATA%\\MediaWizz. Tags are edited with “Edit tags…”; in Explorer they can only be read.",
        ["explorer.on"] = "Tags in Explorer: on",
        ["explorer.off"] = "Tags in Explorer: off",
        ["explorer.shown"] = "Column in the details view: shown by itself",
        ["explorer.hidden"] = "Column in the details view: only when chosen",
        ["explorer.views"] = "Column added to {0:N0} saved views. Previous state: {1}",
        ["explorer.restart"] = "Explorer notices this after a restart (mwz explorer restart, or sign out and in).",
        ["explorer.restart.ask"] = "Explorer notices this only after a restart. Its open windows will close. Restart it now?",
        ["explorer.failed"] = "Explorer could not be set up: {0}",
        ["explorer.videotags"] = "VideoTags is still registered. Please uninstall it first.",
        ["held.Offline"] = "offline",
    };

    private static readonly Dictionary<string, string> German = new()
    {
        ["state.running"] = "Arbeitet",
        ["state.idle"] = "Überwacht",
        ["state.ready"] = "bereit",
        ["state.walking"] = "erfasst Dateien",
        ["state.measuring"] = "vermisst",
        ["state.checking"] = "prüft",
        ["hint.ffmpeg"] = "ffmpeg.exe wurde nicht gefunden, daher wird nichts auf Abspielbarkeit geprüft. Den Pfad in den Einstellungen (Prüfen) angeben.",
        ["status.tocheck"] = "Noch zu prüfen: {0:N0} ({1:0.0} TB)",
        ["status.problems"] = "Probleme: {0:N0}",
        ["notice.good"] = "{0}: fehlerfrei",
        ["notice.bad"] = "{0}: fehlerhaft, siehe Liste der Probleme",
        ["notice.done"] = "Prüfung fertig: {0:N0} Dateien, {1:N0} mit Problemen",
        ["notice.corrupt"] = "{0}: Der Inhalt hat sich von selbst verändert. Laufwerk oder Datei ist beschädigt.",
        ["check.outside"] = "Gehört nicht zur überwachten Sammlung: {0}",
        ["check.nothing"] = "Nichts zu tun für {0}",
        ["check.requested"] = "{0:N0} Dateien werden als Nächstes geprüft.",
        ["check.accepted"] = "Der jetzige Inhalt gilt nun als richtig.",
        ["shell.check"] = "Mit MediaWizz prüfen",
        ["problem.damaged"] = "beschädigt",
        ["problem.unplayable"] = "nicht abspielbar",
        ["problem.mismatch"] = "weicht von älterer Prüfsumme ab",
        ["problem.corrupt"] = "Inhalt von selbst verändert",
        ["problem.unreadable"] = "nicht lesbar",
        ["measure.empty"] = "leere Datei",
        ["measure.unknown"] = "kein bekanntes Medienformat",
        ["measure.timeout"] = "kein Ergebnis innerhalb der Zeit",
        ["measure.crash"] = "bringt das Messprogramm zum Absturz",
        ["measure.unreadable"] = "keine brauchbare Antwort des Messprogramms",
        ["describe.ends"] = "endet bei {0} von {1}",
        ["describe.spots"] = "Fehler an {0:N0} Stellen",
        ["problems.title"] = "MediaWizz – Probleme",
        ["problems.none"] = "Keine Probleme gefunden.",
        ["problems.file"] = "Datei",
        ["problems.kind"] = "Problem",
        ["problems.detail"] = "Einzelheiten",
        ["problems.show"] = "Im Explorer zeigen",
        ["problems.again"] = "Erneut prüfen",
        ["problems.accept"] = "Jetzigen Inhalt übernehmen",
        ["tray.problems"] = "Probleme ({0:N0})…",
        ["settings.check"] = "Prüfen",
        ["settings.check.playback"] = "Videos vollständig auf Abspielbarkeit und Fehler prüfen",
        ["settings.check.checksums"] = "Prüfsummen (CRC32) berechnen und auf veränderten Inhalt achten",
        ["settings.check.stream"] = "Prüfsumme an der Datei speichern (NTFS-Stream, wie RapidCRC)",
        ["settings.check.sfv"] = "In jedem Ordner eine Prüfsummenliste (.sfv) führen",
        ["settings.check.verify"] = "Prüfsummen erneut vergleichen nach (Tagen, 0 = nie)",
        ["settings.check.ffmpeg"] = "ffmpeg.exe (leer: im PATH suchen)",
        ["settings.check.threads"] = "Prozessor-Threads je Video",
        ["settings.browse"] = "Durchsuchen…",
        ["state.paused"] = "Pausiert",
        ["state.offline"] = "Dienst läuft nicht",
        ["reason.user"] = "von Hand angehalten",
        ["reason.quiet"] = "Ruhezeit",
        ["reason.cpu"] = "Prozessor ausgelastet ({0:0} %)",
        ["reason.reads"] = "andere Programme lesen ({0:0.0} MB/s)",
        ["reason.settling"] = "wieder ruhig, weiter in {0:0} s",
        ["reason.offline"] = "Laufwerk nicht erreichbar",
        ["status.files"] = "Bekannte Dateien: {0:N0}",
        ["status.queue"] = "Noch zu vermessen: {0:N0}",
        ["settings.folderfile"] = "Name der versteckten Ergebnisdatei in jedem Ordner (leer: keine)",
        ["status.volume"] = "{0}: {1}",
        ["tray.pause"] = "Anhalten",
        ["tray.resume"] = "Fortsetzen",
        ["tray.log"] = "Protokoll öffnen",
        ["tray.settings"] = "Einstellungen…",
        ["tray.exit"] = "Tray beenden",
        ["settings.title"] = "MediaWizz – Einstellungen",
        ["settings.general"] = "Allgemein",
        ["settings.collection"] = "Sammlung",
        ["settings.load"] = "Lastschutz",
        ["settings.tags"] = "Tags",
        ["settings.language"] = "Sprache",
        ["settings.language.auto"] = "Sprache von Windows",
        ["settings.datadir"] = "Datenordner",
        ["settings.roots"] = "Überwachte Ordner",
        ["settings.exclude"] = "Auszulassende Ordnernamen",
        ["settings.extensions"] = "Endungen von Mediendateien",
        ["settings.cpu"] = "Anhalten, wenn der Prozessor stärker ausgelastet ist als (%)",
        ["settings.reads"] = "Laufwerk schonen, wenn andere Programme mehr lesen als (MB/s)",
        ["settings.resume"] = "Weitermachen nach ruhiger Zeit von (Sekunden)",
        ["settings.quiet"] = "Ruhezeiten, eine pro Zeile (z. B. 18:00-23:30)",
        ["settings.add"] = "Hinzufügen…",
        ["settings.remove"] = "Entfernen",
        ["settings.save"] = "Speichern",
        ["settings.cancel"] = "Abbrechen",
        ["settings.saved"] = "Einstellungen gespeichert.",
        ["settings.invalid"] = "Nicht gespeichert: {0}",
        ["settings.noservice"] = "Der MediaWizz-Dienst läuft nicht, daher lassen sich die Einstellungen weder laden noch speichern.",
        ["cli.usage"] = """
            MediaWizz-Kommandozeile

            Aufruf: mwz <Befehl> [Optionen]

            Befehle:
              status                 Zeigt, was der Dienst gerade tut
              pause                  Hält alle Arbeiten an
              resume                 Setzt die Arbeiten fort
              check PFAD             Prüft eine Datei oder einen Ordner der Sammlung sofort
              problems               Listet Dateien mit Problemen
              accept PFAD            Übernimmt den jetzigen Inhalt einer Datei als richtig
              tags [PFAD]            Zeigt die Tags einer Datei oder eines Ordners, ohne PFAD den ganzen Wortschatz
              tag PFAD TAG…          Fügt Tags hinzu (--new: auch Wörter, die noch nicht im Wortschatz stehen)
              untag PFAD TAG…        Entfernt Tags
              retag ALT NEU          Benennt ein Tag überall um; ALT bleibt als Synonym
              find TAG               Listet die Dateien mit einem Tag
              write-tags PFAD        Schreibt die Tags erneut an alle Stellen, z. B. fehlende movie.nfo
              import-tags PFAD       Übernimmt Tags aus VideoTags, descript.ion oder KDE
              explorer               Zustand der Tag-Spalte im Explorer
              explorer on|off        Bietet die Spalte an (Administrator)
              explorer show|hide     Zeigt sie in der Detailansicht von selbst
              explorer test DATEI    Was der Explorer zu einer Datei zu sehen bekommt
              explorer restart       Startet den Explorer neu
              settings               Zeigt die verwendete Einstellungsdatei
              install [--data DIR] [--protect]
                                     Richtet Dienst und Tray ein (Administrator)
              uninstall              Entfernt Dienst und Tray-Autostart (Administrator)
              version                Zeigt die Version
            """,
        ["cli.unknown"] = "Unbekannter Befehl: {0}",
        ["cli.noservice"] = "Der MediaWizz-Dienst läuft nicht.",
        ["cli.paused"] = "Angehalten.",
        ["cli.resumed"] = "Fortgesetzt.",
        ["cli.admin"] = "Das geht nur in einer Eingabeaufforderung als Administrator.",
        ["cli.installed"] = "Dienst eingerichtet und gestartet. Datenordner: {0}",
        ["cli.unprotected"] = "Der Programmordner ließ sich nicht schützen, andere Benutzer können das Programm also verändern: {0}",
        ["cli.uninstalled"] = "Dienst entfernt. Der Datenordner bleibt erhalten: {0}",
        ["cli.failed"] = "Fehlgeschlagen: {0}",
        ["event.new"] = "neu",
        ["event.changed"] = "geändert",
        ["event.moved"] = "verschoben",
        ["event.deleted"] = "gelöscht",
        ["event.renamed"] = "umbenannt",
        ["error.settings"] = "Die Einstellungsdatei {0} ist fehlerhaft: {1}",
        ["layout.tab"] = "Ordnerstruktur",
        ["layout.pattern"] = "Muster",
        ["layout.kind"] = "Enthält",
        ["layout.genre"] = "Genre als Tag",
        ["layout.series"] = "Serie als Tag",
        ["layout.up"] = "Nach oben",
        ["layout.down"] = "Nach unten",
        ["layout.parts"] = "Teilordner innerhalb eines Films (Platzhalter * und ?), einer pro Zeile",
        ["layout.help"] = "Die Muster gelten relativ zu jedem überwachten Ordner und werden von oben nach unten probiert. Platzhalter in spitzen Klammern: <Genre>, <Series>, <Movie>; jeder andere Name (z. B. <Label>) wird für spätere Regeln aufgehoben. Ein Ordnername darf Text und Platzhalter mischen, z. B. <Genre> (<Label>).",
        ["layout.test"] = "Ordner ausprobieren (relativ zu einem überwachten Ordner):",
        ["layout.none"] = "Kein Muster passt.",
        ["layout.match"] = "Muster {0}: {1}",
        ["kind.Movie"] = "Filme",
        ["kind.Clips"] = "Clips",
        ["ha.tab"] = "Home Assistant",
        ["ha.connection"] = "Verbindung",
        ["ha.none"] = "Keine",
        ["ha.mqtt"] = "MQTT (Gerät mit Sensoren, nimmt Befehle an)",
        ["ha.webhook"] = "Webhook (sendet nur)",
        ["ha.broker"] = "Broker",
        ["ha.port"] = "Port",
        ["ha.tls"] = "Verschlüsselte Verbindung (TLS)",
        ["ha.user"] = "Benutzer",
        ["ha.password"] = "Passwort",
        ["ha.password.again"] = "Das Passwort gehört zum bisherigen Broker und Benutzer. Bitte neu eingeben.",
        ["ha.topic"] = "Erster Teil der MQTT-Topics",
        ["ha.prefix"] = "Discovery-Präfix von Home Assistant",
        ["ha.commands"] = "Befehle annehmen: anhalten, fortsetzen, prüfen",
        ["ha.url"] = "Adresse des Webhooks",
        ["ha.test"] = "Verbindung testen",
        ["ha.testing"] = "Verbinde…",
        ["ha.works"] = "Die Verbindung funktioniert.",
        ["ha.connected"] = "verbunden",
        ["ha.connecting"] = "verbindet",
        ["ha.timeout"] = "keine Antwort",
        ["ha.refused"] = "Benutzer oder Passwort abgelehnt",
        ["ha.lost"] = "Verbindung verloren",
        ["ha.state"] = "Zustand",
        ["ha.files"] = "Dateien",
        ["ha.to_measure"] = "Noch zu vermessen",
        ["ha.to_check"] = "Noch zu prüfen",
        ["ha.to_check_tb"] = "Noch zu prüfen (Größe)",
        ["ha.problems"] = "Probleme",
        ["ha.volume"] = "Laufwerk {0}",
        ["ha.event"] = "Prüfergebnis",
        ["ha.paused"] = "Angehalten",
        ["held.None"] = "bereit",
        ["held.User"] = "von Hand angehalten",
        ["held.QuietHours"] = "Ruhezeit",
        ["held.Cpu"] = "Prozessor ausgelastet",
        ["held.ForeignReads"] = "andere Programme lesen",
        ["held.Settling"] = "wartet auf Ruhe",
        ["tags.unknown"] = "Der Wortschatz kennt „{0}“ nicht. Mit --new aufnehmen.",
        ["tags.unknown.similar"] = "Der Wortschatz kennt „{0}“ nicht. Gemeint: {1}? Sonst mit --new aufnehmen.",
        ["tags.changed"] = "Tags bei {0:N0} Dateien geändert.",
        ["tags.none"] = "Keine Tags.",
        ["tags.automatic"] = "automatisch: {0}",
        ["tags.free"] = "nicht im Wortschatz",
        ["kind.Genre"] = "Genre",
        ["kind.Term"] = "Unterbegriff",
        ["kind.Performer"] = "Darsteller",
        ["kind.Studio"] = "Studio",
        ["kind.Series"] = "Serie",
        ["kind.Free"] = "Freies Tag",
        ["shell.tags"] = "Tags bearbeiten…",
        ["tags.title"] = "MediaWizz – Tags",
        ["tags.filter"] = "Tippen zum Filtern, Enter hakt den markierten Treffer an",
        ["tags.selected"] = "{0:N0} Einträge ausgewählt",
        ["tags.files"] = "{0:N0} Dateien",
        ["tags.new"] = "neu",
        ["tags.add"] = "„{0}“ als neues Tag aufnehmen",
        ["tags.chosen"] = "Gewählt: {0}",
        ["tags.name"] = "Tag",
        ["tags.kind"] = "Art",
        ["tags.parent"] = "Gehört zu",
        ["tags.synonyms"] = "Synonyme (mit Komma)",
        ["tags.count"] = "Dateien",
        ["tags.help"] = "An den Dateien steht der Name eines Tags, Synonyme führen dorthin. „Gehört zu“ nennt das Tag über einem Unterbegriff. Ein neuer Name wird bei allen Dateien übernommen, der alte bleibt als Synonym.",
        ["tags.suggest"] = "Genres aus den Ordnernamen aufnehmen",
        ["tags.stream"] = "Tags an der Datei speichern (NTFS-Stream xdg.tags)",
        ["tags.descript"] = "Tags in descript.ion speichern (Take Command, Dateimanager)",
        ["tags.nfo"] = "Tags für Kodi und Plex (.nfo, nur bei Filmen)",
        ["nfo.off"] = "keine",
        ["nfo.update"] = "nur, wo es schon eine .nfo gibt",
        ["nfo.create"] = "movie.nfo anlegen, wo noch keine ist",
        ["tags.outside"] = "Nicht in der Sammlung: Die Tags stehen nur an der Datei selbst.",
        ["tags.outside.some"] = "{0:N0} davon sind nicht in der Sammlung: Ihre Tags stehen nur an der Datei selbst.",
        ["tags.nostream"] = "{0}: Die Tags ließen sich nicht speichern ({1}). Das geht nur auf NTFS-Laufwerken.",
        ["explorer.tab"] = "Explorer",
        ["explorer.column"] = "Tags im Explorer anzeigen (Spalte „Markierungen“, Detailbereich, Infotext)",
        ["explorer.show"] = "Spalte in der Detailansicht von selbst zeigen",
        ["explorer.help"] = "Die erste Einstellung gilt für alle Benutzer und braucht einen Administrator. Die zweite gilt nur für den angemeldeten Benutzer: Neue Ordner bekommen die Spalte von vornherein, und sie wird in den gespeicherten Ansichten der Sammlung und von Videoordnern ergänzt. Eine Kopie aller Ansichten liegt dann in %LOCALAPPDATA%\\MediaWizz. Bearbeitet werden Tags mit „Tags bearbeiten…“, im Explorer sind sie nur lesbar.",
        ["explorer.on"] = "Tags im Explorer: an",
        ["explorer.off"] = "Tags im Explorer: aus",
        ["explorer.shown"] = "Spalte in der Detailansicht: erscheint von selbst",
        ["explorer.hidden"] = "Spalte in der Detailansicht: nur wenn man sie auswählt",
        ["explorer.views"] = "Spalte in {0:N0} gespeicherten Ansichten ergänzt. Bisheriger Stand: {1}",
        ["explorer.restart"] = "Der Explorer merkt das erst nach einem Neustart (mwz explorer restart, oder ab- und wieder anmelden).",
        ["explorer.restart.ask"] = "Der Explorer merkt das erst nach einem Neustart. Seine offenen Fenster schließen sich dabei. Jetzt neu starten?",
        ["explorer.failed"] = "Der Explorer ließ sich nicht einrichten: {0}",
        ["explorer.videotags"] = "VideoTags ist noch eingerichtet. Bitte erst deinstallieren.",
        ["held.Offline"] = "nicht erreichbar",
    };
}
