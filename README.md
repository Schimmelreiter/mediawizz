# <img src="assets/mediawizz.png" width="40" alt=""> MediaWizz

*[Deutsche Fassung](README.de.md)*

MediaWizz looks after a large video collection on Windows. It runs as a service in the background, keeps track of every media file, and will measure, check and tag them without getting in the way of anyone watching.

Planned, in this order:

1. **Base** (done): service, tray icon, command line, database, change journal, load protection, settings window
2. **Measure** (done): technical data per file, one hidden `.movie.yaml` per folder
3. **Check** (done): playability (full decode), CRC32 in an NTFS stream, `.sfv` and database, bit-rot alarm, Explorer right-click
4. **Home Assistant** (done): status over MQTT or webhook, commands
5. **Tags** (done): controlled vocabulary, synonyms, `movie.nfo` for Kodi and Plex, edit window
6. **Explorer column** (this version): tags as a column and in the properties
7. **Review**: contact sheets and targeted previews

## What it does today

- Watches the folders you choose. Junctions below them are followed, so genres can be moved between volumes (RAID enclosures) while their paths stay the same; the database keys every file by that logical path.
- Learns about new, changed, renamed, moved and deleted files from each volume's NTFS change journal instead of scanning. A volume is walked completely only the first time, when its journal was reset, or when files vanished together with their folder.
- A file seen on another volume after a move is marked for verification. Files on a volume that is offline are never marked as deleted.
- Measures new and changed files with MediaInfo: codec, resolution, frame rate, bitrate, bits per pixel, encoder, audio tracks, files that end too early. This runs in a program of its own, so a broken file cannot take the service down. Where MediaInfo finds nothing to play, no duration, or never finishes, ffprobe is asked as well (it comes with ffmpeg and has to lie next to it); a file that neither can read counts as a problem.
- Writes the results of a folder to a hidden `.movie.yaml` in it (name adjustable, or none). They travel with the folder and are read back instead of measuring again.
- **Checks every video completely**, if you want: ffmpeg plays each file from start to end without output. Oddities of the container that nobody notices do not count; real faults are counted by place. The verdict is *ok*, *minor* (a few short faults), *damaged* or *unplayable*. A file that ends long before its stated duration is found too.
- **Watches the content** with a CRC32 per file, computed in the same pass. It is kept in the database, in the NTFS stream `CRC32` of the file (as RapidCRC does; the file's dates do not change) and in an `.sfv` list per folder. Lists made by others are only added to. If size and date are unchanged but the content is not, MediaWizz raises an alarm; an older checksum that does not agree is reported and never overwritten. Files are compared again after being moved to another volume and otherwise every 180 days.
- "Check with MediaWizz" in the Explorer menu of media files and folders. The tray icon reports the result and lists the problems.
- **Load protection.** "Idle" means spare capacity, not "nobody at the keyboard": a volume is left alone while other programs read a lot from it (a copy, a backup; 20 MB/s by default), all work pauses while the processor is busy and during quiet hours, and work resumes only after a calm period. MediaWizz itself runs with the lowest processor and I/O priority, so a film being played from the same volume gets its data first and is no reason to stop.
- Backs up its database every day (the last 7 are kept).

## Install

Unpack the release zip to a folder of your choice, e.g. `D:\Programme\MediaWizz`, then in an administrator command prompt:

```
mwz install
mwz install --data E:\Data\MediaWizz
```

The first form keeps database, settings, logs and backups in `C:\ProgramData\MediaWizz`, the second elsewhere. Install registers the service (delayed automatic start, restarts after a crash) and starts the tray icon at every sign-in. With `--protect` only administrators can change the program folder from then on. That is advisable on a computer with several users: outside `C:\Program Files` Windows usually lets every user write, and whoever can replace the program gets the rights of the system. `mwz uninstall` removes both and leaves the data folder.

Then open **Settings…** from the tray icon and add the folders to watch.

## Settings

Everything specific to a collection is a setting, not code. The settings window (tray icon → Settings…) has these pages:

- **General**: language (Windows display language, German, English), data folder
- **Collection**: folders to watch, folder names to skip anywhere, media file extensions, name of the results file
- **Folder layout**: how the folders below a watched folder are organised
- **Checking**: check videos completely, checksums, where to store them, ffmpeg
- **Load protection**: processor limit, read limit for other programs, calm period, quiet hours
- **Home Assistant**: connection over MQTT or webhook
- **Tags**: the tag vocabulary, where to store tags, `.nfo`
- **Explorer**: tags as a column

The service owns the settings file `mediawizz.yaml` in the data folder; the window asks the service to save. Editing the file by hand is fine while the service is stopped.

### Folder layout

Patterns are relative to each watched folder and are tried from top to bottom; the first match wins. Placeholders are written in angle brackets: `<Genre>`, `<Series>` and `<Movie>` have a meaning, any other name (for instance `<Label>`) is kept for later rules. A folder name may mix text and placeholders.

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

`kind` is `Movie` (one movie per folder) or `Clips` (a folder of loose files). Folders inside a movie folder that hold its parts (CD1, VIDEO_TS, BDMV …) are listed under `part_folders`; they belong to the movie above them. The settings window has a box to try a folder against the patterns.

### Checking

```yaml
check:
  playback: true            # play every file completely and note faults
  checksums: true           # CRC32
  checksum_stream: true     # NTFS stream CRC32
  checksum_sfv: true        # .sfv per folder
  verify_after_days: 180    # 0: never
  ffmpeg: D:\Tools\ffmpeg.exe
  threads: 6
```

[ffmpeg](https://ffmpeg.org) is not included; version 6.1 or later is needed. Without a path MediaWizz searches its own folder and PATH. The service runs ffmpeg under the account LocalService without privileges and with low integrity, so a crafted video or a replaced ffmpeg does not get the rights of the system; its folder must be readable for all users. A complete check reads every byte once: expect days to weeks for a large collection. It pauses and resumes with the load protection.

### Load protection

```yaml
load:
  cpu_limit_percent: 60
  foreign_read_limit_mb_per_second: 20
  resume_after_seconds: 120
  quiet_hours:
  - 18:00-23:30
```

### Tags

Tags come from a vocabulary, so that typing errors do not become tags. Every word has a kind (`genre`, `term`, `performer`, `studio`, `series`, `free`), may have synonyms and, as a sub-term, a parent. Files always carry the proper name; synonyms lead to it. Genre and series can come from the folder names (see folder layout).

```yaml
tags:
  vocabulary:
  - name: Drama
    kind: genre
    synonyms: [Tear-jerkers]
  - name: Courtroom
    kind: term
    parent: Drama
  stream: true      # NTFS stream xdg.tags of the file
  descript: true    # descript.ion, shown by Take Command and file managers
  nfo: create       # off, update (existing files only), create
```

The media files themselves are never changed, and their dates stay. Tags also stand in the results file of the folder and come back from there. The stream at the file always wins: if another program changes the tags there, or a file joins the collection that already has tags, database, `descript.ion` and `.nfo` follow. A stream that goes missing is written again, for example after the file was overwritten or replaced by a copy, which takes every stream away; tags are only dropped when the stream alone was removed from a file that had it. A file restored from a backup or a shadow copy brings the stream of that time along, and that one wins as well. Video files outside the collection can be tagged as well; their tags are kept in the stream only. For Kodi and Plex they go to the `.nfo` of a movie, genres as `<genre>`, all others with their parents as `<tag>`; entries from elsewhere stay. A movie without an `.nfo` gets a small `movie.nfo` when it is tagged. Kodi and Plex then no longer look it up online; if you want that, choose `update`.

The window opens from the Explorer menu (**Edit tags…**) for one or many files and folders. Typing filters the vocabulary, Enter ticks the highlighted match; a new word has to be added on purpose. The vocabulary itself is on the page **Tags** of the settings.

### Explorer

Explorer can show the tags in its column **Tags**, in the details pane and in the tool tip. The page **Explorer** of the settings switches that on for all users (with a prompt for an administrator), `mwz explorer on` does the same.

A second setting makes the column appear in the details view by itself, for the current user: new folders get it by default, and it is added to the saved views in the collection and in video folders. All other saved views stay as they are. A copy of them is kept in `%LOCALAPPDATA%\MediaWizz` first.

Technically this is a property handler (`MediaWizzShell.dll`) that reads the stream `xdg.tags` and passes everything else, like duration and resolution, on to the handler Windows brings along. While it is active, Explorer cannot edit the properties of video files: that would write into the files. What was registered before is saved and comes back with `mwz explorer off` or `mwz uninstall`. An update of Windows may restore its own handlers; the service notices at its next start.

### Home Assistant

One of two ways, on the page **Home Assistant**:

- **MQTT** (broker needed, e.g. the Mosquitto add-on; Home Assistant 2024.12 or newer). MediaWizz announces itself as a device with sensors for its state, the files, what is left to measure and to check, the problems and every volume, a switch to pause it, and an event entity for check results.
- **Webhook**: posts the same numbers and events as JSON (`event_type` is `state`, `problem` or `finished`) to a webhook trigger. No commands.

The password is encrypted for the service account, is never handed out again, and has to be entered anew when broker, port, encryption or user change. File names appear only in problem events, not in the state of a sensor.

```yaml
home_assistant:
  connection: mqtt          # none, mqtt, webhook
  broker: homeassistant.local
  port: 1883
  user: mediawizz
  topic: mediawizz
  commands: true
```

Topics, with the computer's name in lower case as `<pc>`:

| Topic | Content |
|---|---|
| `mediawizz/<pc>/state` | all numbers (retained) |
| `mediawizz/<pc>/available` | `online` or `offline` (retained) |
| `mediawizz/<pc>/event` | `problem` with path, kind and detail; `finished` after a check asked for by hand |
| `mediawizz/<pc>/folder` | a folder with new results, also one that is new, was renamed or is gone; relative to its watched folder |
| `mediawizz/<pc>/command` | `pause`, `resume` or `{"command": "check", "path": "Drama/Some movie", "id": "1"}` |
| `mediawizz/<pc>/result` | answer to a command, with its `id` |

A path is relative to a watched folder or complete, and only paths inside the collection are accepted. Nothing else can be done over MQTT; `commands: false` turns even that off.

## Command line

```
mwz status      what the service is doing, per volume
mwz pause       pause all work
mwz resume      resume
mwz check PATH  check a file or folder now
mwz problems    list files with problems
mwz accept PATH take the present content of a file as good
mwz tags [PATH]         tags of a file or folder; without PATH the vocabulary
mwz tag PATH TAG…       add tags (--new: also words the vocabulary lacks)
mwz untag PATH TAG…     remove tags
mwz retag OLD NEW       rename a tag everywhere, or join it with another
mwz find TAG            files with a tag
mwz write-tags PATH     write the tags to all places again
mwz import-tags PATH    take over tags from VideoTags, descript.ion or KDE
mwz explorer            tags column in Explorer: on, off, show, hide, test FILE, restart
mwz settings    path of the settings file in use
mwz version
```

Commands and options are English. Messages are German on a German Windows and English otherwise.

## Building

.NET 10 SDK. `dotnet build` builds everything (also on Linux, for checking); `dotnet test tests/MediaWizz.Tests` runs the tests. Every push to `main` is built on GitHub; a tag `v*` publishes a release zip.

| Project | What |
|---|---|
| `src/MediaWizz.Core` | Settings, database, layouts, load protection, engine (platform-neutral) |
| `src/MediaWizz.Windows` | Change journal, disk counters, priorities, pipe access rules |
| `src/MediaWizz` | `MediaWizz.exe`: service, tray, settings window |
| `src/mwz` | `mwz.exe`: command line |
| `src/MediaWizz.Shell` | `MediaWizzShell.dll`: the Explorer column (C++, CMake, Visual Studio or MinGW-w64) |

## License

MediaWizz is free software under the [GNU General Public License v3.0](LICENSE): you may use, change and pass it on; changed versions that are passed on must stay under the same license, with their source code.

MediaWizz uses [MediaInfo](https://mediaarea.net/MediaInfo) library, Copyright (c) 2002-2026 MediaArea.net SARL (BSD 2-Clause).
