<p align="center"><img src="assets/logo.png" width="128" alt="Movie quality checker logo"></p>

# Movie quality checker

Which movies in your library really have Dolby Atmos, and in which language? Movie quality checker reads the tracks inside the files, not the file names, and sorts them into lists by audio and video quality.

## Download

| | |
|---|---|
| [**MovieQualityChecker-portable.zip**](https://github.com/viktorteren/movie-quality-checker/releases/latest/download/MovieQualityChecker-portable.zip) | Windows 10 and 11, everything included: extract it and double-click `MovieQualityChecker.exe` |
| [**MovieQualityChecker.exe**](https://github.com/viktorteren/movie-quality-checker/releases/latest/download/MovieQualityChecker.exe) | The app alone, if you already have ffmpeg (`winget install Gyan.FFmpeg`) |

The executable is not signed, so Windows may show a warning the first time. If you prefer, [build it yourself](#build).

## What it does

- **Audio:** Atmos by language, DTS:X, 7.1 and 5.1, with the bitrate of each track and whether it is lossless or lossy. Choose whether 3D audio or fidelity comes first. If your system does not play Atmos or DTS:X, say so in the Options menu: Atmos in DD+ is only a lossy 5.1 there, so a lossless FLAC or DTS-HD MA track comes before it. If a file does not state the language of a track, set it with a right click (the file itself is not changed).
- **Video:** Dolby Vision with its profile and, for profile 7, the FEL or MEL layer; HDR10+, HDR10, HLG, SDR; declared peak brightness. On Windows a mark tells whether that Dolby Vision version can [really reach your TV](#getting-the-best-out-of-movies-on-windows).
- **Type:** Blu-ray folders (BDMV), remuxes, rips, WEB. Folders are recognised by their content, the other types by the file name.
- **Music:** separate audio files in Atmos or DTS:X.
- **Misleading names:** flags files whose name promises Atmos or DTS:X when the tracks do not have it.
- **Incomplete files:** finds downloads and copies that did not finish, by looking for empty parts and for files shorter than they declare. It samples the file, so it is quick but can miss small damage.
- **Scenes to test your speakers:** on request, rates from 1 to 5 how much a movie uses the height, rear height, rear and side speakers and how much its sounds travel around you, gives it a score to sort by, finds its best moments (from a minute up, where the speakers work well above the average of that movie), and lists its best scenes; double-click one to play it in MPC-BE, or right-click it to choose another way, such as Kodi or the Atmos MIX. Height and movement are read only from Dolby TrueHD Atmos tracks. The score is that of one track, the best one for the test (Atmos first): the app tells you which, because a player may start with another language, where the same scenes can sound much flatter. The analysis can be paused and shows the time left. It reads the whole file: a few minutes from a local drive, much longer over a slow network. If the black bars of that movie are not known yet, they are found during the same read.
- **Atmos MIX** (Windows, experimental): your language has only plain surround, but the original track is TrueHD Atmos? Right-click the movie, then "Choose how to open it" and the Atmos MIX. All the sound comes from your track, so nobody around you speaks another language: the original only tells where each sound goes, also above you. You can switch between your track, the MIX and the original while the movie plays. The wide MIX takes everything around you from the original: it is more precise, but the people around may speak the original language. It is always labelled as a MIX, because it is not an original track, and the movie file is never changed. It needs MPC-BE (or Kodi, [with Dolby Vision](#getting-the-best-out-of-movies-on-windows)), truehdd and Dolby Atmos for home theater turned on in Windows. Dolby Atmos in DD+ and DTS:X cannot be mixed, nor can Blu-ray folders that split the movie into several files.
- **Year:** a column with the year of the movie, from the file, its name or its folder. If it is missing or wrong, right-click an MKV and write it: it goes into the file as the standard DATE_RELEASED tag, and nothing else changes.
- **Downloads folder:** right-click a folder where movies are still arriving and mark it. Its movies are shown as incomplete with only their basic data; the full checks start when they leave that folder.
- **Rename:** press F2, or right-click. Subtitles and audio tracks with the same name are renamed too, and an existing file is never replaced.
- **Remove audio tracks:** right-click an MKV movie or a Blu-ray folder, choose the languages to keep and see how much space you save. A Blu-ray stays a Blu-ray, with its menus, chapters and Dolby Vision (3D discs and movies with several angles are not supported). The app makes a new file without re-encoding anything, checks it, and replaces the original only if you ask for it. Select several movies, or add more while one is being copied: they wait in a queue and are done one after the other. The window shows about how much time is left.
- **Hide black bars:** right-click an MKV movie, then "Black bars". The app looks for them in one point every 30 seconds (up to 240) and writes a note in the header of the file that tells the player not to show them. Nothing is encoded again, and you can undo it. MPC-BE follows the note; VLC ignores it and keeps showing the bars. If the movie switches to a taller picture in some scenes (IMAX versions), the app tells you and hides only what is black in the tallest ones too.
- **Real aspect ratio:** the Aspect ratio column shows 1.78 (16:9) → 2.39 when a 16:9 video has black bars inside, a question mark when it has not been checked, and "1.78 (16:9) variable 2.39 / 1.90" when the picture inside changes format (IMAX versions): most of the movie is 2.39, the tallest scenes 1.90. It also says IMAX when the file name does and the picture confirms it, and IMAX Enhanced when the DTS:X track carries the IMAX mark; other IMAX Enhanced versions, such as those from streaming, cannot be recognised. Incomplete files cannot be checked or changed until they are complete. To check one or more movies, select them, right-click on that column and choose "Check the black bars now"; "Check everything" also finds the scenes for the speakers, reading the movie only once. On Windows, movies on an SSD are checked by themselves, unless you turn it off in Options. Hard disks and NAS are read only when you ask, because it would slow down the other programs.
- **Queues:** the sound analysis and the search for black bars can be paused or cancelled, and "Queue..." lets you change the order or take movies out. Two movies are read at the same time only if they are on different disks (all the folders of a NAS count as one) and the processor is fast enough.
- **Demos:** videos under 15 minutes, such as trailers and test clips, have a list of their own and do not fill those of the movies.
- **Merge two versions:** select two MKV files of the same movie to get a third one with the best video and the audio tracks of both, with "(merged)" added to its name. It goes next to the video or in the folder you choose: on another disk, such as an SSD, it takes less time. The sound is compared in nine points and moved if one version starts later; if the cut or the speed is different, the app refuses, because it would go out of sync.
- **Self-updating index:** a moved or renamed video is recognised by size and date, without reading it again.
- **Your columns:** right-click, then "Columns", to remove them or add one for each language found; drag the headers to reorder them. Sort by duration to spot two copies of the same movie, by number of audio tracks to find the ones worth cleaning up, or by aspect ratio.
- **Search:** at the bottom, by name, with several words in any order (Ctrl+F).
- **Export:** saves the list you are looking at as a CSV sheet for Excel, with one value per column.
- **Excluded folders:** right-click a subfolder to leave it out of the index, or to bring it back.
- **Playback:** double-click, or drag into MPC-BE; without MPC-BE the default player opens. On Windows the app tells you when that player may not pass Atmos or DTS:X on to your soundbar or receiver.
- **Languages:** English, or Italian if that is the system language. Change it in the Options menu.

Movies are moved, renamed or replaced only when you ask for it, and never over a file that already exists. Moves asked while another one is running wait in a queue. They are deleted only after you confirm: to the Recycle Bin on the fixed disks of a Windows PC, for good on network drives, removable drives and Linux.

## Getting the best out of movies on Windows

Things that took a while to find out, and what the app does about them.

### Real Dolby Vision from a PC

Most Windows players turn Dolby Vision into HDR10 or SDR. There is an unofficial [test build of Kodi](https://github.com/dane-9/xbmc-windows-dv/releases) that sends real Dolby Vision to the TV, including the second layer (FEL) of 4K Blu-rays. It needs an NVIDIA card and a Dolby Vision TV on HDMI; a soundbar or receiver in between must let Dolby Vision through. The normal Kodi is not enough.

Right-click a movie, then "Choose how to open it": you see Dolby Vision with the best audio track of each language, and Kodi switches to the one you pick. The first time, choose the `kodi.exe` of that build. The mark in the HDR column says what to expect:

| Mark | Dolby Vision | From Windows |
|---|---|---|
| ✓ | 5, 7 (FEL and MEL), 8.1, 8.4, 8.6 | Works with that build |
| (✓) | One of those, but not declared by the file | Works only if opened from this app (MKV only, experimental) |
| ✓ or ✗ | 10.1 and 10.4 (AV1) | Works with a changed copy of that build, not yet with the official one (see below) |
| ✗ | Others, such as 8.2 or 10.0 | Plays without Dolby Vision, usually in HDR10 |

- **Undeclared Dolby Vision:** some files carry it but do not say so, and players ignore it. The app adds the missing declaration while Kodi reads the movie, without changing or copying the file. Keep the app open until the movie ends.
- **No Dolby Vision logo on the TV?** Many TVs show it only when the signal changes. Stop the movie, wait a few seconds in the Kodi menu and start it again.
- **Dolby Vision stops when another window covers the movie.** Keep other windows on another screen.
- **8.6 is an 8.1 with the wrong label.** It is left over when a 4K Blu-ray (profile 7) is converted. The picture is the same and that Kodi build accepts it as it is, so it needs no fix (checked in its code and in the data of two movies, not yet on a TV). Stricter players may fall back to HDR10.
- **Colours too strong?** TVs often keep a separate picture mode for Dolby Vision: while the movie plays, choose a cinema or dark one. Pink and green faces mean that something is really wrong.
- **Profile 10 (AV1) works, but not yet with the official build.** Test build 4 refuses it. With a small change to Kodi, a 10.1 movie played in real Dolby Vision on our TV; 10.4 is accepted too, but we had no movie to try. The change is [proposed to the author of the build](https://github.com/dane-9/xbmc-windows-dv/pull/16), with its source code. The app recognises our changed copy and marks these movies with ✓.
- The profile list was checked on test build 4 and may change in later ones.

### HDR10+

We have not found a Windows player that sends HDR10+ to the TV: MPC-BE and the Kodi build above send these movies as plain HDR10. If a movie has both HDR10+ and Dolby Vision, choose Dolby Vision.

### Atmos and DTS:X

- The player must send the original track untouched (passthrough or bitstreaming). MPC-BE and Kodi can both do it.
- If only the original language has Atmos, "Choose how to open it" lets you decide for each movie: Dolby Vision with your language, Dolby Vision with the original Atmos, or the [Atmos MIX](#what-it-does), which keeps your language and adds the 3D sounds of the original. The MIX plays in MPC-BE without Dolby Vision or, for MKV files, in the Kodi build above with it (experimental). In that case Kodi gets the movie without its sound, and closes when the MIX does.

### IMAX versions

IMAX in a file name is not an HDR format: some scenes are taller and fill more of the screen. The brightness and the Dolby Vision data can differ from the normal version, so compare the two before deleting one.

## Linux

The same program runs on Mono. On Debian and Ubuntu:

```sh
sudo apt install mono-mcs mono-runtime libmono-system-windows-forms4.0-cil libmono-system-core4.0-cil \
  libmono-system-xml-linq4.0-cil libgdiplus ffmpeg ca-certificates-mono xdg-utils
mcs -target:winexe -optimize+ -codepage:utf8 -define:LINUX -r:System.Windows.Forms -r:System.Drawing -r:System.Core \
  -r:System.Xml -r:System.Xml.Linq -out:MovieQualityChecker.exe src/MovieQualityChecker.cs src/Tracks.cs
mono MovieQualityChecker.exe
```

## Build

Nothing to install on Windows, the compiler is already part of the system:

```powershell
./build.ps1          # dist\MovieQualityChecker.exe
./build.ps1 -Zip     # also the portable package, with ffmpeg and truehdd
```

Run the tests with `powershell -STA -File tests\test.ps1`. They need ffmpeg.

Without a window: `MovieQualityChecker.exe "D:\Movies" -csv list.csv`

## Data and network

- The index stays on your computer, in `%LOCALAPPDATA%\MovieQualityChecker` (on Linux `~/.local/share/MovieQualityChecker`).
- At startup the app asks GitHub whether there is a new version, and updates only if you say yes. You can also check from the Options menu. The first time you analyse a TrueHD Atmos track it offers to download truehdd, if you do not have it. It makes no other requests to the internet.
- A movie with undeclared Dolby Vision, or with the Atmos MIX, is passed to Kodi through a random address that only this PC can reach, and only while the app is open.

## Credits

The code of this app is under the [MIT license](LICENSE).

Tracks and sound are read by [ffmpeg and ffprobe](https://ffmpeg.org). The portable package contains the [gyan.dev build](https://www.gyan.dev/ffmpeg/builds/), licensed under GPL v3; the license text and the link to the sources are in the zip. The height of Atmos sounds is decoded by [truehdd](https://github.com/truehdd/truehdd), licensed under Apache 2.0, also in the zip.

Dolby Atmos and Dolby Vision are trademarks of Dolby Laboratories, DTS:X of DTS. This project is not affiliated with them.
