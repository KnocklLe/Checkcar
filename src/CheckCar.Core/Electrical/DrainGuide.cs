namespace CheckCar.Core.Electrical;

/// <summary>Point à vérifier (l'identifiant sert à retenir ce qui a été coché).</summary>
public sealed record GuideItem(string Id, string Text, string? Help = null);

/// <summary>Étape du parcours de recherche de consommation à l'arrêt.</summary>
public sealed record GuideStep(int Number, string Title, string Intro, IReadOnlyList<GuideItem> Items, IReadOnlyList<string> Notes);

/// <summary>
/// Parcours guidé de recherche de consommation parasite. L'adaptateur OBD ne mesure qu'une tension :
/// le courant se mesure au multimètre ou à la pince ampèremétrique, et l'utilisateur saisit la valeur.
/// </summary>
public static class DrainGuide
{
    /// <summary>Équipements ajoutés proposés dans le carnet (l'utilisateur peut en ajouter d'autres).</summary>
    public static IReadOnlyList<string> CommonAccessories { get; } =
    [
        "Adaptateur OBD laissé branché",
        "Dashcam",
        "Alarme ou antidémarrage ajouté",
        "Traceur GPS",
        "Autoradio ou écran non d'origine",
        "Amplificateur ou caisson de basses",
        "Prise USB ou chargeur ajouté",
        "Éclairage ajouté (LED, rampe)",
        "Attelage avec faisceau électrique",
    ];

    public static IReadOnlyList<GuideStep> Steps { get; } =
    [
        new(1, "Ce qui est resté branché",
            "Le plus simple d'abord : un appareil oublié suffit à vider une batterie en quelques jours. Cochez ce que vous avez vérifié.",
            [
                new("obd", "Adaptateur OBD retiré de la prise",
                    "Un adaptateur laissé branché consomme en permanence et peut empêcher certains calculateurs de s'endormir."),
                new("sockets", "Rien sur les prises 12 V ou USB (chargeur, GPS, glacière…)",
                    "Sur certaines voitures, ces prises restent alimentées contact coupé."),
                new("dashcam", "Dashcam débranchée pendant le test (surtout en mode parking)"),
                new("lights", "Aucun éclairage resté allumé : plafonniers, coffre, boîte à gants, miroirs de pare-soleil",
                    "Regardez de nuit à travers les vitres. Appuyez sur le contacteur du coffre ou de la boîte à gants pour vérifier que la lampe s'éteint."),
                new("doors", "Portes, coffre et capot bien fermés, voiture verrouillée",
                    "Une porte mal fermée, ou son contacteur défaillant, peut garder la voiture éveillée."),
            ],
            []),

        new(2, "Les équipements ajoutés",
            "Un équipement posé après la sortie d'usine est un suspect classique, surtout si le problème est apparu après son installation. " +
            "Cochez ceux qui sont sur la voiture : ils sont pris en compte dans l'analyse.",
            [],
            ["Pour tester un équipement : débranchez-le (ou retirez son fusible), faites une nouvelle série de relevés et comparez la baisse par jour."]),

        new(3, "Les conditions d'immobilisation",
            "Certaines situations font baisser la batterie sans qu'il y ait de panne. Cochez celles qui correspondent à votre cas.",
            [
                new("cold", "Il a fait très froid ces derniers jours",
                    "Le froid réduit le courant que la batterie peut fournir au démarrage."),
                new("short-trips", "La voiture fait surtout de petits trajets (moins de 20 minutes)",
                    "Elle ne se recharge jamais complètement : indiquez vos trajets habituels dans le carnet."),
                new("keys", "Une clé « mains libres » reste près de la voiture",
                    "Sur les voitures à ouverture sans clé, une clé à proximité peut réveiller régulièrement la voiture."),
                new("long-park", "La voiture reste parfois garée plus d'une semaine",
                    "Même sans panne, une voiture moderne finit par vider sa batterie au bout de quelques semaines : un mainteneur de charge aide."),
            ],
            []),

        new(4, "Les codes défaut de sous-tension",
            "Quand la batterie descend très bas, les calculateurs enregistrent souvent un code « tension d'alimentation trop faible ». " +
            "Les retrouver confirme des décharges profondes.",
            [
                new("scan", "Scan de tous les calculateurs fait (page « Tous les calculateurs »)",
                    "Il faut l'adaptateur. Cherchez les codes qui parlent d'alimentation, de tension trop faible ou de « borne 30 »."),
            ],
            ["Exemple de code générique : P0562 (tension du système trop faible). Les calculateurs de confort ont leurs propres codes, au libellé proche."]),

        new(5, "Mesurer le courant voiture fermée",
            "C'est la seule façon fiable de savoir s'il y a une fuite : on mesure le courant qui sort de la batterie quand tout est éteint. " +
            "L'adaptateur OBD ne sait pas le faire : il faut un multimètre (calibre 10 A) ou une pince ampèremétrique continue (DC).",
            [
                new("measured", "Courant mesuré et noté dans CheckCar (ci-dessous)"),
            ],
            []),

        new(6, "Quand passer la main à un professionnel",
            "Certaines recherches demandent des outils de garage. Faites appel à un professionnel si :",
            [],
            [
                "le courant voiture endormie dépasse 100 mA et vous ne trouvez pas le circuit ;",
                "la batterie a plus de 5 ans, ou ne tient pas sa charge après une recharge complète : faites-la tester (souvent gratuit en centre auto) ;",
                "la charge moteur tournant sort des repères (moins de 13,4 V ou plus de 14,9 V environ au ralenti) ;",
                "vous sentez une odeur de brûlé, un câble chauffe ou un fusible grille : arrêtez les mesures ;",
                "un électricien automobile sait trouver quel calculateur reste éveillé (diagnostic constructeur, mesure aux fusibles).",
            ]),
    ];

