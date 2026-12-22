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

    internal static IReadOnlyCollection<string> GermanKeys => German.Keys;
    internal static IReadOnlyCollection<string> EnglishKeys => English.Keys;

    private static readonly Dictionary<string, string> English = new()
    {
        ["state.running"] = "Working",
        ["state.idle"] = "Watching",
        ["state.ready"] = "ready",
        ["state.walking"] = "listing files",
        ["state.measuring"] = "measuring",
        ["state.paused"] = "Paused",
        ["state.offline"] = "Service not running",
        ["reason.user"] = "paused by hand",
        ["reason.quiet"] = "quiet hours",
        ["reason.cpu"] = "processor busy ({0:0} %)",
        ["reason.reads"] = "other programs are reading ({0:0.0} MB/s)",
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
        ["settings.tags.later"] = "The tag vocabulary (genres, sub-terms, performers, studios, series, free tags, synonyms) is managed here. It arrives with the tagging part of MediaWizz.",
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
              settings               Show the settings file in use
              install [--data DIR]   Register the service and the tray (administrator)
              uninstall              Remove the service and the tray autostart (administrator)
              version                Show the version
            """,
        ["cli.unknown"] = "Unknown command: {0}",
        ["cli.noservice"] = "The MediaWizz service is not running.",
        ["cli.paused"] = "Paused.",
        ["cli.resumed"] = "Resumed.",
        ["cli.admin"] = "This needs an administrator command prompt.",
        ["cli.installed"] = "Service installed and started. Data folder: {0}",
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
    };

    private static readonly Dictionary<string, string> German = new()
    {
        ["state.running"] = "Arbeitet",
        ["state.idle"] = "Überwacht",
        ["state.ready"] = "bereit",
        ["state.walking"] = "erfasst Dateien",
        ["state.measuring"] = "vermisst",
        ["state.paused"] = "Pausiert",
        ["state.offline"] = "Dienst läuft nicht",
        ["reason.user"] = "von Hand angehalten",
        ["reason.quiet"] = "Ruhezeit",
        ["reason.cpu"] = "Prozessor ausgelastet ({0:0} %)",
        ["reason.reads"] = "andere Programme lesen ({0:0.0} MB/s)",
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
        ["settings.tags.later"] = "Hier wird der Tag-Wortschatz gepflegt: Genres, Unterbegriffe, Darsteller, Studios, Serien, freie Tags und Synonyme. Das kommt mit dem Tag-Teil von MediaWizz.",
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
              settings               Zeigt die verwendete Einstellungsdatei
              install [--data DIR]   Richtet Dienst und Tray ein (Administrator)
              uninstall              Entfernt Dienst und Tray-Autostart (Administrator)
              version                Zeigt die Version
            """,
        ["cli.unknown"] = "Unbekannter Befehl: {0}",
        ["cli.noservice"] = "Der MediaWizz-Dienst läuft nicht.",
        ["cli.paused"] = "Angehalten.",
        ["cli.resumed"] = "Fortgesetzt.",
        ["cli.admin"] = "Das geht nur in einer Eingabeaufforderung als Administrator.",
        ["cli.installed"] = "Dienst eingerichtet und gestartet. Datenordner: {0}",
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
    };
}
