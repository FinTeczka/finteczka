using System.Text;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Infrastructure.Reports;
using FinTeczka.Infrastructure.Security;
using FinTeczka.Infrastructure.Tests.TestSupport;

namespace FinTeczka.Infrastructure.Tests.Reports;

public class RedFolderPdfRendererTests
{
    [Fact]
    public void Pdf_reports_use_the_app_typefaces_embedded_with_their_licences()
    {
        // Te same kroje co w aplikacji (wwwroot/app.css): Barlow, Barlow Semi Condensed, IBM Plex Mono - w TTF, z licencjami OFL.
        var resources = typeof(PdfFonts).Assembly.GetManifestResourceNames().Where(r => r.Contains(".Data.Fonts.", StringComparison.Ordinal))
            .Select(r => r[(r.IndexOf(".Data.Fonts.", StringComparison.Ordinal) + 12)..]).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["Barlow-Regular.ttf", "Barlow-SemiBold.ttf", "BarlowSemiCondensed-SemiBold.ttf", "IBMPlexMono-Regular.ttf", "IBMPlexMono-SemiBold.ttf"], resources);
        Assert.True(File.Exists(Path.Combine(RepoRoot(), "src", "FinTeczka.Infrastructure", "Data", "Fonts", "OFL-Barlow.txt")));
        Assert.True(File.Exists(Path.Combine(RepoRoot(), "src", "FinTeczka.Infrastructure", "Data", "Fonts", "OFL-IBMPlexMono.txt")));

