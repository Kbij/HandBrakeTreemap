# HandBrake Treemap

Een WinDirStat-achtige desktop-tool om **volledige mappen in één keer** om te zetten naar
`.mkv` met HandBrakeCLI, en pas daarna — na jouw controle — de originelen op te ruimen.

## Hoe het werkt

1. **Scan** een mediamap. Je krijgt een mappenboom (zoals WinDirStat) met per map:
   - **Om te zetten** — som van alle video's die nog géén `.mkv` hebben (bestaande `.mkv`'s tellen niet mee)
   - **Aandeel** — balkje: deel van de bovenliggende map
   - **#** — aantal bestanden dat nog moet
   - **Bespaard** — origineel − mkv voor wat al omgezet is
   Mappen waar alles al `.mkv` is, verschijnen niet. Volledig omgezette mappen worden groen.
2. Selecteer een map (of de hoofdmap) → **Zet geselecteerde map om**. Alle bestanden in die
   map *en submappen* worden na elkaar omgezet. Je kunt altijd **Stop** drukken.
   - Het originele bestand blijft **altijd** staan.
   - HandBrake schrijft eerst naar `naam.hbtmp.mkv`; pas bij succes wordt dat `naam.mkv`.
     Een onderbroken omzetting laat dus nooit een half bestand achter dat "klaar" lijkt.
   - **Meerdere mappen in één run:** vink mappen aan in de boom en klik **Zet aangevinkte mappen om**.
     Een map aanvinken vinkt ook zijn submappen aan; vink je daarna een submap uit, dan wordt de
     bovenliggende map half aangevinkt (de eigen bestanden van die map blijven wel mee).
     Boven de knop zie je hoeveel mappen/bestanden/GB aangevinkt zijn. De vinkjes blijven bewaard bij
     een nieuwe scan; **Vinkjes wissen** zet alles uit.
   - **Normaliseer audio** (optioneel): na HandBrake maakt ffmpeg (`loudnorm`, EBU R128, −16 LUFS) alle
     audiosporen van de nieuwe `.mkv` even luid — voor elk bronformaat. De video wordt gekopieerd, alleen de
     audio wordt opnieuw gecodeerd (AAC; stereo 192k, 5.1 384k). Mislukt ffmpeg, dan blijft de HandBrake-`.mkv`
     gewoon staan. Vraagt ffmpeg: `winget install Gyan.FFmpeg`, of `ffmpeg.exe` naast de app / in de projectmap.
     Onder de preset staat altijd of er audio-normalisatie actief is (vinkje en/of DRC/Gain uit de preset).
3. **Controleer**:
   - **Controleer omzettingen** vergelijkt de speelduur van origineel en `.mkv` (via `HandBrakeCLI --scan`).
   - Selecteer een bestand rechts → **Speel origineel** / **Speel .mkv** / **Toon in Verkenner**
     (of dubbelklik) om zelf te kijken.
   - **Min. besparing (%)** (standaard 5%): spaart een omzetting minder, dan wordt de nieuwe `.mkv`
     meteen weggegooid en het origineel hernoemd naar `naam.nomkv.ext`. Het origineel blijft dus behouden.
   - Bestanden met **`.nomkv.`** in de naam worden altijd overgeslagen en tellen niet mee als "om te zetten".
   - **Inline omzetten (origineel meteen verwijderen)** (rood als aangevinkt): om schijfruimte te sparen
     wordt elk bestand meteen afgewerkt: omzetten → controleren (duur) → origineel **definitief** verwijderen
     (niet naar de prullenbak, want die geeft geen ruimte vrij) → volgende bestand. Is de controle niet in
     orde, dan blijft het origineel staan. Stop je tijdens de controle, dan blijft het origineel ook staan.
   - **Timer actief** met een **start**- en **stop**uur (bv. 22:00–07:00): omzetten gebeurt alleen binnen
     dat venster, want het vraagt veel CPU. Klik je buiten het venster op omzetten, dan wacht de wachtrij
     tot het startuur. Op het stopuur wordt het bestand dat bezig is afgebroken (het tijdelijke bestand
     wordt opgeruimd) en bij de volgende start opnieuw gedaan. Je kunt de timer tijdens een run aan- en
     uitzetten of de uren wijzigen; dat geldt binnen ~15 seconden. **Stop** stopt ook tijdens het wachten.
4. **Verwijder originelen…** verwijdert de originelen van omgezette bestanden in de geselecteerde map.
   - Standaard alleen bestanden die de duurcontrole doorstaan hebben (**Alleen gecontroleerde**).
   - Op Windows standaard **naar de prullenbak** (let op: op netwerkschijven is er geen prullenbak).
   - Je krijgt eerst een bevestiging met origineel / mkv / bespaard.
   - Omgezette bestanden die (met de huidige drempel) te weinig besparen: daar wordt de `.mkv`
     verwijderd en het origineel behouden als `*.nomkv.*`.
   - Vooraf én vlak voor elk origineel wordt gecontroleerd of de `.mkv` nog bestaat (en niet leeg is).
     Is de `.mkv` verdwenen, dan blijft het origineel staan en komt het terug op "te doen".
5. **Verwijder omgezette (.mkv)…** doet het omgekeerde: verwijdert de `.mkv`-bestanden in de geselecteerde
   map en houdt de originelen, die terug op "te doen" komen (bv. om opnieuw om te zetten met een andere preset).
   Een `.mkv` waarvan het origineel ontbreekt, wordt nooit verwijderd.
