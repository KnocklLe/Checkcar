using System.Globalization;
using CheckCar.Core.Checkup;
using CheckCar.Core.Dtc;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace CheckCar.Reports;

/// <summary>Rapport PDF d'un check-up (format A4, prêt à imprimer ou à envoyer à un client).</summary>
public static class CheckupPdf
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    // Couleurs d'impression (fond blanc)
    private static readonly Color Ink = Color.FromHex("#1A1A1A");
    private static readonly Color Muted = Color.FromHex("#5F6368");
    private static readonly Color Line = Color.FromHex("#DADCE0");
    private static readonly Color HeaderFill = Color.FromHex("#F1F3F4");
    private static readonly Color OkInk = Color.FromHex("#0F7B0F");
    private static readonly Color WarnInk = Color.FromHex("#9D5D00");
    private static readonly Color WarnMark = Color.FromHex("#E8A317");
    private static readonly Color DangerInk = Color.FromHex("#C42B1C");
    private static readonly Color InfoInk = Color.FromHex("#5F6B7A");
    private static readonly Color OkTint = Color.FromHex("#E6F4EA");
    private static readonly Color WarnTint = Color.FromHex("#FEF3E0");
    private static readonly Color DangerTint = Color.FromHex("#FCE8E6");

    static CheckupPdf()
    {
        // Licence communautaire : gratuite pour les particuliers et les entreprises de moins d'1 M$ de chiffre d'affaires.
        QuestPDF.Settings.License = LicenseType.Community;

        // CheckCar ne tourne que sous Windows : Segoe UI et Consolas y sont toujours installées.
        QuestPDF.Settings.UseSystemFonts = true;
    }

    public static byte[] Generate(CheckupReport report) => Create(report).GeneratePdf();

    public static void Save(CheckupReport report, string path) => Create(report).GeneratePdf(path);

    /// <summary>Pages du rapport en images PNG (aperçu, contrôle visuel).</summary>
    public static IEnumerable<byte[]> GeneratePreviewImages(CheckupReport report, int dpi = 110) =>
        Create(report).GenerateImages(new ImageGenerationSettings { ImageFormat = ImageFormat.Png, RasterDpi = dpi });

    /// <summary>Nom de fichier proposé : CheckCar_AB-123-CD_2026-12-08_17-30.pdf</summary>
    public static string SuggestedFileName(CheckupReport report)
    {
        var id = !string.IsNullOrWhiteSpace(report.Input.Plate) ? report.Input.Plate
            : !string.IsNullOrWhiteSpace(report.Vehicle.Vin) ? report.Vehicle.Vin
            : "vehicule";
        var safe = new string(id.Trim().ToUpperInvariant()
            .Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '-').ToArray());
        return $"CheckCar_{safe}_{report.Date:yyyy-MM-dd_HH-mm}.pdf";
    }

    // ------------------------------------------------------------------ document

    private static IDocument Create(CheckupReport r) =>
        Document.Create(doc => doc.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(1.6f, Unit.Centimetre);
                page.PageColor(Colors.White);
                page.DefaultTextStyle(x => x.FontSize(9.5f).FontFamily("Segoe UI").FontColor(Ink));

                page.Header().Element(c => Header(c, r));
                page.Content().PaddingVertical(10).Element(c => Content(c, r));
                page.Footer().Element(c => Footer(c, r));
            }))
            .WithMetadata(new DocumentMetadata
            {
                Title = $"{(r.Purchase is null ? "Check-up" : "Contrôle avant achat")} {r.VehicleTitle} – {r.Date:dd/MM/yyyy}",
                Author = "CheckCar",
                Creator = "CheckCar",
                Subject = "Rapport de check-up OBD-II",
            });

    private static void Header(IContainer c, CheckupReport r)
    {
        c.BorderBottom(1).BorderColor(Line).PaddingBottom(8).Row(row =>
        {
            row.RelativeItem().Column(col =>
            {
                col.Item().Text("CheckCar").FontSize(18).Bold();
                col.Item().Text(r.Purchase is null ? "Rapport de check-up OBD-II" : "Contrôle avant achat d'occasion")
                    .FontSize(10).FontColor(Muted);
            });
            row.AutoItem().AlignBottom().AlignRight().Column(col =>
            {
                var date = r.Date.ToString("dddd d MMMM yyyy 'à' HH'h'mm", Fr);
                col.Item().AlignRight().Text(char.ToUpper(date[0]) + date[1..]).FontSize(9.5f);
                col.Item().AlignRight().Text(Clean(r.VehicleTitle)).FontSize(9).FontColor(Muted);
            });
        });
    }

    private static void Footer(IContainer c, CheckupReport r)
    {
        c.BorderTop(0.5f).BorderColor(Line).PaddingTop(5).Row(row =>
        {
            var scope = r.AllEcus is { Available: true }
                ? "diagnostic OBD-II (moteur et antipollution) et codes défaut des autres calculateurs trouvés sur le réseau CAN."
                : "diagnostic OBD-II générique (moteur et antipollution) : ne couvre ni l'ABS, ni les airbags, ni la carrosserie.";
            row.RelativeItem().Text(
                    $"CheckCar {r.AppVersion} · {scope} Bilan indicatif, il ne remplace pas l'avis d'un professionnel.")
                .FontSize(7).FontColor(Muted);
            row.ConstantItem(60).AlignRight().Text(t =>
            {
                t.DefaultTextStyle(x => x.FontSize(7.5f).FontColor(Muted));
                t.Span("Page ");
                t.CurrentPageNumber();
                t.Span(" / ");
                t.TotalPages();
            });
        });
    }

    private static void Content(IContainer c, CheckupReport r)
    {
        c.Column(col =>
        {
            col.Spacing(14);
            col.Item().Element(x => VehicleBlock(x, r));
            col.Item().Element(x => VerdictBlock(x, r));
            if (r.Purchase is { } purchase)
                Section(col, "Contrôle avant achat", x => Purchase(x, purchase));
            Section(col, "Points relevés", x => Findings(x, r.Findings));
            var cross = CrossDiagnosis.Analyze(r);
            if (cross.Count > 0)
                Section(col, "Diagnostic croisé : ordre de réparation conseillé", x => Cross(x, cross));
            Section(col, "Codes défaut", x => Codes(x, r));
            if (r.AllEcus is not null)
                Section(col, "Autres calculateurs (ABS, airbags, habitacle…)", x => AllEcus(x, r));
            var helps = HelpCards(r);
            if (helps.Count > 0)
                Section(col, "Que faire ? Pistes pour chaque code", x => Help(x, helps));
            if (r.Readiness is not null)
                Section(col, "Autotests antipollution", x => Readiness(x, r));
            if (r.FreezeFrames.Count > 0)
                Section(col, "Données figées", x => FreezeFrames(x, r));
            if (r.Measures.Count > 0)
                Section(col, "Mesures moteur", x => Measures(x, r));
            if (r.Mode06 is not null)
                Section(col, "Résultats détaillés des autotests (mode 06)", x => Mode06(x, r));
            if (!string.IsNullOrWhiteSpace(r.Input.Notes))
                Section(col, "Remarques", x => x.Text(Clean(r.Input.Notes)));
            if (r.Vehicle.Ecus.Count > 0)
            {
                col.Item().Text($"Calculateurs ayant répondu : {Clean(string.Join(", ", r.Vehicle.Ecus))}.")
                    .FontSize(8).FontColor(Muted);
            }
        });
    }

    private static void Section(ColumnDescriptor col, string title, Action<IContainer> content)
    {
        col.Item().EnsureSpace(90).Column(s =>
        {
            s.Item().BorderBottom(1).BorderColor(Ink).PaddingBottom(3).Text(title).FontSize(12.5f).Bold();
            s.Item().PaddingTop(7).Element(content);
        });
    }

    // ------------------------------------------------------------------ blocs

    private static void VehicleBlock(IContainer c, CheckupReport r)
    {
        var v = r.Vehicle;
        var origin = string.Join(" · ", new[] { v.Country, v.ModelYear is { } y ? $"année-modèle {y}" : null }
            .Where(s => s is not null));

        c.Table(t =>
        {
            t.ColumnsDefinition(cd =>
            {
                cd.ConstantColumn(78);
                cd.RelativeColumn();
                cd.ConstantColumn(88);
                cd.RelativeColumn();
            });

            void Pair(string label, string? value)
            {
                t.Cell().PaddingVertical(2).Text(label).FontColor(Muted);
                t.Cell().PaddingVertical(2).Text(Clean(string.IsNullOrWhiteSpace(value) ? "—" : value)).Bold();
            }

            Pair("Véhicule", v.Manufacturer ?? "Non identifié");
            Pair("Immatriculation", r.Input.Plate?.Trim().ToUpperInvariant());
            Pair("N° de châssis", v.Vin);
            Pair("Kilométrage", r.Input.OdometerKm is { } km ? $"{km.ToString("N0", Fr)} km" : null);
            Pair("Origine", origin);
            Pair("Protocole", v.Protocol);
        });
    }

    private static void VerdictBlock(IContainer c, CheckupReport r)
    {
        var (ink, tint) = r.Verdict switch
        {
            CheckupVerdict.Good => (OkInk, OkTint),
            CheckupVerdict.Watch => (WarnInk, WarnTint),
            _ => (DangerInk, DangerTint),
        };

        c.Background(tint).BorderLeft(4).BorderColor(ink).PaddingVertical(10).PaddingHorizontal(14).Column(col =>
        {
            col.Item().Text(r.VerdictTitle).FontSize(18).Bold().FontColor(ink);
            col.Item().Text(r.VerdictSummary).FontSize(10);
            col.Item().PaddingTop(3).Text(Clean(r.KeyFacts)).FontSize(9).FontColor(Muted);
        });
    }

    private static void Purchase(IContainer c, ReportPurchase p)
    {
        var (ink, tint) = p.Verdict switch
        {
            PurchaseVerdict.NoConcern => (OkInk, OkTint),
            PurchaseVerdict.Check => (WarnInk, WarnTint),
            _ => (DangerInk, DangerTint),
        };

        c.Column(col =>
        {
            col.Spacing(10);
            col.Item().Background(tint).BorderLeft(4).BorderColor(ink).PaddingVertical(8).PaddingHorizontal(12).Column(v =>
            {
                v.Item().Text(p.VerdictTitle).FontSize(14).Bold().FontColor(ink);
                v.Item().Text(p.VerdictSummary).FontSize(9.5f);
            });
            col.Item().Element(x => Findings(x, p.Checks));

            if (p.EcuVins.Count > 0)
            {
                col.Item().ShowEntire().Column(v =>
                {
                    v.Item().PaddingBottom(3).Text("Numéro de châssis enregistré dans chaque calculateur").Bold();
                    v.Item().Table(t =>
                    {
                        t.ColumnsDefinition(cd =>
                        {
                            cd.RelativeColumn(3);
                            cd.RelativeColumn(3);
                            cd.RelativeColumn(2);
                        });
                        foreach (var e in p.EcuVins)
                        {
                            var stateInk = e.Matches switch { true => OkInk, false => DangerInk, null => InfoInk };
                            t.Cell().BorderBottom(0.5f).BorderColor(Line).PaddingVertical(2).Text(Clean(e.Ecu));
                            t.Cell().BorderBottom(0.5f).BorderColor(Line).PaddingVertical(2).Text(e.Vin ?? "—").FontFamily("Consolas");
                            t.Cell().BorderBottom(0.5f).BorderColor(Line).PaddingVertical(2).AlignRight()
                                .Text(e.StateText).Bold().FontSize(8.5f).FontColor(stateInk);
                        }
                    });
                });
            }

            col.Item().ShowEntire().Column(v =>
            {
                v.Item().PaddingBottom(3).Text("À vérifier vous-même").Bold();
                foreach (var line in ReportPurchase.ManualChecks)
                {
                    v.Item().Row(row =>
                    {
                        row.ConstantItem(12).Text("•");
                        row.RelativeItem().Text(Clean(line)).FontSize(9);
                    });
                }
            });
        });
    }

    /// <summary>Fiches d'aide des codes relevés (une seule fois par fiche), codes concernés en titre.</summary>
    private static List<(string Codes, DtcHelp Help)> HelpCards(CheckupReport r)
    {
        var codes = r.Codes.Select(c => (c.Code, c.Help))
            .Concat((r.AllEcus?.Others ?? []).SelectMany(e => e.Codes).Select(c => (Code: c.Code.Split('-')[0], c.Help)));
        return codes
            .Where(c => !c.Help.Generic)
            .GroupBy(c => c.Help)
            .Select(g => (string.Join(", ", g.Select(c => c.Code).Distinct()), g.Key))
            .ToList();
    }

    private static void Help(IContainer c, List<(string Codes, DtcHelp Help)> helps)
    {
        c.Column(col =>
        {
            col.Spacing(9);
            foreach (var (codes, h) in helps)
            {
                col.Item().ShowEntire().Column(card =>
                {
                    card.Item().Text(t =>
                    {
                        t.Span(codes).Bold().FontFamily("Consolas");
                        t.Span("  " + Clean(h.Title)).Bold();
                    });
                    card.Item().PaddingTop(2).Text(t =>
                    {
                        t.DefaultTextStyle(x => x.FontSize(8.5f));
                        t.Span("Causes probables : ").SemiBold();
                        t.Span(Clean(string.Join(" ; ", h.Causes.Take(3).Select((x, i) => i == 0 ? x : char.ToLower(x[0]) + x[1..]))) + ".");
                    });
                    if (h.Checks.Count > 0)
                    {
                        card.Item().Text(t =>
                        {
                            t.DefaultTextStyle(x => x.FontSize(8.5f));
                            t.Span("À vérifier : ").SemiBold();
                            t.Span(Clean(h.Checks[0]));
                        });
                    }

                    if (h.Driving is not null)
                    {
                        card.Item().Text(t =>
                        {
                            t.DefaultTextStyle(x => x.FontSize(8.5f));
                            t.Span("Conduite : ").SemiBold();
                            t.Span(Clean(h.Driving));
                        });
                    }

                    if (h.Cost is not null)
                    {
                        card.Item().Text(t =>
                        {
                            t.DefaultTextStyle(x => x.FontSize(8.5f));
                            t.Span("Ordre de prix : ").SemiBold();
                            t.Span(Clean(h.Cost));
                        });
                    }
                });
            }

            col.Item().Text(DtcHelp.CostDisclaimer).FontSize(7.5f).FontColor(Muted);
        });
    }

    private static void Findings(IContainer c, IReadOnlyList<CheckupFinding> findings)
    {
        c.Column(col =>
        {
            col.Spacing(6);
            foreach (var f in findings)
            {
                var (mark, ink) = f.Level switch
                {
                    FindingLevel.Danger => (DangerInk, DangerInk),
                    FindingLevel.Warning => (WarnMark, WarnInk),
                    FindingLevel.Info => (InfoInk, InfoInk),
                    _ => (OkInk, OkInk),
                };

                col.Item().ShowEntire().Row(row =>
                {
                    row.ConstantItem(16).PaddingTop(3.5f).AlignLeft().Width(8).Height(8).Background(mark);
                    row.RelativeItem().Column(t =>
                    {
                        t.Item().Text(Clean(f.Title)).Bold();
                        t.Item().Text(Clean(f.Detail)).FontSize(8.5f).FontColor(Muted);
                    });
                    row.ConstantItem(70).AlignRight().Text(f.LevelText).FontSize(8.5f).Bold().FontColor(ink);
                });
            }
        });
    }

    private static void Cross(IContainer c, IReadOnlyList<CrossFinding> findings)
    {
        c.Column(col =>
        {
            col.Spacing(7);
            foreach (var f in findings)
            {
                var mark = f.Level switch
                {
                    FindingLevel.Danger => DangerInk,
                    FindingLevel.Warning => WarnMark,
                    FindingLevel.Info => InfoInk,
                    _ => OkInk,
                };

                col.Item().ShowEntire().Row(row =>
                {
                    row.ConstantItem(16).PaddingTop(3.5f).AlignLeft().Width(8).Height(8).Background(mark);
                    row.RelativeItem().Column(t =>
                    {
                        t.Item().Text(text =>
                        {
                            text.Span(Clean(f.StepText) + " · ").FontSize(8.5f).FontColor(Muted);
                            text.Span(Clean(f.Title)).Bold();
                        });
                        t.Item().Text(Clean(f.CodesText)).FontSize(8.5f).FontFamily("Consolas").FontColor(Muted);
                        t.Item().Text(Clean(f.Detail)).FontSize(8.5f).FontColor(Muted);
                        t.Item().Text(text =>
                        {
                            text.Span("À contrôler d'abord : ").FontSize(8.5f).Bold();
                            text.Span(Clean(f.FirstCheck)).FontSize(8.5f);
                        });
                    });
                });
            }
        });
    }

    private static void Codes(IContainer c, CheckupReport r)
    {
        if (!r.CodesRead)
        {
            c.Text("Les codes défaut n'ont pas pu être lus.").FontColor(Muted);
            return;
        }

        if (r.Codes.Count == 0)
        {
            c.Text("Aucun code défaut confirmé, en attente ou permanent.");
            return;
        }

        c.Table(t =>
        {
            t.ColumnsDefinition(cd =>
            {
                cd.ConstantColumn(52);
                cd.RelativeColumn();
                cd.ConstantColumn(92);
                cd.ConstantColumn(58);
            });
            t.Header(h =>
            {
                h.Cell().Element(HeadCell).Text("Code");
                h.Cell().Element(HeadCell).Text("Description");
                h.Cell().Element(HeadCell).Text("Statut");
                h.Cell().Element(HeadCell).Text("Gravité");
            });

            foreach (var code in r.Codes)
            {
                t.Cell().Element(BodyCell).Text(code.Code).FontFamily("Consolas").Bold();
                t.Cell().Element(BodyCell).Column(col =>
                {
                    col.Item().Text(Clean(code.Description));
                    var detail = $"{code.Category} · {code.Ecu}" + (code.ManufacturerSpecific ? " · code constructeur" : "");
                    col.Item().Text(Clean(detail)).FontSize(7.5f).FontColor(Muted);
                });
                t.Cell().Element(BodyCell).Text(code.StatusText);
                t.Cell().Element(BodyCell).Text(code.SeverityText).FontColor(code.Severity switch
                {
                    Core.Dtc.DtcSeverity.High => DangerInk,
                    Core.Dtc.DtcSeverity.Moderate => WarnInk,
                    _ => Muted,
                });
            }
        });
    }

    private static void AllEcus(IContainer c, CheckupReport r)
    {
        var scan = r.AllEcus!;
        var others = scan.Others;
        if (!scan.Available || others.Count == 0)
        {
            c.Text(Clean(scan.Message ?? "Aucun autre calculateur n'a répondu : seuls le moteur et la boîte ont été lus."))
                .FontColor(Muted);
            return;
        }

        c.Column(col =>
        {
            col.Spacing(5);
            col.Item().Table(t =>
            {
                t.ColumnsDefinition(cd =>
                {
                    cd.ConstantColumn(64);
                    cd.RelativeColumn();
                    cd.ConstantColumn(112);
                    cd.ConstantColumn(58);
                });
                t.Header(h =>
                {
                    h.Cell().Element(HeadCell).Text("Code");
                    h.Cell().Element(HeadCell).Text("Description");
                    h.Cell().Element(HeadCell).Text("Statut");
                    h.Cell().Element(HeadCell).Text("Gravité");
                });

                foreach (var ecu in others)
                {
                    var stateInk = !ecu.CodesRead ? Muted : ecu.Codes.Count == 0 ? OkInk : WarnInk;
                    t.Cell().ColumnSpan(4).ShowEntire().BorderBottom(0.5f).BorderColor(Line)
                        .PaddingTop(7).PaddingBottom(3).PaddingHorizontal(6).Row(row =>
                        {
                            row.RelativeItem().Text(text =>
                            {
                                text.Span(Clean(ecu.Name)).Bold();
                                text.Span("   " + Clean(ecu.IdentityText)).FontSize(7.5f).FontColor(Muted);
                            });
                            row.AutoItem().PaddingLeft(8).Text(ecu.StateText).FontSize(8.5f).Bold().FontColor(stateInk);
                        });

                    if (!ecu.CodesRead && ecu.Error is not null)
                        t.Cell().ColumnSpan(4).Element(BodyCell).Text(Clean(ecu.Error)).FontSize(8.5f).FontColor(Muted);

                    foreach (var code in ecu.Codes)
                    {
                        t.Cell().Element(BodyCell).Text(code.Code).FontFamily("Consolas").Bold();
                        t.Cell().Element(BodyCell).Column(d =>
                        {
                            d.Item().Text(Clean(code.Description));
                            if (code.FaultType is not null)
                                d.Item().Text(Clean(code.FaultType)).FontSize(7.5f).FontColor(Muted);
                        });
                        t.Cell().Element(BodyCell).Text(Clean(code.Status));
                        t.Cell().Element(BodyCell).Text(code.SeverityText).FontColor(code.Severity switch
                        {
                            Core.Dtc.DtcSeverity.High => DangerInk,
                            Core.Dtc.DtcSeverity.Moderate => WarnInk,
                            _ => Muted,
                        });
                    }
                }
            });
            col.Item().Text("Le moteur et la boîte de vitesses figurent dans « Codes défaut ». Un nom « probable » est déduit " +
                            "de l'adresse habituellement utilisée par le constructeur.")
                .FontSize(7.5f).FontColor(Muted);
        });
    }

    private static void Readiness(IContainer c, CheckupReport r)
    {
        var rd = r.Readiness!;
        c.Column(col =>
        {
            col.Spacing(6);
            col.Item().Table(t =>
            {
                t.ColumnsDefinition(cd =>
                {
                    cd.RelativeColumn();
                    cd.ConstantColumn(90);
                    cd.RelativeColumn();
                    cd.ConstantColumn(90);
                });

                foreach (var m in rd.Monitors)
                {
                    t.Cell().Element(BodyCell).Text(Clean(m.Name));
                    t.Cell().Element(BodyCell).Text(m.Complete ? "Fait" : "Pas encore fait")
                        .Bold().FontColor(m.Complete ? OkInk : WarnInk);
                }

                if (rd.Monitors.Count % 2 == 1)
                {
                    t.Cell().Element(BodyCell).Text("");
                    t.Cell().Element(BodyCell).Text("");
                }
            });

            var since = new List<string>();
            if (rd.DistanceSinceClearedKm is { } km) since.Add($"{km.ToString("N0", Fr)} km");
            if (rd.WarmUpsSinceCleared is { } w) since.Add(Plural(w, "démarrage à chaud", "démarrages à chaud"));
            if (rd.MinutesSinceCleared is { } min) since.Add(min < 120 ? $"{min} min de fonctionnement" : $"{(min / 60).ToString("N0", Fr)} h de fonctionnement");
            if (since.Count > 0)
                col.Item().Text(Clean("Depuis le dernier effacement des codes : " + string.Join(" · ", since) + ".")).FontSize(8.5f).FontColor(Muted);
            if (rd.DistanceWithMilKm is > 0 and var milKm)
                col.Item().Text(Clean($"Distance parcourue voyant allumé : {milKm.ToString("N0", Fr)} km.")).FontSize(8.5f).FontColor(Muted);
        });
    }

    private static void FreezeFrames(IContainer c, CheckupReport r)
    {
        c.Column(col =>
        {
            col.Spacing(8);
            foreach (var f in r.FreezeFrames)
            {
                col.Item().Column(ff =>
                {
                    ff.Item().Text(Clean($"Enregistrées avec le code {f.Dtc} ({f.Description}) · {f.Ecu}")).Bold();
                    ff.Item().PaddingTop(4).Table(t =>
                    {
                        t.ColumnsDefinition(cd =>
                        {
                            cd.RelativeColumn();
                            cd.ConstantColumn(100);
                            cd.RelativeColumn();
                            cd.ConstantColumn(100);
                        });

                        foreach (var v in f.Values)
                        {
                            t.Cell().Element(BodyCell).Text(Clean(v.Name)).FontColor(Muted);
                            t.Cell().Element(BodyCell).AlignRight().Text(Clean(v.Text)).Bold();
                        }

                        if (f.Values.Count % 2 == 1)
                        {
                            t.Cell().Element(BodyCell).Text("");
                            t.Cell().Element(BodyCell).Text("");
                        }
                    });
                });
            }

            col.Item().Text("Valeurs enregistrées par le calculateur au moment où le défaut est apparu.")
                .FontSize(8.5f).FontColor(Muted);
        });
    }

    private static void Measures(IContainer c, CheckupReport r)
    {
        c.Column(col =>
        {
            col.Spacing(6);
            col.Item().Table(t =>
            {
                t.ColumnsDefinition(cd =>
                {
                    cd.RelativeColumn();
                    cd.ConstantColumn(80);
                    cd.ConstantColumn(120);
                    cd.ConstantColumn(110);
                });
                t.Header(h =>
                {
                    h.Cell().Element(HeadCell).Text("Mesure");
                    h.Cell().Element(HeadCell).AlignRight().Text("Moyenne");
                    h.Cell().Element(HeadCell).Text("Mini … maxi");
                    h.Cell().Element(HeadCell).Text("Appréciation");
                });

                foreach (var m in r.Measures)
                {
                    t.Cell().Element(BodyCell).Text(Clean(m.Name));
                    t.Cell().Element(BodyCell).AlignRight().Text(Clean(m.AverageText)).Bold();
                    t.Cell().Element(BodyCell).Text(Clean(m.RangeText)).FontColor(Muted);
                    t.Cell().Element(BodyCell).Text(Clean(m.Comment ?? "")).FontColor(m.Level switch
                    {
                        FindingLevel.Danger => DangerInk,
                        FindingLevel.Warning => WarnInk,
                        FindingLevel.Ok => OkInk,
                        _ => Muted,
                    });
                }
            });

            col.Item().Text(r.EngineRunning
                    ? "Relevé pendant quelques secondes, moteur tournant."
                    : "Relevé pendant quelques secondes, moteur arrêté (contact mis).")
                .FontSize(8.5f).FontColor(Muted);
        });
    }

    private static void Mode06(IContainer c, CheckupReport r)
    {
        var m = r.Mode06!;
        if (!m.Available || m.Tests.Count == 0)
        {
            c.Text(Clean(m.Message ?? "Non disponible sur ce véhicule.")).FontColor(Muted);
            return;
        }

        // Les compteurs informatifs à zéro (ratés d'allumage par cylindre…) n'apportent rien au lecteur.
        var shown = m.Tests.Where(t => t.HasLimits || !IsZero(t.Value)).ToList();
        var hidden = m.Tests.Count - shown.Count;

        c.Column(col =>
        {
            col.Spacing(6);
            col.Item().Table(t =>
            {
                t.ColumnsDefinition(cd =>
                {
                    cd.RelativeColumn();
                    cd.ConstantColumn(66);
                    cd.ConstantColumn(118);
                    cd.ConstantColumn(70);
                });
                t.Header(h =>
                {
                    h.Cell().Element(HeadCell).Text("Test");
                    h.Cell().Element(HeadCell).AlignRight().Text("Mesure");
                    h.Cell().Element(HeadCell).Text("Plage autorisée");
                    h.Cell().Element(HeadCell).Text("Résultat");
                });

                foreach (var group in shown.GroupBy(x => x.Monitor))
                {
                    t.Cell().ColumnSpan(4).PaddingTop(6).PaddingBottom(2).PaddingHorizontal(6)
                        .Text(Clean(group.Key)).FontSize(9).Bold();
                    foreach (var test in group)
                    {
                        t.Cell().Element(BodyCell).Text(Clean(test.Test)).FontSize(8.5f).FontColor(Muted);
                        t.Cell().Element(BodyCell).AlignRight().Text(Clean(test.Value));
                        t.Cell().Element(BodyCell).Text(Clean(test.Limits)).FontColor(Muted);
                        t.Cell().Element(BodyCell).Text(test.StatusText).Bold()
                            .FontColor(!test.HasLimits ? Muted : test.Passed ? OkInk : DangerInk);
                    }
                }
            });

            if (hidden > 0)
            {
                col.Item().Text($"{Plural(hidden, "compteur à zéro non affiché", "compteurs à zéro non affichés")} (ratés d'allumage par cylindre, par exemple).")
                    .FontSize(8.5f).FontColor(Muted);
            }
        });
    }

    // ------------------------------------------------------------------ utilitaires

    private static IContainer HeadCell(IContainer c) =>
        c.Background(HeaderFill).PaddingVertical(4).PaddingHorizontal(6).DefaultTextStyle(x => x.FontSize(8.5f).Bold().FontColor(Muted));

    private static IContainer BodyCell(IContainer c) =>
        c.ShowEntire().BorderBottom(0.5f).BorderColor(Line).PaddingVertical(4).PaddingHorizontal(6);

    /// <summary>Remplace l'espace fine insécable (séparateur de milliers français) par une espace insécable classique.</summary>
    private static string Clean(string? s) => (s ?? "").Replace(' ', ' ');

    /// <summary>Valeur affichée nulle (« 0 », « 0,00 V »…).</summary>
    private static bool IsZero(string value) => value.Split(' ')[0].All(ch => ch is '0' or ',' or '-');

    private static string Plural(int n, string singular, string plural) =>
        $"{n.ToString(Fr)} {(n > 1 ? plural : singular)}";
}
