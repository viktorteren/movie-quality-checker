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

- **Audio:** Atmos by language, DTS:X, 7.1 and 5.1, with the bitrate of each track and whether it is lossless or lossy. Sort by 3D audio first or by fidelity first. If a file does not state the language of a track, set it with a right click (the file itself is not changed).
- **Video:** Dolby Vision with its profile and, for profile 7, the FEL or MEL layer; HDR10+, HDR10, HLG, SDR; declared peak brightness.
- **Type:** Blu-ray folders (BDMV), remuxes, rips, WEB. Folders are recognised by their content, the other types by the file name.
- **Music:** separate audio files in Atmos or DTS:X.
- **Misleading names:** flags files whose name promises Atmos or DTS:X when the tracks do not have it.
- **Incomplete files:** finds downloads and copies that did not finish, by looking for empty parts and for files shorter than they declare. It samples the file, so it is quick but can miss small damage.
- **Scenes to test your speakers:** on request, rates from 1 to 5 how much a movie uses the height, rear height, rear and side speakers and lists its best scenes; double-click one to play it in MPC-BE. Height is read only from Dolby TrueHD Atmos tracks. It reads the whole file: a few minutes from a local drive, much longer over a slow network.
- **Atmos MIX** (Windows, experimental): your language has only plain surround, but the original track is TrueHD Atmos? Right-click the movie, then "Open with the Atmos MIX". You hear your language in front and the 3D objects of the original around and above you, and you can switch between your track, the MIX and the original while the movie plays. It is always labelled as a MIX, because it is not an original track, and the movie file is never changed. It needs MPC-BE, truehdd and Dolby Atmos for home theater turned on in Windows. Dolby Atmos in DD+ and DTS:X cannot be mixed, nor can Blu-ray folders that split the movie into several files.
- **Self-updating index:** a moved or renamed video is recognised by size and date, without reading it again.
- **Your columns:** right-click, then "Columns", to remove them or add one for each language found; drag the headers to reorder them.
- **Search:** at the bottom, by name, with several words in any order (Ctrl+F).
- **Excluded folders:** right-click a subfolder to leave it out of the index, or to bring it back.
- **Playback:** double-click, or drag into MPC-BE; without MPC-BE the default player opens. On Windows the app tells you when that player may not pass Atmos or DTS:X on to your soundbar or receiver.
- **Languages:** English, or Italian if that is the system language. Change it in the Options menu.

Movies are moved only when you ask for it, and never over a file that already exists. They are deleted only after you confirm: to the Recycle Bin on the fixed disks of a Windows PC, for good on network drives, removable drives and Linux.

## Linux

The same program runs on Mono. On Debian and Ubuntu:

```sh
sudo apt install mono-mcs mono-runtime libmono-system-windows-forms4.0-cil libmono-system-core4.0-cil \
  libmono-system-xml-linq4.0-cil libgdiplus ffmpeg ca-certificates-mono xdg-utils
mcs -target:winexe -optimize+ -codepage:utf8 -define:LINUX -r:System.Windows.Forms -r:System.Drawing -r:System.Core \
  -r:System.Xml -r:System.Xml.Linq -out:MovieQualityChecker.exe src/MovieQualityChecker.cs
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
- At startup the app asks GitHub whether there is a new version, and updates only if you say yes. You can also check from the Options menu. The first time you analyse a TrueHD Atmos track it offers to download truehdd, if you do not have it. It makes no other network requests.

## Credits

Tracks and sound are read by [ffmpeg and ffprobe](https://ffmpeg.org). The portable package contains the [gyan.dev build](https://www.gyan.dev/ffmpeg/builds/), licensed under GPL v3; the license text and the link to the sources are in the zip. The height of Atmos sounds is decoded by [truehdd](https://github.com/truehdd/truehdd), licensed under Apache 2.0, also in the zip.

Dolby Atmos and Dolby Vision are trademarks of Dolby Laboratories, DTS:X of DTS. This project is not affiliated with them.
