# CheckCar — OBD-II diagnostics for Windows

**English** · [Français](README.fr.md)

Windows application (C# / .NET 10 / WPF) that connects to an **ELM327** adapter plugged into a car's OBD port. The user interface is in French.

## Screenshots

Taken with the built-in simulator (demo data, no car needed).

![Home page: battery gauge, check-engine light, last check-up and the four main actions](docs/screenshots/home.png)

| Live data | Fault codes |
|---|---|
| ![Live data: round gauges for engine speed, speed, coolant and voltage, chart and measurement tiles](docs/screenshots/live-data.png) | ![Fault codes: check-engine banner, each code with its status and a "what to do" card](docs/screenshots/fault-codes.png) |
| **Check-up report** | **Battery and charging test** |
| ![Check-up report in History: verdict and every finding, ranked by urgency](docs/screenshots/checkup-report.png) | ![Guided battery test: voltage gauge, cranking dip on the chart and results](docs/screenshots/battery-test.png) |
| **Trip analysis** | |
| ![Trip analysis of a diesel demo trip: turbo, particulate filter and EGR findings](docs/screenshots/trip-analysis.png) | |

## Download

The latest version is on the [Releases](https://github.com/KnocklLe/Checkcar/releases/latest) page: download **CheckCarApp-win-Setup.exe** and double-click it (Windows 10 or 11, 64-bit; nothing else to install). No car at hand? Pick **Simulateur (démo sans voiture)** (simulator, demo without a car) on the connection page.

## Getting started

- **Connection**: the first time, pick the adapter (USB/Bluetooth, WiFi or simulator); **Détecter l'adaptateur** tries every COM port. After that, CheckCar remembers the adapter that worked and offers **Reconnecter** in one click (`%LOCALAPPDATA%\CheckCar\connexion.json`; it never connects by itself at startup).
- **Home**: right after connecting, the car's state at a glance (check-engine light, battery, last check-up) and four big actions: run a check-up, read trouble codes, live data, battery.
- **Menu**: Accueil, Check-up, Codes défaut, Batterie, Données en direct, Historique; *Trajets*, *Tous les calculateurs* and *Tests antipollution* sit under **Outils avancés**. Long explanations are in folding panels.

## Run from source

```powershell
dotnet run --project src/CheckCar.App
```

Without a car, choose **Simulateur (démo sans voiture)**, then click **Se connecter** (connect).

## Build the installer

```powershell
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
```

The script runs the tests, publishes the app with .NET included (nothing to install on the target PC), then builds with [Velopack](https://velopack.io) (MIT license):

| File (`artifacts\installer`) | Purpose |
|---|---|
| `CheckCarApp-win-Setup.exe` | The installer to give to users |
| `CheckCarApp-win-Portable.zip` | No-install version (unzip, then run `CheckCar.exe`) |
| `*.nupkg`, `releases.win.json` | For automatic updates (see below) |

The version number comes from `Directory.Build.props`. Running the script again with the same number replaces that version only (other versions are kept).

**Installation**: double-click `Setup.exe`, no administrator rights needed. CheckCar installs for the current user in `%LOCALAPPDATA%\CheckCarApp`, with a Desktop and a Start menu shortcut. Uninstall it from *Settings → Installed apps*. The check-up history (`%LOCALAPPDATA%\CheckCar\Historique`) is kept.

**Windows warning**: the installer is not code-signed. When it is downloaded from the Internet, Windows shows "Windows protected your PC": click *More info*, then *Run anyway*. Removing this message requires a (paid) code-signing certificate and the `--signParams` option of `vpk pack`.

The icon (`src/CheckCar.App/Assets/CheckCar.ico`) is regenerated with `installer\make-icon.ps1`.

## Automatic updates

Starting with the version after 0.8.0, the update address is built in: the **releases of the GitHub repository** [KnocklLe/Checkcar](https://github.com/KnocklLe/Checkcar/releases) (`CheckCarUpdateSource` property in `Directory.Build.props`). On startup, an installed copy looks there for a newer version; if there is one, a banner offers to install it (download, often partial, then restart). CheckCar sends no data: it only asks for the list of versions. The startup check can be turned off, and the address replaced, in the app (**Mises à jour…** link at the bottom of the menu, saved in `%LOCALAPPDATA%\CheckCar\mises-a-jour.json`). Works only with the installed version (not in development, not the portable version), and only while the repository stays **public**.

Publishing a new version:

1. increase `<Version>` in `Directory.Build.props`, then build the installer: `powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1`;
2. upload it as a GitHub release (with the `gh` tool logged in to the repository's account):
   `dotnet vpk upload github --repoUrl https://github.com/KnocklLe/Checkcar --token (gh auth token) --outputDir artifacts\installer --publish --releaseName "CheckCar 0.9.0" --tag v0.9.0`

Keep older versions in `artifacts\installer`: Velopack uses them to build lighter partial (delta) updates. To publish elsewhere (website or shared folder: copy the whole `artifacts\installer` folder to that address), change `CheckCarUpdateSource` or use `build-installer.ps1 -UpdateSource <address>`.

## Used-car pre-purchase check

On the **Check-up et rapport** page, the "Contrôle avant achat d'occasion" check type adds to the check-up (and to the PDF):

- the **VIN stored in every ECU** (UDS `22 F190`, KWP `1A 90`), compared with the car's: an ECU taken from another car is flagged (instrument cluster or engine = strong alert, because the mileage may be wrong);
- the **mileage stored by the engine ECU** (PID `A6`, mostly on cars since 2019) compared with the odometer reading entered (tolerance: 1,000 km or 3 %);
- **codes cleared just before the sale** (less than 100 km or a few starts), monitors not yet completed, a permanent code without a confirmed code ("cleared but not fixed"), distance driven with the warning light on;
- a verdict (Rien de suspect / Points à vérifier / Méfiance: nothing suspicious / points to check / be wary) and a list of things to check yourself (registration document, HistoVec vehicle history, invoices, roadworthiness test, test drive).

## Help cards for trouble codes

Under each code (*Codes défaut* and *Tous les calculateurs* pages, check-up summary), "💡 Que faire ?" (what to do?) gives the likely causes (from most to least common), checks you can do yourself, whether the car is safe to drive, and an indicative price range. 37 cards cover the most common code families (`src/CheckCar.Core/Dtc/dtc-aide-fr.txt`, editable, in French); other codes get general guidance. The PDF includes the cards for the codes found.

## Trips

On **Données en direct** (live data), "Enregistrer un trajet" (record a trip) keeps every selected measurement (up to 4 hours); other pages are locked while recording, and the trip is saved when stopping, disconnecting or closing the app (`%LOCALAPPDATA%\CheckCar\Trajets`). The **Trajets** page (available without a car) shows a summary (duration, distance computed from speed, speeds, RPM, temperature, voltage, alerts) and **replays** the trip: playback ×1 to ×60, cursor, values at the chosen moment, sliding chart and overview, CSV export.

## Smarter diagnosis

Five tools that read the data together instead of one value at a time. The thresholds are cautious orders of magnitude (they vary from one engine to another): each result is a lead to confirm, not a verdict, and says what it is based on.

- **Trip analysis** (*Trajets* page): every recorded trip is analysed automatically — warm-up and thermostat stuck open, overheating, charging while driving (smart alternators recognised, the cranking dip ignored), fuel trims at idle and under load (air leak, lean only under load, frozen MAF), catalyst (downstream O2 sensor copying the upstream one, needs at least 3 readings per second), turbo (boost under load, actual vs. requested), diesel particulate filter (differential pressure at warm idle, at 2,500–3,000 rpm stationary and under load, regeneration), EGR valve (actual vs. requested) and idle stability. What could not be checked is listed with the reason (measurement missing, trip too short…). On *Données en direct*, "Pour l'analyse" ticks the useful measurements the car supports, and "Test catalyseur" ticks only 5 so the O2 sensors are read fast enough. "Trajets de démo" adds 7 made-up trips (healthy petrol, thermostat, air leak, weak alternator, worn catalyst, healthy diesel with a regeneration, clogged DPF with weak turbo and sticking EGR) to try it without a car.
- **Cross diagnosis** (check-up summary and PDF): trouble codes from every ECU, battery voltage and freeze frames read together to find a common cause and a repair order — power supply first (network codes with low voltage), shared 5 V sensor supply, lost communication pointing to the silent ECU, lean on both banks, sensor before catalyst, misfire and injector / coil / glow plug on the same cylinder, misfires before catalyst, engine fault before the DPF, DPF pressure sensor first, ABS wheel sensor cascade, old codes only, and the conditions when each fault was stored (cold engine, high load, low voltage).
- **Diesel module**: three standard diesel measurements (SAE J1979 PIDs `70` boost actual minus requested, `7A` DPF differential pressure, `7C` DPF temperature), the DPF judged at warm idle in the check-up, and diesel rules in the trip analysis. Many diesels (VW group included) do not expose these values over standard OBD: CheckCar then says so clearly ("not readable over standard OBD", with the dealer-level tools that can) instead of guessing.
- **Follow-up after repair** (*Historique* page and new check-ups): a check-up is compared with the previous one of the same vehicle (VIN, or plate if no VIN) when that one had faults: codes gone, still there or new, permanent codes waiting for the self-test to run again, warning light, monitors, distance since clearing. Verdict: repair validated / being validated / fault still present. "Comparer avec" picks any other check-up of the same car.
- **"Good condition" reference**: "Utiliser comme référence (bon état)" marks a check-up made when the car was fine; later check-ups are compared with it — warm-idle fuel trims, air flow, manifold pressure (petrol), load, idle stability, DPF pressure, battery at rest, and how close each detailed self-test (mode 06) is to its limit. Measurements are only compared with the engine warm at idle in both check-ups. References are stored in `%LOCALAPPDATA%\CheckCar\references.json`.

The simulator has a "Simuler un diesel" option (loaded DPF, slightly weak turbo, EGR and DPF codes) to try the diesel module.

## Battery and charging test

The **Batterie et charge** page is a guided test, like at a garage, based on the voltage measured by the adapter (`AT RV`, OBD pin 16, wired straight to the battery, even with the ignition off):

1. **Battery at rest** (engine off): state of charge (12.6 V ≈ 100 %, 12.4 V ≈ 75 %, 12.2 V ≈ 50 %, below 12.0 V = discharged);
2. **Starting**: lowest voltage while the starter turns (10.0 V or more = good, 9.6–10.0 V = tired, below 9.6 V = weak battery, poor connections or starter drawing too much) and cranking time;
3. **Alternator at idle**: 13.4–14.9 V = charging, below 12.8 V = not charging, above 15.2 V = overcharge;
4. **Alternator with loads** (headlights, blower, rear defroster): the charge must stay above 13.2 V. A low idle voltage that rises with the loads is recognised as a smart (controlled) alternator.

Each step can be skipped; a curve shows the voltage during the whole test, and the summary can be copied or saved to the battery log. Limits: these are voltage readings, not a real battery test (no cold-cranking amps or internal resistance) nor a parasitic drain measurement. In the simulator, the virtual car stops, starts and switches its loads on by itself.

## Battery log and drain search

For a battery that goes flat when the car is parked. It also works **without an adapter**, with a plain multimeter:

- **Battery log** (one per vehicle, picked automatically from the VIN when connected): resting voltage readings typed from a multimeter (0.01 V) or measured by the adapter, with the time of the last drive, a "fresh from the charger" flag, outside temperature and a note; charging checks (idle / with loads, typed or saved from the guided test); battery type, year and capacity if known. A chart shows each parking period on a date axis with the 100 / 75 / 50 / 25 % reference lines. The adapter can be calibrated against the multimeter.
- **Analysis**: a deterministic engine (`BatteryDrainAnalyzer`, no UI) computes the voltage drop per day for each parking period (least squares, readings taken less than 6 h after a drive or 12 h after a charger are left out, measurement uncertainty taken into account) and gives ranked hypotheses — abnormal drain while parked, aging battery, undercharged battery, charging fault, added accessory, or not enough data — each with what was measured, possible causes, a confidence level and the checks to do. It never turns a voltage into amperes or into a precise capacity, and never presents a hypothesis as certain.
- **Drain search**: a guided path, from what needs no tools (anything left plugged in, added accessories, parking conditions, low-voltage trouble codes) to measuring the resting current with a multimeter in series (step-by-step procedure, readings saved in the log) and when to see a professional.
- **Demo**: with the simulator, six scenarios (healthy, aging, undercharged, alternator fault, progressive drain, suspected parasitic drain) simulate a week of parking read through the virtual adapter; they go to a separate demo log.

Data stays on the PC (`%LOCALAPPDATA%\CheckCar\Batterie`, one JSON file per vehicle; a deleted log goes to the Recycle Bin).

## All ECUs (ABS, airbags…)

The **Tous les calculateurs** page (and the check-up step of the same name) reads trouble codes from ECUs other than the engine, like a garage scan tool:

1. **Discovery**: CheckCar sends "tester present" (UDS `3E 00`) to the usual addresses for the make (Renault/Dacia/Nissan, VW group, Ford, Toyota, Hyundai/Kia; all of them if the make is unknown) and notes which ones answer. The *deep scan* tries every address (`700`–`7F7` on 11-bit CAN, `00`–`FF` on 29-bit), about 1 minute.
2. **Reading**: trouble codes over UDS (`19 02`) or, failing that, KWP2000 (`18 02`), with the failure type ("open circuit"…) and status (present, stored, pending); UDS identification (system name, part number, software version).
3. **Clearing** one ECU at a time (`14 FF FF FF` / `14 FF 00`), after confirmation (stronger warning for airbags). Engine and gearbox codes are cleared from the *Codes défaut* page.

The adapter is put back in normal OBD mode at the end, even when cancelled; other pages are locked during the scan.

Limits: **CAN** vehicles only (most cars since 2008); an ECU name inferred from its address is marked "probable"; some makers (PSA, BMW, recent Mercedes) use addresses or a secure gateway that this generic scan does not always see; read and clear only (no coding or adjustments).

## Run the tests

```powershell
dotnet test CheckCar.slnx
```

## Project layout

| Project | Role |
|---|---|
| `src/CheckCar.Core` | ELM327 protocol, response decoding (11/29-bit CAN, ISO 9141, KWP, J1850), VIN, trouble codes, ECU scan (UDS). No UI, fully testable. |
| `src/CheckCar.Transport` | Links: COM port (USB / classic Bluetooth), WiFi (TCP), car simulator. |
| `src/CheckCar.App` | WPF user interface (dark car-dashboard theme). |
| `src/CheckCar.Reports` | Check-up PDF report (QuestPDF, Community license). |
| `tests/CheckCar.Tests` | Unit tests (real frames, full connection to the simulator). |
| `installer` | Installer and icon build scripts. |

## Progress

- [x] **Phase 0**: solution, simulator, tests
- [x] **Phase 1**: connection (COM / WiFi / demo), protocol detection, VIN, check-engine light, battery, ECUs, log
- [x] **Phase 2**: confirmed / pending / permanent trouble codes, clearing with confirmation, 437 French descriptions (powertrain, chassis, body, network) (`src/CheckCar.Core/Dtc/dtc-fr.tsv`, editable)
- [x] **Phase 3**: live data — 49 known measurements (`src/CheckCar.Core/Live/PidRegistry.cs`), grouped CAN requests (6 measurements per request, automatic fallback), tiles with sparklines, large chart with tooltip and table view, pause, CSV export (Excel, French format)
- [x] **Phase 4**: emissions tests — monitors since clearing and for this drive cycle (petrol and diesel), counters since clearing, freeze frame (mode 02), detailed results with limits (mode 06, CAN), copyable summary (`src/CheckCar.Core/Emissions`)
- [x] **Phase 5**: one-click check-up, PDF report, history
- [x] **Phase 6**: one-click Windows installer (Velopack), icon, version shown in the app
- [x] **Phase 7**: scan of all ECUs (UDS / KWP2000 over CAN) — ABS, airbags, body, instrument cluster, steering…: trouble codes with failure type, part number and software, per-ECU clearing, added to the check-up and the PDF (`src/CheckCar.Core/Uds`)
- [x] **Phase 8**: adapter check on connection (clone, refused commands, responsiveness), used-car pre-purchase check, help cards per trouble code, trip recording and replay, automatic updates (GitHub releases)
- [x] **Phase 9**: guided battery, starting and alternator test (`src/CheckCar.Core/Electrical`)
- [x] **Phase 10**: battery log (multimeter or adapter), parked-drain analysis with ranked hypotheses, guided drain search, six simulator scenarios
- [x] **Phase 11**: automatic trip analysis (with demo trips), cross diagnosis of trouble codes, diesel module (DPF, boost, EGR), follow-up after repair and "good condition" reference (`src/CheckCar.Core/Live/TripAnalyzer.cs`, `src/CheckCar.Core/Checkup`)
- [x] **Phase 12**: simpler interface: home page, short menu with advanced tools, one-click reconnection, lighter pages (folding panels), text readable in dark mode
- [x] **Phase 13**: car-dashboard look: always-dark theme with a cyan accent, real icons instead of emoji, round gauges (battery, live data, battery test) and warning lights (`src/CheckCar.App/Themes/Dashboard.xaml`, `src/CheckCar.App/Controls/Gauge.cs`, `WarningLight.cs`)
