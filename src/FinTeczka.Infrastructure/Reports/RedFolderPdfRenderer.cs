using System.Globalization;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Infrastructure.Reports.Pdf;

namespace FinTeczka.Infrastructure.Reports;

/// <summary>Raport "czerwonej teczki" w PDF (własny generator - <see cref="PdfLayout"/>, kroje i kolory aplikacji - akcent w kolorze czerwonej teczki).</summary>
public sealed class RedFolderPdfRenderer : IRedFolderPdfRenderer
{
    private static readonly CultureInfo Pl = new("pl-PL");
    private static readonly PdfColor Accent = PdfLayout.RedFolder;

    public byte[] Render(RedFolderReport report, string? password = null)
    {
        var fonts = new PdfFonts(9.5f);
        var (regular, bold, small) = (fonts.Body, fonts.Bold, fonts.Small);

        var document = new PdfReportDocument($"Czerwona teczka - {report.OwnerName}");
        PdfLayout.AddFooter(document, fonts, $"FinTeczka · czerwona teczka · {report.OwnerName} · dokument poufny");

        var page = document.AddPage();
        var width = document.Width;
        var y = PdfLayout.Title(document, page, fonts, "Czerwona teczka finansowa",
            $"{report.OwnerName} · stan na {report.GeneratedAtLocal.ToString("d MMMM yyyy, HH:mm", Pl)}", Accent) + 6;
        if (report.IsTest)
        {
            // Teczka próbna: wyraźne oznaczenie na pierwszej stronie - nikt nie weźmie jej za prawdziwą wiadomość.
            page.FillRectangle(Accent, 0, y, width, 26);
            page.DrawText(bold, new PdfColor(0xFA, 0xF9, 0xF6), 10, y + 7, "PRÓBA - teczka bez danych. Prawdziwa ma te same sekcje, a w nich konta, polisy i kontakty.");
            y += 36;
        }

        // Podsumowanie majątku
        var large = PdfFonts.Sized(fonts.NumberBold, 13f);
        var summary = PdfLayout.Table(fonts, 4);
        decimal[] values = [report.InvestmentsPln, report.OtherAssetsPln, report.LiabilitiesPln, report.NetWorthPln];
        var head = PdfLayout.AddRow(summary, small, "Inwestycje (FinTeczka)", "Pozostałe aktywa", "Zobowiązania", "Majątek netto");
        var vals = PdfLayout.AddRow(summary, large, values.Select(v => report.IsTest ? "—" : Money(v)).ToArray());
        foreach (var cell in head.Cells)
        {
            cell.TextColor = PdfLayout.Muted;
        }

        // Majątek netto w kolorze akcentu aplikacji, nie teczki: czerwona kwota czyta się jak strata.
        vals.Cells[3].TextColor = PdfLayout.Accent;

        StyleBorderless(summary);
        (page, y) = PdfLayout.DrawGrid(document, summary, page, y);
        y += 10;
        if (report.AmountsWithoutRate.Count > 0)
        {
            (page, y) = PdfLayout.Paragraph(document, page, y, small, $"Bez kursu waluty - pominięto w sumach: {string.Join(", ", report.AmountsWithoutRate)}.");
        }

        (page, y) = Section(document, page, y, fonts, "Pierwsze kroki dla bliskich");
        foreach (var step in report.FirstSteps)
        {
            (page, y) = PdfLayout.Paragraph(document, page, y, regular, "• " + step);
        }

        // Gdzie zgłosić zgon: urząd albo instytucja i sprawa z terminem - lista do odhaczania przez bliskich.
        if (report.Notices.Count > 0)
        {
            (page, y) = Section(document, page, y, fonts, "Gdzie zgłosić zgon");
            foreach (var notice in report.Notices)
            {
                (page, y) = PdfLayout.Paragraph(document, page, y, bold, notice.Where);
                (page, y) = PdfLayout.Paragraph(document, page, y, regular, notice.What);
                y += 2;
            }
        }

        // Instytucje (B6): bank albo dom maklerski raz, z kontaktem, a pod nim jego konta, rachunki i kredyty - do kogo się zwrócić w czym.
        if (report.Institutions.Count > 0)
        {
            (page, y) = Section(document, page, y, fonts, "Instytucje i kontakty");
            foreach (var institution in report.Institutions)
            {
                (page, y) = PdfLayout.Paragraph(document, page, y, bold, $"{institution.Name} ({institution.Kind})");
                foreach (var line in new[] { institution.Contact is { } c ? $"Kontakt: {c}" : null, institution.Website is { } w ? $"Strona: {w}" : null, institution.Note }
                             .Where(x => !string.IsNullOrWhiteSpace(x)))
                {
                    (page, y) = PdfLayout.Paragraph(document, page, y, regular, line!);
                }

                foreach (var item in institution.Items)
                {
                    (page, y) = PdfLayout.Paragraph(document, page, y, regular, "• " + item);
                }

                y += 4;
            }
        }

        // Konta maklerskie
        (page, y) = Section(document, page, y, fonts, "Konta inwestycyjne");
        if (report.IsTest)
        {
            (page, y) = PdfLayout.Paragraph(document, page, y, small, TestPlaceholder("konta maklerskie z numerami rachunków, pozycjami i saldami"));
        }
        foreach (var account in report.Accounts)
        {
            (page, y) = PdfLayout.Paragraph(document, page, y, bold, $"{account.Name} - {account.Broker} ({account.Wrapper}) · {Money(account.TotalPln)}");
            var details = string.Join(" · ", new[]
            {
                account.AccountNumber is { } n ? $"Nr rachunku: {n}" : null,
                account.Contact is { } c ? $"Kontakt: {c}" : null,
            }.Where(x => x is not null));
            if (details.Length > 0)
            {
                (page, y) = PdfLayout.Paragraph(document, page, y, small, details);
            }

            if (account.Beneficiaries is { } beneficiaries)
            {
                (page, y) = PdfLayout.Paragraph(document, page, y, regular, $"Osoby uprawnione na wypadek śmierci: {beneficiaries}");
            }

            var grid = PdfLayout.Table(fonts, "Pozycja", "Ilość / saldo", "Waluta", "Wartość PLN");
            foreach (var cash in account.Cash)
            {
                AddRow(grid, regular, cash.Name, cash.Balance.ToString("N2", Pl), cash.Currency, Money(cash.BalancePln));
            }

            foreach (var h in account.Holdings.Where(h => h.Instrument.Type != InstrumentType.TreasuryBond))
            {
                AddRow(grid, regular, $"{h.Symbol} - {h.Name}", Quantity(h.Quantity), h.Currency, Money(h.ValuePln));
            }

            // Obligacje skarbowe są wypisane raz, partiami, w swojej sekcji - tu tylko ich łączna wartość na koncie.
            if (account.Holdings.Where(h => h.Instrument.Type == InstrumentType.TreasuryBond).ToList() is { Count: > 0 } treasury)
            {
                AddRow(grid, regular, "Obligacje skarbowe - partie w sekcji „Obligacje skarbowe”", Quantity(treasury.Sum(h => h.Quantity)), "PLN",
                    Money(treasury.Sum(h => h.ValuePln)));
            }

            if (grid.Rows.Count > 0)
            {
                PdfLayout.Numbers(grid, fonts, 1, 3);
                StyleTable(grid);
                (page, y) = PdfLayout.DrawGrid(document, grid, page, y);
            }

            y += 8;
        }

        if (report.IsTest)
        {
            (page, y) = Section(document, page, y, fonts, "Obligacje skarbowe");
            (page, y) = PdfLayout.Paragraph(document, page, y, small, TestPlaceholder("obligacje skarbowe z datami zakupu i wykupu"));
        }
        else if (report.Bonds.Count > 0)
        {
            // Każda partia raz: najpierw obligacje w portfelu (liczone do majątku), pod nimi obligacje poza portfelem - z osobnymi sumami.
            (page, y) = Section(document, page, y, fonts, "Obligacje skarbowe");
            var (owned, outside) = BondGroups(report.Bonds);
            if (owned.Count > 0)
            {
                (page, y) = PdfLayout.Paragraph(document, page, y, bold, $"W portfelu - liczone do inwestycji i majątku netto · {Money(owned.Sum(b => b.ValuePln))}");
                var grid = PdfLayout.Table(fonts, "Seria", "Konto", "Liczba", "Zakup / wykup", "Wartość PLN");
                foreach (var b in owned)
                {
                    AddRow(grid, regular, b.Series, b.Account, b.Quantity.ToString("0", Pl), $"{b.PurchaseDate:dd.MM.yyyy} / {b.Maturity:dd.MM.yyyy}", Money(b.ValuePln));
                }

                AddRow(grid, bold, "Razem w portfelu", string.Empty, owned.Sum(b => b.Quantity).ToString("0", Pl), string.Empty, Money(owned.Sum(b => b.ValuePln)));
                PdfLayout.Numbers(grid, fonts, 2, 4);
                StyleTable(grid);
                (page, y) = PdfLayout.DrawGrid(document, grid, page, y);
                y += 8;
            }

            if (outside.Count > 0)
            {
                (page, y) = PdfLayout.Paragraph(document, page, y, bold, $"Poza portfelem - NIE liczą się do majątku · {Money(outside.Sum(b => b.ValuePln))}");
                (page, y) = PdfLayout.Paragraph(document, page, y, small, "Obligacje kupione dla innych osób (np. dzieci) - nie są pieniędzmi właściciela, dlatego nie wchodzą "
                                                      + "do sumy inwestycji ani do majątku netto na pierwszej stronie.");
                var grid = PdfLayout.Table(fonts, "Seria", "Dla kogo", "Konto", "Liczba", "Zakup / wykup", "Wartość PLN");
                foreach (var b in outside)
                {
                    AddRow(grid, regular, b.Series, b.Holder!, b.Account, b.Quantity.ToString("0", Pl), $"{b.PurchaseDate:dd.MM.yyyy} / {b.Maturity:dd.MM.yyyy}",
                        Money(b.ValuePln));
                }

                AddRow(grid, bold, "Razem poza portfelem", string.Empty, string.Empty, outside.Sum(b => b.Quantity).ToString("0", Pl), string.Empty,
                    Money(outside.Sum(b => b.ValuePln)));
                PdfLayout.Numbers(grid, fonts, 3, 5);
                StyleTable(grid);
                (page, y) = PdfLayout.DrawGrid(document, grid, page, y);
            }
        }

        // Wpisy użytkownika
        foreach (var (category, entries) in report.Entries.OrderBy(e => e.Key.Order()))
        {
            (page, y) = Section(document, page, y, fonts, category.DisplayName());
            if (entries.Count == 0)
            {
                (page, y) = PdfLayout.Paragraph(document, page, y, small, TestPlaceholder("wpisy z tej sekcji"));
            }

            foreach (var e in entries)
            {
                (page, y) = PdfLayout.Paragraph(document, page, y, bold, EntryHeading(e));
                var lines = new[]
                {
                    e.Institution is { } i ? $"Instytucja: {i}" : null,
                    e.Identifier is { } id ? $"Numer: {id}" : null,
                    e.ContactPerson is { } cp ? $"Osoba kontaktowa: {cp}" : null,
                    string.Join(" · ", new[] { e.Phone, e.Email, e.Website }.Where(x => !string.IsNullOrWhiteSpace(x))) is { Length: > 0 } contact ? $"Kontakt: {contact}" : null,
                    e.Beneficiaries is { } bf ? $"Uposażeni / uprawnieni: {bf}" : null,
                    e.Location is { } loc ? $"Gdzie są dokumenty: {loc}" : null,
                    e.Notes,
                }.Where(x => !string.IsNullOrWhiteSpace(x));
                foreach (var line in lines)
                {
                    (page, y) = PdfLayout.Paragraph(document, page, y, regular, line!);
                }

                // Szczegóły z danych programu (np. adres, księga wieczysta i działka nieruchomości).
                foreach (var fact in e.FactList)
                {
                    (page, y) = PdfLayout.Paragraph(document, page, y, regular, $"{fact.Label}: {fact.Value}");
                }

                // Lokaty pod kontem: po terminie z prośbą o sprawdzenie w banku - teczka mogła nie być aktualizowana.
                foreach (var deposit in e.DepositList)
                {
                    (page, y) = PdfLayout.Paragraph(document, page, y, regular, "Lokata pod kontem - " + deposit.Describe(e.Currency ?? "PLN"));
                    if (deposit.IsExpiredOn(report.Today))
                    {
                        (page, y) = PdfLayout.Paragraph(document, page, y, bold, RedFolderDeposit.ExpiredNote);
                    }
                }

                y += 4;
            }
        }

        // Subskrypcje i stałe obciążenia z Wydatków - co wypowiedzieć i z którego konta schodzą pieniądze.
        if (report.IsTest)
        {
            (page, y) = Section(document, page, y, fonts, "Subskrypcje i stałe obciążenia");
            (page, y) = PdfLayout.Paragraph(document, page, y, small, TestPlaceholder("subskrypcje i stałe obciążenia kont z kwotami"));
        }
        else if (report.RecurringCharges.Count > 0)
        {
            (page, y) = Section(document, page, y, fonts, "Subskrypcje i stałe obciążenia");
            (page, y) = PdfLayout.Paragraph(document, page, y, small, "Subskrypcje, abonamenty i rachunki z listy w Wydatkach - usługi do wypowiedzenia albo przepisania.");
            var grid = PdfLayout.Table(fonts, "Odbiorca", "Konto", "Rytm", "Ostatnio", "Miesięcznie");
            foreach (var charge in report.RecurringCharges)
            {
                // Notatka właściciela (jak wypowiedzieć) pod nazwą - tabela na stronie A4 nie mieści szóstej kolumny.
                var amount = Domain.Common.Currencies.IsPln(charge.Currency) ? Money(charge.LastAmount) : $"{charge.LastAmount.ToString("N2", Pl)} {charge.Currency}";
                AddRow(grid, regular, charge.Note is null ? charge.Name : $"{charge.Name} - {charge.Note}", charge.Account, charge.Cadence,
                    charge.LastDate is { } last ? $"{last:dd.MM.yyyy}, {amount}" : amount, charge.MonthlyPln is { } monthly ? Money(monthly) : "—");
            }

            if (report.RecurringMonthlyPln is { } recurringTotal)
            {
                AddRow(grid, bold, report.RecurringTotalLabel, string.Empty, string.Empty, string.Empty, Money(recurringTotal));
            }

            PdfLayout.Numbers(grid, fonts, 4);
            StyleTable(grid);
            (page, y) = PdfLayout.DrawGrid(document, grid, page, y);
            y += 8;
        }

        var missing = report.Checklist.Where(c => !c.Done).ToList();
        if (missing.Count > 0)
        {
            (page, y) = Section(document, page, y, fonts, "Do uzupełnienia");
            foreach (var item in missing)
            {
                // „•” zamiast „☐” - osadzone kroje nie mają glifów pól wyboru (U+2610, U+25A1), w PDF byłby pusty prostokąt.
                (page, y) = PdfLayout.Paragraph(document, page, y, regular, $"• {item.Category.DisplayName()} - {item.Hint}");
            }
        }

        (page, y) = Section(document, page, y, fonts, "Podatki");
        var taxLine = report.IsTest
            ? TestPlaceholder($"szacowany podatek PIT-38 za {report.TaxYear} r. i termin zapłaty")
            : report.TaxDueThisYearPln is { } taxDue
                ? $"Szacowany podatek PIT-38 za {report.TaxYear} r. (na dziś): {Money(taxDue)}. Termin złożenia zeznania i zapłaty: 30 kwietnia następnego roku."
                : $"Rozliczenie PIT-38 za {report.TaxYear} r.: termin złożenia zeznania i zapłaty do 30 kwietnia następnego roku (sprawdź formularze PIT-8C od domów maklerskich).";
        (page, _) = PdfLayout.Paragraph(document, page, y, report.IsTest ? small : regular, taxLine);

        // Plik przekazany bliskim (link albo załącznik) otwiera się tylko hasłem - także zapisany w „Pobranych” (AES-256); po otwarciu można
        // go drukować i kopiować z niego tekst.
        return document.Save(password);
    }