    /// <summary>Mesure du courant au multimètre, pas à pas (étape 5).</summary>
    public static IReadOnlyList<string> MultimeterProcedure { get; } =
    [
        "Sécurité : retirez bagues et montre, ne touchez jamais les deux bornes en même temps avec un outil. Notez le code de l'autoradio s'il en demande un.",
        "Préparez la voiture comme pour la nuit : tout éteint, clé loin de la voiture. Ouvrez le capot et la porte conducteur, puis bloquez leurs serrures en position « fermé » avec un tournevis : la voiture se croit fermée et peut s'endormir.",
        "Réglez le multimètre sur 10 A continu (A⎓) : cordon rouge dans la prise « 10A », cordon noir dans « COM ».",
        "Desserrez la cosse de la borne négative (−). Posez une pointe sur la borne, l'autre sur la cosse, puis retirez la cosse en gardant les pointes bien en contact : le circuit n'est jamais coupé.",
        "Pendant la mesure, ne démarrez pas et n'allumez rien de puissant (phares, vitres, essuie-glace) : le fusible 10 A du multimètre grillerait.",
        "Verrouillez la voiture et attendez qu'elle s'endorme : souvent 30 minutes à une heure, parfois plus. Le courant baisse par paliers.",
        "Notez la valeur stable. Restez sur le calibre 10 A : changer de calibre coupe le circuit et réveille la voiture. Une lecture de 0,03 A = 30 mA.",
        "Repère général : une voiture endormie consomme en général quelques dizaines de mA (souvent moins de 50 mA). Au-delà de 100 mA, une fuite est probable. La valeur exacte dépend du modèle.",
        "Pour trouver le circuit : retirez les fusibles un par un et regardez quand le courant chute. Remettez chaque fusible avant de passer au suivant. Ouvrir la boîte à fusibles peut réveiller la voiture : attendez qu'elle se rendorme.",
        "Pour finir : remettez la cosse sur la borne avant de retirer les pointes, puis resserrez-la.",
    ];

    /// <summary>Variante à la pince ampèremétrique (sans débrancher la batterie).</summary>
    public const string ClampNote =
        "Avec une pince ampèremétrique continue (DC) : faites le zéro, refermez-la autour du câble négatif, sans rien débrancher. " +
        "Les pinces d'entrée de gamme sont peu précises en dessous de 100 mA.";
}