        var fonts = new PdfFonts(9f);
        Assert.Equal([("Barlow", 9f), ("Barlow", 9f), ("Barlow Semi Condensed", 12.5f), ("IBM Plex Mono", 8.5f)], // nazwa rodziny bez odmiany
            new[] { fonts.Body, fonts.Bold, fonts.Heading, fonts.Number }.Select(f => (f.Name, f.Size)));
        // Znaki spoza krojów zastąpione - w PDF nie zostanie pusty prostokąt.
        Assert.Equal("Podatki › Stawki z umów • zadanie", PdfLayout.Clean("Podatki → Stawki z umów ☐ zadanie"));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "FinTeczka.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Nie znaleziono katalogu repozytorium.");
    }

    /// <summary>Teczka zwykła, długa, próbna i zaszyfrowana - do porównania wyglądu PDF (<see cref="PdfSamples"/>).</summary>
    [Fact]
    public void Writes_pdf_samples_when_requested()
    {
        if (!PdfSamples.Requested)
        {
            return;
        }

        var renderer = new RedFolderPdfRenderer();
        PdfSamples.Write("teczka.pdf", renderer.Render(SampleReport(6)));
        PdfSamples.Write("teczka-dluga.pdf", renderer.Render(SampleReport(40)));
        PdfSamples.Write("teczka-proba.pdf", renderer.Render(SampleReport(2) with { IsTest = true }));
        PdfSamples.Write("teczka-haslo.pdf", renderer.Render(SampleReport(6), "burekkrakowzielony"));
    }

    private static RedFolderReport SampleReport(int entryCount = 3)
    {
        var accountId = Guid.NewGuid();
        var pkn = new Instrument { Symbol = "PKN", Name = "Orlen SA – Płock", Currency = "PLN", Type = InstrumentType.Stock };
        var entries = Enumerable.Range(1, entryCount).Select(i => new RedFolderEntry
        {
            Category = i % 2 == 0 ? RedFolderCategory.Insurance : RedFolderCategory.Contact,
            Title = $"Wpis {i}: Zażółć gęślą jaźń",
            Institution = "PZU Życie",
            Identifier = $"POL-{i:0000}",
            Amount = i * 1000m,
            Phone = "+48 22 000 00 00",
            Email = "agent@example.com",
            Beneficiaries = "Małżonka, dzieci",
            Location = "Sejf w sypialni",
            Notes = "Uwagi: świadczenie wypłacane poza masą spadkową.",
        }).ToList();

        return new RedFolderReport
        {
            OwnerName = "Łukasz Żółkiewski",
            GeneratedAtLocal = new DateTime(2025, 10, 15, 12, 0, 0),
            InvestmentsPln = 123_456.78m,
            OtherAssetsPln = 50_000m,
            LiabilitiesPln = 20_000m,
            Accounts =
            [
                new RedFolderAccountSection("XTB – konto główne", "XTB", "Zwykły", "PL 12 3456 7890", "infolinia 22 201 95 50", 10_640m,
                    [new CashBalanceView(Guid.NewGuid(), accountId, "Środki PLN", "PLN", 4_000m, 4_000m)],
                    [new HoldingView { BrokerAccountId = accountId, Instrument = pkn, Quantity = 100, ValueInCurrency = 6_640m, ValuePln = 6_640m }]),
            ],
            Bonds = [new RedFolderBondLine("EDO0435", "Obligacje skarbowe", 10, new DateTime(2025, 4, 2), new DateOnly(2035, 4, 2), 1_031.40m)],
            Entries = entries.GroupBy(e => e.Category).ToDictionary(g => g.Key, g => (IReadOnlyList<RedFolderEntry>)g.ToList()),
            Checklist =
            [
                new RedFolderChecklistItem(RedFolderCategory.BankAccount, false, RedFolderCategory.BankAccount.Hint()),
                new RedFolderChecklistItem(RedFolderCategory.Contact, true, RedFolderCategory.Contact.Hint()),
            ],
            TaxDueThisYearPln = 75m,
            TaxYear = 2025,
            FirstSteps = ["Zachowaj spokój.", "Skontaktuj się z doradcą (Grzegorz Brzęczyszczykiewicz)."],
        };
    }

    [Fact]
    public void Render_produces_pdf_document_with_polish_characters()
    {
        var bytes = new RedFolderPdfRenderer().Render(SampleReport());

        Assert.True(bytes.Length > 1000);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Contains("%%EOF", Encoding.ASCII.GetString(bytes, Math.Max(0, bytes.Length - 1024), Math.Min(1024, bytes.Length)));
    }

    [Theory]
    [InlineData("0.00123456", "0,00123456")]
    [InlineData("0.00004", "0,00004")]
    [InlineData("1250", "1\u00a0250")]
    [InlineData("12.5", "12,5")]
    public void Quantity_keeps_the_full_precision_of_fractional_holdings(string value, string expected) =>
        Assert.Equal(expected, RedFolderPdfRenderer.Quantity(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData(0, "A")]
    [InlineData(25, "Z")]
    [InlineData(26, "AA")]
    [InlineData(701, "ZZ")]
    [InlineData(702, "AAA")]
    public void Xlsx_column_names_follow_excel_lettering(int index, string expected) =>
        Assert.Equal(expected, XlsxWriter.ColumnName(index));

    [Fact]
    public void Xlsx_text_drops_characters_xml_does_not_allow_and_keeps_the_time_of_an_operation()
    {
        // Znak sterujący i samotna połówka pary surogatów z opisu w pliku brokera popsułyby cały skoroszyt; emotikona (para) zostaje.
        Assert.Equal("ab\U0001F600c&amp;d", XlsxWriter.Xml("a\u0001b\U0001F600c&d\uD800"));
        Assert.Equal("wiersz\tdrugi\n", XlsxWriter.Xml("wiersz\tdrugi\n\u000B"));

        var bytes = new XlsxWriter().AddSheet("Operacje", [new object?[] { "Data" }, new object?[] { new DateTime(2025, 1, 2, 18, 0, 0) }, new object?[] { new DateTime(2025, 1, 3) }]).Save();
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(bytes));
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var sheet = reader.ReadToEnd();
        Assert.Contains("<v>45659.75</v>", sheet, StringComparison.Ordinal); // 2.01.2025 18:00 - z godziną, nie sama data
        Assert.Contains("<v>45660</v>", sheet, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_paginates_long_reports()
    {
        var shortPdf = new RedFolderPdfRenderer().Render(SampleReport(1));
        var longPdf = new RedFolderPdfRenderer().Render(SampleReport(80));

        Assert.Equal("%PDF", Encoding.ASCII.GetString(longPdf, 0, 4));
        Assert.True(longPdf.Length > shortPdf.Length);
    }

    [Fact]
    public void Bonds_are_listed_once_those_in_the_portfolio_first_then_those_bought_for_others()
    {
        var bought = new DateTime(2025, 4, 2);
        RedFolderBondLine[] bonds =
        [
            new("EDO0435", "Obligacje skarbowe", 10, bought, new DateOnly(2035, 4, 2), 1_031.40m),
            new("COI0429", "Obligacje skarbowe", 5, bought, new DateOnly(2029, 4, 2), 520m, "Dziecko B"),
            new("EDO0136", "Obligacje skarbowe IKE", 20, bought, new DateOnly(2036, 1, 2), 2_100m),
            new("ROD0137", "Obligacje skarbowe", 3, bought, new DateOnly(2037, 1, 2), 310m, "Dziecko A"),
        ];

        var (owned, outside) = RedFolderPdfRenderer.BondGroups(bonds);

        Assert.Equal(["EDO0435", "EDO0136"], owned.Select(b => b.Series));
        Assert.Equal([("ROD0137", "Dziecko A"), ("COI0429", "Dziecko B")], outside.Select(b => (b.Series, b.Holder)));
        Assert.Equal(bonds.Length, owned.Count + outside.Count); // każda partia dokładnie raz
    }

    [Fact]
    public void Bank_entry_shows_the_balance_day_and_renders_deposits_bonds_for_others_and_treasury_holdings()
    {
        var manual = new RedFolderEntry { Category = RedFolderCategory.BankAccount, Title = "Konto w innym banku", Amount = 1_500m, Currency = "EUR" };
        var tracked = new RedFolderEntry
        {
            Category = RedFolderCategory.BankAccount, Title = "Osobiste", Amount = 6_500m, Currency = "PLN", AmountAsOf = "2025-10-15",
            Deposits = RedFolderEntry.DepositsJson([
                new RedFolderDeposit("Lokata trwająca", 20_000m, new DateOnly(2025, 9, 1), new DateOnly(2026, 3, 1)),
                new RedFolderDeposit("Lokata po terminie", 5_000m, new DateOnly(2025, 4, 1), new DateOnly(2025, 10, 1)),
            ]),
        };
        Assert.Equal("Konto w innym banku · 1\u00a0500,00 EUR", RedFolderPdfRenderer.EntryHeading(manual));
        Assert.Equal("Osobiste · 6\u00a0500,00 PLN (saldo konta na 15.10.2025)", RedFolderPdfRenderer.EntryHeading(tracked));
        Assert.Equal("Polisa", RedFolderPdfRenderer.EntryHeading(new RedFolderEntry { Title = "Polisa" }));

        var edo = new Instrument { Symbol = "EDO0435", Name = "EDO0435", Currency = "PLN", Type = InstrumentType.TreasuryBond };
        var sample = SampleReport();
        var report = sample with
        {
            Accounts = [.. sample.Accounts, new RedFolderAccountSection("Obligacje skarbowe", "PKO BP", "Zwykły", null, null, 1_031.40m, [],
                [new HoldingView { Instrument = edo, Quantity = 10, ValueInCurrency = 1_031.40m, ValuePln = 1_031.40m }])],
            Bonds = [.. sample.Bonds, new RedFolderBondLine("COI0429", "Obligacje skarbowe", 5, new DateTime(2025, 4, 2), new DateOnly(2029, 4, 2), 520m, "Dziecko")],
            Entries = new Dictionary<RedFolderCategory, IReadOnlyList<RedFolderEntry>>
            {
                [RedFolderCategory.BankAccount] = [manual, tracked],
                // Nieruchomość z programu: szczegóły (adres, księga wieczysta, działka) w osobnych wierszach wpisu.
                [RedFolderCategory.RealEstate] =
                [
                    new RedFolderEntry
                    {
                        Category = RedFolderCategory.RealEstate, Title = "Dom", Amount = 650_000m, Currency = "PLN", EstateId = Guid.NewGuid(),
                        Facts = RedFolderEntry.FactsJson([new RedFolderFact("Adres", "ul. Przykładowa 1, 00-001 Miasto"),
                            new RedFolderFact("Księga wieczysta", "KR1P/00012345/6"), new RedFolderFact("Działka", "123/4, powierzchnia 850 m²")]),
                    },
                ],
            },
        };

        var bytes = new RedFolderPdfRenderer().Render(report);

        Assert.Equal("%PDF", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.True(bytes.Length > new RedFolderPdfRenderer().Render(sample with { Entries = report.Entries }).Length); // doszły sekcje obligacji i wiersz konta
    }

    [Fact]
    public void Render_handles_empty_report()
    {
        var bytes = new RedFolderPdfRenderer().Render(new RedFolderReport { OwnerName = "?" });
        Assert.Equal("%PDF", Encoding.ASCII.GetString(bytes, 0, 4));
    }
}

public class IdentityPasswordHasherTests
{
    private readonly IdentityPasswordHasher _hasher = new();

    [Fact]
    public void Hash_verifies_only_the_correct_password()
    {
        var hash = _hasher.Hash("Tajne-Hasło-123");

        Assert.NotEqual("Tajne-Hasło-123", hash);
        Assert.True(_hasher.Verify(hash, "Tajne-Hasło-123", out var rehash));
        Assert.False(rehash);
        Assert.False(_hasher.Verify(hash, "tajne-hasło-123", out _));
        Assert.False(_hasher.Verify(hash, string.Empty, out _));
    }

    [Fact]
    public void Hashes_are_salted()
    {
        Assert.NotEqual(_hasher.Hash("same-password"), _hasher.Hash("same-password"));
    }

    [Fact]
    public void Empty_hash_never_verifies()
    {
        Assert.False(_hasher.Verify(string.Empty, "anything", out var rehash));
        Assert.False(rehash);
    }
}