6. **Codecs .mkv** (test): leest van elke `.mkv` in de geselecteerde map de videocodec rechtstreeks uit
   de Matroska-headers (geen ffmpeg/HandBrake nodig, enkele KB per bestand). De log toont een overzicht
   per codec en de bestanden die nog geen H.265/AV1 zijn (grootste eerst, met resolutie en bitrate);
   alles staat ook in een CSV in `%LOCALAPPDATA%\HandBrakeTreemap\mkv-codecs-*.csv`.
   "Origineel staat ernaast" betekent dat je beter het origineel opnieuw omzet.
7. Onderaan zie je hoeveel GB je deze sessie bespaard hebt, en het totaal voor de hele scan.

**Lange paden (260+ tekens):** HandBrakeCLI, ffmpeg, Verkenner en de prullenbak kunnen daar niet mee overweg.
De app geeft die tools dan een tijdelijke korte naam: een *hard link* in `<schijf>:\.hbtreemap\` (geen kopie, geen
extra ruimte) en verplaatst het resultaat daarna naar de lange naam. Achtergebleven korte namen worden bij de
volgende scan opgeruimd. Naar de prullenbak gaat zo'n bestand onder een korte naam (staat in de log).

De status komt volledig van de schijf: `film.mp4` met een `film.mkv` ernaast = omgezet.
Je kunt de app dus gerust sluiten en later opnieuw scannen om verder te gaan of op te ruimen.
Hebben twee video's dezelfde naam (`film.avi` + `film.mp4`), dan wordt het doel `film.avi.mkv`
en `film.mp4.mkv` om botsingen te vermijden.

## Vereisten

1. **.NET 8 SDK** (Visual Studio 2022 17.8 of nieuwer bevat die)
2. **HandBrakeCLI** (de command-line versie, apart van de GUI):
   - Windows: `winget install HandBrake.HandBrake.CLI` of https://handbrake.fr/downloads2.php
   - Debian/Ubuntu: `sudo apt install handbrake-cli` · macOS: `brew install handbrake`

De tool zoekt `HandBrakeCLI` op `PATH` en de gebruikelijke plaatsen; anders vul je het pad bovenaan in.

**Tools bijwerken** (knop naast HandBrakeCLI, alleen Windows x64): downloadt de laatste HandBrakeCLI
(GitHub-release van HandBrake/HandBrake) en ffmpeg (gyan.dev *essentials*, via GitHub GyanD/codexffmpeg)
naar `%LOCALAPPDATA%\HandBrakeTreemap\tools`. Die versies krijgen daarna voorrang op alle andere.
Wat al de laatste versie is, wordt overgeslagen (versie staat in `*.version` in dezelfde map).

## Log en instellingen

- Onderaan staat een **log** met alles wat de tool doet (HandBrakeCLI-aanroepen, fouten, verwijderde
  bestanden, …). Alles wordt ook bewaard in `%LOCALAPPDATA%\HandBrakeTreemap\log.txt`.
- Instellingen (pad naar HandBrakeCLI, gekozen preset, preset-bestand, laatste map, drempel, vinkjes)
  worden bewaard in het register onder `HKEY_CURRENT_USER\Software\HandBrakeTreemap`.
- Eigen presets worden gezocht in `%APPDATA%\HandBrake\presets.json` van de huidige gebruiker én van
  de andere Windows-gebruikers op de pc (o.a. `C:\Users\Backup\...`). Heeft je account geen leesrechten
  op die map, dan staat dat in de log: kopieer het bestand dan, of exporteer de presets in HandBrake.

## Bouwen

Open `HandBrakeTreemap.sln` in Visual Studio 2022 en druk F5, of gebruik het PowerShell-script:

```powershell
.\build.ps1              # Release, self-contained single-file exe in .\publish (+ HandBrakeCLI.exe)
.\build.ps1 -Run         # idem en meteen starten
.\build.ps1 -Dev -Run    # snelle Debug-build en starten
.\build.ps1 -Clean -Zip  # alles opnieuw + zip met datum en commit in de naam
```

Mag PowerShell geen scripts uitvoeren: `powershell -ExecutionPolicy Bypass -File .\build.ps1`.

## Projectstructuur

```
Program.cs, App.axaml(.cs)      startpunt + thema
Models/FolderNode.cs            map in de boom + recursieve sommen
Models/VideoFile.cs             origineel ↔ .mkv, status, controle, formattering
Services/FolderScanner.cs       scannen + koppelen origineel/mkv
Services/HandBrakeRunner.cs     HandBrakeCLI: omzetten, voortgang, duur uitlezen
Services/FileOps.cs             verwijderen (prullenbak), openen in Verkenner/speler
Services/PresetCatalog.cs       ingebouwde presetnamen
Services/MkvProbe.cs            videocodec uit Matroska-headers lezen (native EBML)
Services/MkvCodecReport.cs      codec-controle van bestaande .mkv's + CSV
Services/AudioNormalizer.cs     optionele audio-normalisatie met ffmpeg loudnorm
Services/LongPath.cs            korte aliassen (hard links) voor paden van 260+ tekens
ViewModels/MainViewModel.cs     alle logica en state
Views/MainWindow.axaml(.cs)     layout, knoppen, bevestigingsdialoog
```
