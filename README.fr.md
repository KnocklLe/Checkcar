# CheckCar — Diagnostic OBD-II pour Windows

[English](README.md) · **Français**

Application Windows (C# / .NET 10 / WPF) qui se connecte à un adaptateur **ELM327** branché sur la prise OBD d'une voiture. L'interface est en français.

## Captures d'écran

Prises avec le simulateur intégré (données de démonstration, sans voiture).

![Accueil : jauge de batterie, voyant moteur, dernier check-up et les quatre actions principales](docs/screenshots/home.png)

| Données en direct | Codes défaut |
|---|---|
| ![Données en direct : jauges rondes du régime, de la vitesse, du liquide de refroidissement et de la tension, graphique et tuiles de mesures](docs/screenshots/live-data.png) | ![Codes défaut : bandeau du voyant moteur, chaque code avec son état et une fiche « Que faire ? »](docs/screenshots/fault-codes.png) |
| **Bilan d'un check-up** | **Test batterie et charge** |
| ![Bilan d'un check-up dans l'Historique : verdict et tous les points relevés, classés par urgence](docs/screenshots/checkup-report.png) | ![Test guidé de la batterie : jauge de tension, chute au démarrage sur le graphique et résultats](docs/screenshots/battery-test.png) |
| **Analyse d'un trajet** | |
| ![Analyse d'un trajet diesel de démonstration : turbo, filtre à particules et vanne EGR](docs/screenshots/trip-analysis.png) | |

## Télécharger

La dernière version est sur la page [Releases](https://github.com/KnocklLe/Checkcar/releases/latest) : téléchargez **CheckCarApp-win-Setup.exe** et double-cliquez dessus (Windows 10 ou 11, 64 bits ; rien d'autre à installer). Sans voiture, choisissez **Simulateur (démo sans voiture)** sur la page de connexion.

## Prise en main

- **Connexion** : la première fois, choisissez l'adaptateur (USB/Bluetooth, WiFi ou simulateur) ; **Détecter l'adaptateur** essaie tous les ports COM. Ensuite, CheckCar retient l'adaptateur qui a marché et propose **Reconnecter** en un clic (`%LOCALAPPDATA%\CheckCar\connexion.json` ; jamais de connexion automatique au lancement).
- **Accueil** : dès la connexion, l'état de la voiture en un coup d'œil (voyant moteur, batterie, dernier check-up) et quatre grandes actions : faire un check-up, lire les codes défaut, données en direct, batterie.
- **Menu** : Accueil, Check-up, Codes défaut, Batterie, Données en direct, Historique ; *Trajets*, *Tous les calculateurs* et *Tests antipollution* sont rangés dans **Outils avancés**. Les explications longues sont dans des volets repliables.

## Lancer depuis le code source

```powershell
dotnet run --project src/CheckCar.App
```

Sans voiture, choisissez **Simulateur (démo sans voiture)** puis cliquez sur **Se connecter**.

## Fabriquer l'installateur

```powershell
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
```

Le script lance les tests, publie l'application avec .NET inclus (rien à installer sur le PC de destination), puis fabrique avec [Velopack](https://velopack.io) (licence MIT) :

| Fichier (`artifacts\installer`) | Usage |
|---|---|
| `CheckCarApp-win-Setup.exe` | L'installateur à donner aux utilisateurs |
| `CheckCarApp-win-Portable.zip` | Version sans installation (dézipper puis lancer `CheckCar.exe`) |
| `*.nupkg`, `releases.win.json` | Pour les mises à jour automatiques (voir plus bas) |

La version vient de `Directory.Build.props`. Relancer le script avec le même numéro remplace seulement cette version (les autres sont gardées).

**Installation** : double-clic sur `Setup.exe`, sans droits administrateur. CheckCar s'installe pour l'utilisateur dans `%LOCALAPPDATA%\CheckCarApp`, avec un raccourci sur le Bureau et dans le menu Démarrer. On le désinstalle depuis *Paramètres → Applications installées*. L'historique des check-ups (`%LOCALAPPDATA%\CheckCar\Historique`) est conservé.

**Avertissement de Windows** : l'installateur n'est pas signé. Si on le télécharge depuis Internet, Windows affiche « Windows a protégé votre ordinateur » : cliquer sur *Informations complémentaires* puis *Exécuter quand même*. Pour supprimer ce message, il faut un certificat de signature de code (payant) et l'option `--signParams` de `vpk pack`.

L'icône (`src/CheckCar.App/Assets/CheckCar.ico`) se régénère avec `installer\make-icon.ps1`.

## Mises à jour automatiques

À partir de la version qui suit la 0.8.0, l'adresse des mises à jour est intégrée : ce sont les **releases du dépôt GitHub** [KnocklLe/Checkcar](https://github.com/KnocklLe/Checkcar/releases) (propriété `CheckCarUpdateSource` de `Directory.Build.props`). Au démarrage, une version installée y cherche une version plus récente ; s'il y en a une, un bandeau propose de l'installer (téléchargement, souvent partiel, puis redémarrage). CheckCar n'envoie aucune donnée : il demande seulement la liste des versions. La vérification au démarrage peut être coupée, et l'adresse remplacée, dans l'application (lien **Mises à jour…** en bas du menu, enregistré dans `%LOCALAPPDATA%\CheckCar\mises-a-jour.json`). Ne fonctionne qu'avec la version installée (pas en développement ni en portable), et seulement si le dépôt reste **public**.

Publier une nouvelle version :

1. augmenter `<Version>` dans `Directory.Build.props`, puis fabriquer l'installateur : `powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1` ;
2. l'envoyer en release GitHub (avec l'outil `gh` connecté au compte du dépôt) :
   `dotnet vpk upload github --repoUrl https://github.com/KnocklLe/Checkcar --token (gh auth token) --outputDir artifacts\installer --publish --releaseName "CheckCar 0.9.0" --tag v0.9.0`

Gardez les anciennes versions dans `artifacts\installer` : Velopack s'en sert pour fabriquer des mises à jour partielles plus légères. Pour publier ailleurs (site web ou dossier partagé : copier tout le dossier `artifacts\installer` à cette adresse), changer `CheckCarUpdateSource` ou utiliser `build-installer.ps1 -UpdateSource <adresse>`.

## Contrôle avant achat d'occasion

Sur la page **Check-up et rapport**, le type « Contrôle avant achat d'occasion » ajoute au check-up (et au PDF) :

- le **numéro de châssis enregistré dans chaque calculateur** (UDS `22 F190`, KWP `1A 90`), comparé à celui de la voiture : un calculateur venant d'une autre voiture est signalé (tableau de bord ou moteur = alerte forte, car le kilométrage peut ne pas être le bon) ;
- le **kilométrage enregistré par le calculateur moteur** (PID `A6`, surtout depuis 2019) comparé à celui du compteur saisi (écart toléré : 1 000 km ou 3 %) ;
- les **codes effacés juste avant la vente** (moins de 100 km ou de quelques démarrages), les autotests pas encore faits, un code permanent sans code confirmé (« effacé mais pas réparé »), le roulage voyant allumé ;
- un verdict (Rien de suspect / Points à vérifier / Méfiance) et la liste de ce qu'il faut vérifier soi-même (carte grise, HistoVec, factures, contrôle technique, essai).

## Fiches d'aide par code défaut

Sous chaque code (pages *Codes défaut*, *Tous les calculateurs*, bilan du check-up), « 💡 Que faire ? » donne les causes probables (de la plus fréquente à la plus rare), les vérifications faisables soi-même, si l'on peut rouler, et un ordre de prix indicatif. 37 fiches couvrent les familles de codes les plus courantes (`src/CheckCar.Core/Dtc/dtc-aide-fr.txt`, modifiable) ; les autres codes reçoivent une démarche générale. Le PDF reprend les fiches des codes relevés.

## Trajets

Sur **Données en direct**, « Enregistrer un trajet » garde toutes les mesures cochées (jusqu'à 4 heures) ; les autres pages sont verrouillées pendant l'enregistrement, et le trajet est sauvegardé à l'arrêt, à la déconnexion ou à la fermeture (`%LOCALAPPDATA%\CheckCar\Trajets`). La page **Trajets** (accessible sans voiture) affiche le résumé (durée, distance calculée à partir de la vitesse, vitesses, régime, température, tension, alertes) et permet de **relire** le trajet : lecture ×1 à ×60, curseur, valeurs à l'instant choisi, courbe glissante et vue d'ensemble, export CSV.

## Diagnostic plus poussé

Cinq outils qui lisent les données ensemble plutôt qu'une valeur à la fois. Les seuils sont des ordres de grandeur prudents (ils varient d'un moteur à l'autre) : chaque résultat est une piste à confirmer, pas un verdict, et dit sur quoi il s'appuie.

- **Analyse de trajet** (page *Trajets*) : chaque trajet enregistré est analysé automatiquement — montée en température et thermostat bloqué ouvert, surchauffe, charge en roulant (alternateurs pilotés reconnus, chute du démarreur ignorée), corrections de richesse au ralenti et en charge (prise d'air, pauvre seulement en charge, débitmètre figé), catalyseur (sonde aval qui recopie la sonde amont, il faut au moins 3 relevés par seconde), turbo (pression en charge, réelle par rapport à la consigne), filtre à particules (pression différentielle au ralenti chaud, à 2 500–3 000 tr/min à l'arrêt et en charge, régénération), vanne EGR (réelle par rapport à la consigne) et stabilité du ralenti. Ce qui n'a pas pu être contrôlé est listé avec la raison (mesure absente, trajet trop court…). Sur *Données en direct*, « Pour l'analyse » coche les mesures utiles que la voiture donne, et « Test catalyseur » n'en coche que 5 pour lire les sondes lambda assez vite. « Trajets de démo » ajoute 7 trajets fabriqués (essence en bonne santé, thermostat, prise d'air, alternateur faible, catalyseur usé, diesel en bonne santé avec régénération, filtre colmaté avec turbo faible et EGR encrassée) pour essayer sans voiture.
- **Diagnostic croisé** (bilan du check-up et PDF) : les codes de tous les calculateurs, la tension de la batterie et les données figées lus ensemble pour trouver une cause commune et l'ordre de réparation — alimentation d'abord (codes réseau avec tension basse), alimentation 5 V commune des capteurs, perte de communication qui désigne le calculateur muet, mélange pauvre des deux côtés, sonde lambda avant le catalyseur, raté et injecteur / bobine / bougie de préchauffage du même cylindre, ratés avant le catalyseur, défaut moteur avant le filtre à particules, capteur de pression du filtre d'abord, capteur de roue ABS en cascade, uniquement des défauts anciens, et les conditions au moment de chaque défaut (moteur froid, forte charge, tension basse).
- **Module diesel** : trois mesures diesel standard (PID SAE J1979 `70` écart de suralimentation réelle − demandée, `7A` pression différentielle du FAP, `7C` température du FAP), le filtre jugé au ralenti moteur chaud dans le check-up, et des règles diesel dans l'analyse de trajet. Beaucoup de diesels (dont le groupe VW) ne donnent pas ces valeurs en OBD standard : CheckCar le dit alors clairement (« non lisible par l'OBD standard », avec les outils de marque qui le permettent) au lieu de deviner.
- **Suivi après réparation** (page *Historique* et nouveaux check-ups) : un check-up est comparé au précédent du même véhicule (n° de châssis, ou plaque à défaut) quand celui-ci avait des défauts : codes disparus, toujours là ou nouveaux, codes permanents en attente de revalidation, voyant, autotests, distance depuis l'effacement. Verdict : réparation validée / en cours de validation / défaut toujours présent. « Comparer avec » choisit n'importe quel autre check-up de la même voiture.
- **Référence « bon état »** : « Utiliser comme référence (bon état) » marque un check-up fait quand la voiture allait bien ; les check-ups suivants y sont comparés — corrections de richesse au ralenti chaud, débit d'air, pression d'admission (essence), charge, stabilité du ralenti, pression du filtre à particules, batterie au repos, et la marge de chaque résultat détaillé (mode 06) par rapport à sa limite. Les mesures ne sont comparées que moteur chaud au ralenti dans les deux check-ups. Les références sont rangées dans `%LOCALAPPDATA%\CheckCar\references.json`.

Le simulateur a une option « Simuler un diesel » (filtre chargé, turbo un peu faible, codes EGR et FAP) pour essayer le module diesel.

## Test batterie et charge

La page **Batterie et charge** est un test guidé, comme au garage, à partir de la tension mesurée par l'adaptateur (`AT RV`, broche 16 de la prise OBD, reliée en direct à la batterie, même contact coupé) :

1. **Batterie au repos** (moteur arrêté) : état de charge (12,6 V ≈ 100 %, 12,4 V ≈ 75 %, 12,2 V ≈ 50 %, sous 12,0 V = déchargée) ;
2. **Démarrage** : tension la plus basse pendant que le démarreur tourne (10,0 V ou plus = correct, 9,6 à 10,0 V = batterie fatiguée, sous 9,6 V = batterie faible, mauvais contacts ou démarreur qui force) et durée du démarrage ;
3. **Alternateur au ralenti** : 13,4 à 14,9 V = charge correcte, sous 12,8 V = ne charge pas, au-dessus de 15,2 V = surcharge ;
4. **Alternateur avec les consommateurs** (phares, ventilation, dégivrage) : la charge doit rester au-dessus de 13,2 V. Une tension faible au ralenti qui remonte avec les consommateurs est reconnue comme un alternateur piloté.

Chaque étape peut être passée ; une courbe montre la tension pendant tout le test, et le bilan peut être copié ou enregistré dans le carnet batterie. Limites : ce sont des mesures de tension, pas un vrai test de batterie (ni courant de démarrage, ni résistance interne), ni une mesure de consommation à l'arrêt. Avec le simulateur, la voiture virtuelle coupe son moteur, démarre et allume ses consommateurs toute seule.

## Carnet batterie et recherche de fuite

Pour une batterie qui se vide quand la voiture ne roule pas. Fonctionne aussi **sans adaptateur**, avec un simple multimètre :

- **Carnet batterie** (un par véhicule, choisi automatiquement grâce au VIN une fois connecté) : relevés de tension au repos tapés depuis un multimètre (au centième de volt) ou mesurés par l'adaptateur, avec l'heure du dernier trajet, « sort du chargeur », température extérieure et remarque ; contrôles de charge (ralenti / avec consommateurs, tapés ou enregistrés depuis le test guidé) ; type, année et capacité de la batterie si on les connaît. Un graphique montre chaque immobilisation sur un axe de dates, avec les repères 100 / 75 / 50 / 25 %. L'adaptateur peut être calibré avec le multimètre.
- **Analyse** : un moteur déterministe (`BatteryDrainAnalyzer`, sans interface) calcule la baisse de tension par jour de chaque immobilisation (moindres carrés ; les relevés pris moins de 6 h après un trajet ou 12 h après un chargeur sont écartés ; l'incertitude de mesure est prise en compte) et propose des hypothèses classées — décharge anormale à l'arrêt, batterie vieillissante, batterie insuffisamment chargée, charge défaillante, équipement ajouté, ou données insuffisantes — chacune avec ce qui a été mesuré, les causes possibles, un niveau de confiance et les vérifications à faire. Il ne transforme jamais une tension en ampères ni en capacité précise, et ne présente jamais une hypothèse comme certaine.
- **Recherche de fuite** : un parcours guidé, de ce qui ne demande aucun outil (ce qui est resté branché, équipements ajoutés, conditions d'immobilisation, codes défaut de sous-tension) jusqu'à la mesure du courant voiture fermée au multimètre en série (méthode pas à pas, mesures enregistrées dans le carnet) et quand passer la main à un professionnel.
- **Démo** : avec le simulateur, six scénarios (batterie saine, vieillissante, insuffisamment chargée, alternateur défaillant, décharge progressive, consommation parasite suspectée) simulent une semaine d'immobilisation lue par l'adaptateur virtuel ; ils vont dans un carnet de démo séparé.

Les données restent sur le PC (`%LOCALAPPDATA%\CheckCar\Batterie`, un fichier JSON par véhicule ; un carnet supprimé part dans la Corbeille).

## Tous les calculateurs (ABS, airbags…)

La page **Tous les calculateurs** (et l'étape du check-up du même nom) lit les codes défaut des calculateurs autres que le moteur, comme une valise de garage :

1. **Recherche** : CheckCar envoie « présence testeur » (UDS `3E 00`) aux adresses habituelles de la marque (Renault/Dacia/Nissan, groupe VW, Ford, Toyota, Hyundai/Kia ; celles de toutes ces marques si elle est inconnue) et note qui répond. La *recherche approfondie* essaie toutes les adresses (`700`–`7F7` en CAN 11 bits, `00`–`FF` en 29 bits), environ 1 minute.
2. **Lecture** : codes défaut en UDS (`19 02`) ou, à défaut, en KWP2000 (`18 02`), avec le type de panne (« circuit ouvert »…) et l'état (présent, mémorisé, en attente) ; identification UDS (nom système, référence, version du logiciel).
3. **Effacement** d'un seul calculateur à la fois (`14 FF FF FF` / `14 FF 00`), après confirmation (avertissement renforcé pour les airbags). Le moteur et la boîte s'effacent depuis la page *Codes défaut*.

L'adaptateur est remis en mode OBD normal à la fin, même en cas d'annulation ; les autres pages sont bloquées pendant la recherche.

Limites : véhicules **CAN** uniquement (la plupart depuis 2008) ; le nom d'un calculateur déduit de son adresse est marqué « probable » ; certains constructeurs (PSA, BMW, Mercedes récents) utilisent des adresses ou une passerelle sécurisée que ce scan générique ne voit pas toujours ; lecture et effacement seulement (pas de codage ni de réglages).

## Lancer les tests

```powershell
dotnet test CheckCar.slnx
```

## Organisation

| Projet | Rôle |
|---|---|
| `src/CheckCar.Core` | Protocole ELM327, décodage des réponses (CAN 11/29 bits, ISO 9141, KWP, J1850), VIN, codes défaut, scan des calculateurs (UDS). Sans interface, entièrement testable. |
| `src/CheckCar.Transport` | Liaisons : port COM (USB / Bluetooth classique), WiFi (TCP), simulateur de voiture. |
| `src/CheckCar.App` | Interface WPF (thème sombre « tableau de bord »). |
| `src/CheckCar.Reports` | Rapport PDF du check-up (QuestPDF, licence Community). |
| `tests/CheckCar.Tests` | Tests unitaires (trames réelles, connexion complète au simulateur). |
| `installer` | Fabrication de l'installateur et de l'icône. |

## Avancement

- [x] **Phase 0** : solution, simulateur, tests
- [x] **Phase 1** : connexion (COM / WiFi / démo), détection du protocole, VIN, voyant moteur, batterie, calculateurs, journal
- [x] **Phase 2** : codes défaut confirmés / en attente / permanents, effacement avec confirmation, 437 descriptions en français (moteur, châssis, carrosserie, réseau) (`src/CheckCar.Core/Dtc/dtc-fr.tsv`, modifiable)
- [x] **Phase 3** : données en direct — 49 mesures connues (`src/CheckCar.Core/Live/PidRegistry.cs`), requêtes groupées en CAN (6 mesures par requête, repli automatique), tuiles avec mini-courbe, grand graphique avec info-bulle et vue tableau, pause, export CSV (Excel, format français)
- [x] **Phase 4** : tests antipollution — autotests depuis l'effacement et pendant le trajet (essence et diesel), compteurs depuis l'effacement, données figées (mode 02), résultats détaillés avec limites (mode 06, CAN), bilan copiable (`src/CheckCar.Core/Emissions`)
- [x] **Phase 5** : check-up en un clic, rapport PDF, historique
- [x] **Phase 6** : installateur Windows en un clic (Velopack), icône, version affichée dans l'application
- [x] **Phase 7** : scan de tous les calculateurs (UDS / KWP2000 sur CAN) — ABS, airbags, habitacle, tableau de bord, direction… : codes défaut avec type de panne, référence et logiciel, effacement calculateur par calculateur, ajouté au check-up et au PDF (`src/CheckCar.Core/Uds`)
- [x] **Phase 8** : vérification de l'adaptateur à la connexion (copie, commandes refusées, réactivité), contrôle avant achat d'occasion, fiches d'aide par code défaut, enregistrement et relecture de trajets, mises à jour automatiques (releases GitHub)
- [x] **Phase 9** : test guidé batterie, démarrage et alternateur (`src/CheckCar.Core/Electrical`)
- [x] **Phase 10** : carnet batterie (multimètre ou adaptateur), analyse de la décharge à l'arrêt avec hypothèses classées, recherche de fuite guidée, six scénarios dans le simulateur
- [x] **Phase 11** : analyse automatique des trajets (avec trajets de démo), diagnostic croisé des codes défaut, module diesel (FAP, turbo, EGR), suivi après réparation et référence « bon état » (`src/CheckCar.Core/Live/TripAnalyzer.cs`, `src/CheckCar.Core/Checkup`)
- [x] **Phase 12** : interface simplifiée : page d'accueil, menu court avec outils avancés, reconnexion en un clic, pages allégées (volets repliables), textes lisibles en thème sombre
- [x] **Phase 13** : look « tableau de bord » : thème toujours sombre avec éclairage cyan, vraies icônes à la place des emoji, jauges rondes (batterie, données en direct, test batterie) et voyants lumineux (`src/CheckCar.App/Themes/Dashboard.xaml`, `src/CheckCar.App/Controls/Gauge.cs`, `WarningLight.cs`)