    private static string Money(decimal value) => value.ToString("N2", Pl) + " zł";

    private static string TestPlaceholder(string what) => $"(Próba - w prawdziwej teczce tutaj: {what}.)";

    /// <summary>Ilość z pełną precyzją importu (10 miejsc) - spadkobierca porównuje ją z wyciągiem brokera, a „0,0012 BTC” by się nie zgadzało.</summary>
    internal static string Quantity(decimal value) => value.ToString("#,0.##########", Pl);

    /// <summary>Obligacje skarbowe do jednej sekcji: w portfelu (liczone do majątku) i poza portfelem (dla innych osób) - każda partia raz.</summary>
    internal static (IReadOnlyList<RedFolderBondLine> Owned, IReadOnlyList<RedFolderBondLine> Outside) BondGroups(IEnumerable<RedFolderBondLine> bonds)
    {
        var groups = bonds.ToLookup(b => b.Holder is null);
        return (groups[true].ToList(), groups[false].OrderBy(b => b.Holder, StringComparer.CurrentCultureIgnoreCase).ToList());
    }

    /// <summary>Nagłówek wpisu: tytuł i kwota - przy koncie liczonym do majątku z dniem, na który kwota jest saldem konta.</summary>
    internal static string EntryHeading(RedFolderEntry entry) => entry.Amount is { } amount
        ? $"{entry.Title} · {amount.ToString("N2", Pl)} {entry.Currency ?? "PLN"}" + (entry.AmountDate is { } date ? $" ({(entry.LoanId is null ? "saldo konta na" : "kapitał do spłaty po racie z")} {date:dd.MM.yyyy})" : string.Empty)
        : entry.Title;

    private static (PdfPage, float) Section(PdfReportDocument document, PdfPage page, float y, PdfFonts fonts, string title) =>
        PdfLayout.Section(document, page, y, fonts, title, Accent);

    private static void AddRow(PdfTable table, PdfFont font, params string[] values) => PdfLayout.AddRow(table, font, values);

    private static void StyleTable(PdfTable table) => PdfLayout.StyleTable(table);

    private static void StyleBorderless(PdfTable table) => PdfLayout.StyleBorderless(table);

}
