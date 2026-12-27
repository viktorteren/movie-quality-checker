<p align="center"><img src="assets/logo.png" width="128" alt="Logo di Movie quality checker"></p>

# Movie quality checker

Quali film della tua libreria hanno davvero il Dolby Atmos, e in che lingua? Movie quality checker legge le tracce dei file, non il nome, e li divide in elenchi per audio e per qualità video.

*A small Windows and Linux app that sorts your movie library by what the files really contain: Atmos and DTS:X per language, 7.1, 5.1, Dolby Vision, HDR10+. The interface is in Italian.*

![La finestra di Movie quality checker](assets/schermata.png)

*Nella schermata i film e i loro dati sono di esempio.*

## Scarica

| | |
|---|---|
| [**MovieQualityChecker-portatile.zip**](https://github.com/viktorteren/movie-quality-checker/releases/latest/download/MovieQualityChecker-portatile.zip) | Windows 10 e 11, con tutto dentro: estrai e fai doppio clic su `MovieQualityChecker.exe` |
| [**MovieQualityChecker.exe**](https://github.com/viktorteren/movie-quality-checker/releases/latest/download/MovieQualityChecker.exe) | Solo l'app, per chi ha già ffmpeg (`winget install Gyan.FFmpeg`) |

L'eseguibile non è firmato: al primo avvio Windows può mostrare un avviso. Se preferisci, [compilalo da te](#compilare).

## Che cosa fa

- **Audio:** Atmos in italiano, in inglese, in russo o in altre lingue, DTS:X, 7.1, 5.1, con il bitrate di ogni traccia.
- **Video:** Dolby Vision con il profilo e, nel profilo 7, il livello FEL o MEL; HDR10+, HDR10, HLG, SDR; luminosità di picco dichiarata.
- **Tipo:** cartelle Blu-ray (BDMV), remux, rip, WEB. Le cartelle si riconoscono dal contenuto, gli altri tipi dal nome del file.
- **Musica:** file audio separati in Atmos o DTS:X.
- **Nomi sbagliati:** segnala i file che nel nome promettono Atmos o DTS:X e non ce l'hanno.
- **Indice che si aggiorna da solo:** un file spostato o rinominato si riconosce da dimensione e data, senza rileggerlo.
- **Colonne a scelta:** tasto destro, "Colonne", per toglierle o aggiungerne una per ogni lingua trovata; si riordinano trascinando le intestazioni.
- **Ricerca:** in basso, per nome, anche con più parole in qualsiasi ordine (Ctrl+F).
- **Cartelle escluse:** tasto destro su una sottocartella per lasciarla fuori dall'indice, o per riprenderla.
- **Riproduzione:** doppio clic o trascinamento in MPC-BE; se non c'è, si apre il programma predefinito.

I film si spostano solo con "Sposta selezionati", e mai sopra un file che esiste già.

## Linux

Lo stesso programma gira con Mono. Su Debian e Ubuntu:

```sh
sudo apt install mono-mcs mono-runtime libmono-system-windows-forms4.0-cil libmono-system-core4.0-cil \
  libmono-system-xml-linq4.0-cil libgdiplus ffmpeg ca-certificates-mono xdg-utils
mcs -target:winexe -optimize+ -codepage:utf8 -define:LINUX -r:System.Windows.Forms -r:System.Drawing -r:System.Core \
  -r:System.Xml -r:System.Xml.Linq -out:MovieQualityChecker.exe src/MovieQualityChecker.cs
mono MovieQualityChecker.exe
```

## Compilare

Su Windows non serve installare nulla, il compilatore è già nel sistema:

```powershell
./build.ps1          # dist\MovieQualityChecker.exe
./build.ps1 -Zip     # anche il pacchetto portatile, con ffprobe
```

Le prove si lanciano con `powershell -STA -File tests\prova.ps1` e richiedono ffmpeg.

Senza finestra: `MovieQualityChecker.exe "D:\Film" -csv elenco.csv`

## Dati e rete

- L'indice resta sul tuo computer, in `%LOCALAPPDATA%\MovieQualityChecker` (su Linux `~/.local/share/MovieQualityChecker`).
- All'avvio l'app chiede a GitHub se c'è una versione nuova e, solo se dici di sì, si aggiorna. Non fa altre richieste in rete.

## Crediti

Le tracce le legge [ffprobe](https://ffmpeg.org). Il pacchetto portatile contiene la [build di gyan.dev](https://www.gyan.dev/ffmpeg/builds/), con licenza GPL v3; il testo della licenza e il collegamento ai sorgenti sono nello zip.

Dolby Atmos e Dolby Vision sono marchi di Dolby Laboratories, DTS:X di DTS. Questo progetto non è collegato a loro.
