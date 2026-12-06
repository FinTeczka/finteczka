using System.Net;
using System.Text;
using FinTeczka.Infrastructure.Inflation;
using FinTeczka.Infrastructure.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinTeczka.Infrastructure.Tests.Providers;

public class GusInflationProviderTests
{
    private const string Indicator = "Wskaźnik cen towarów i usług konsumpcyjnych;Polska";

    // Fragment pliku GUS w układzie oryginału (separator ;, przecinek dziesiętny, puste wartości dla przyszłych miesięcy).
    private static readonly string[] Lines =
    [
        "Nazwa zmiennej;Jednostka terytorialna;Sposób prezentacji;Rok;Miesiąc;Wartość;Flaga;;",
        $"{Indicator};Grudzień poprzedniego roku = 100;2025;7;102,6;;;",
        $"{Indicator};Poprzedni miesiąc = 100;2025;7;100,3;;;",
        $"{Indicator};Analogiczny miesiąc poprzedniego roku = 100;2025;6;104,1;;;",
        $"{Indicator};Analogiczny miesiąc poprzedniego roku = 100;2025;7;103,1;;;",
        $"{Indicator};Analogiczny miesiąc poprzedniego roku = 100;2025;8;;;;",
        $"{Indicator};Analogiczny okres narastający poprzedniego roku = 100;2025;7;104,3;;;",
        $"{Indicator};Analogiczny miesiąc poprzedniego roku = 100;2024;12;104,7;;;",
        "niepełny;wiersz",
    ];

    private static byte[] Windows1250(string text)
    {
        // Dostawca kodowań stron kodowych jest częścią współdzielonego środowiska .NET (bez dodatkowych pakietów).
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1250).GetBytes(text);
    }

    [Fact]
    public void Parse_reads_only_year_over_year_rows_from_windows1250_csv()
    {
        var bytes = Windows1250(string.Join("\r\n", Lines));
        Assert.Contains((byte)0x9F, bytes); // "ź" w Windows-1250 - plik naprawdę nie jest w UTF-8

        var rates = GusInflationProvider.Parse(bytes);

        Assert.Equal(3, rates.Count);
        Assert.Equal([(2024, 12, 104.7m), (2025, 6, 104.1m), (2025, 7, 103.1m)], rates.Select(r => (r.Year, r.Month, r.CpiIndex)));
        Assert.Equal(3.1m, rates[^1].InflationPercent);
        // Wskaźnik „poprzedni miesiąc = 100” przy tym samym miesiącu - do poziomu cen (stopy realne).
        Assert.Equal([null, null, 100.3m], rates.Select(r => r.MonthIndex));
    }

    [Fact]
    public void Parse_works_for_utf8_files_as_well()
    {
        var rates = GusInflationProvider.Parse(Encoding.UTF8.GetBytes(string.Join("\n", Lines)));
        Assert.Equal([(2024, 12, 104.7m), (2025, 6, 104.1m), (2025, 7, 103.1m)], rates.Select(r => (r.Year, r.Month, r.CpiIndex)));
    }

    [Fact]
    public void Parse_of_the_embedded_copy_returns_full_history()
    {
        using var stream = typeof(GusInflationProvider).Assembly.GetManifestResourceStream("FinTeczka.Infrastructure.Data.cpi-gus.csv");
        Assert.NotNull(stream);
        using var ms = new MemoryStream();
        stream.CopyTo(ms);

        var rates = GusInflationProvider.Parse(ms.ToArray());

        Assert.True(rates.Count > 400, $"Oczekiwano > 400 odczytów, jest {rates.Count}.");
        Assert.Equal(103.1m, rates.Single(r => r.Year == 2025 && r.Month == 7).CpiIndex);
        Assert.Equal(rates.Count, rates.Select(r => (r.Year, r.Month)).Distinct().Count());
        Assert.Equal(rates.OrderBy(r => r.Year).ThenBy(r => r.Month).Select(r => (r.Year, r.Month)), rates.Select(r => (r.Year, r.Month)));
        // Łącznie z hiperinflacją 1990 r.; puste wartości przyszłych miesięcy nie mogą stać się zerem.
        Assert.All(rates, r => Assert.InRange(r.CpiIndex, 90m, 1500m));
        Assert.All(rates.Where(r => r.Year >= 1990), r => Assert.InRange(r.MonthIndex ?? 0, 95m, 200m)); // m/m dla każdego miesiąca
    }

    [Fact]
    public async Task GetCpi_falls_back_to_embedded_copy_when_gus_is_unavailable()
    {
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Status(HttpStatusCode.ServiceUnavailable));
        var provider = new GusInflationProvider(handler.CreateClient(), NullLogger<GusInflationProvider>.Instance);

        var result = await provider.GetCpiAsync();

        Assert.True(result.Rates.Count > 400);
        Assert.Contains("kopia lokalna", result.Source, StringComparison.Ordinal);
        Assert.NotEmpty(handler.Requests);
        Assert.All(handler.Requests, u => Assert.Equal("stat.gov.pl", u.Host));
    }

    [Fact]
    public async Task GetCpi_prefers_the_freshest_downloaded_data()
    {
        // Syntetyczny, "przyszły" zbiór (120 miesięcy) - nowszy niż kopia lokalna, więc zostaje wybrany.
        var lines = new List<string> { "Nazwa zmiennej;Jednostka terytorialna;Sposób prezentacji;Rok;Miesiąc;Wartość;Flaga;;" };
        for (var i = 0; i < 120; i++)
        {
            lines.Add($"{Indicator};Analogiczny miesiąc poprzedniego roku = 100;{2090 + i / 12};{i % 12 + 1};102,5;;;");
        }

        var csv = Windows1250(string.Join("\r\n", lines));
        var handler = new FakeHttpMessageHandler(request => request.RequestUri!.AbsoluteUri == GusInflationProvider.GusCsvFallback
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(csv) }
            : FakeHttpMessageHandler.Status(HttpStatusCode.NotFound));
        var provider = new GusInflationProvider(handler.CreateClient(), NullLogger<GusInflationProvider>.Instance);

        var result = await provider.GetCpiAsync();

        Assert.Equal(120, result.Rates.Count);
        Assert.StartsWith(GusInflationProvider.GusCsvFallback, result.Source, StringComparison.Ordinal);
        Assert.Contains("2099-12", result.Source, StringComparison.Ordinal);
        Assert.Contains(handler.Requests, r => r.AbsoluteUri == GusInflationProvider.GusPage); // aktualny link sprawdzany zawsze
    }

    [Fact]
    public async Task Frozen_fallback_file_loses_to_the_newer_file_linked_on_the_gus_page()
    {
        // Stały adres zapasowy: odczyty kończą się 3 miesiące temu (dawniej „świeże”); link ze strony GUS - miesiąc temu.
        byte[] Csv(int monthsAgo)
        {
            var end = DateTime.Today.AddMonths(-monthsAgo);
            var lines = new List<string> { "Nazwa zmiennej;Jednostka terytorialna;Sposób prezentacji;Rok;Miesiąc;Wartość;Flaga;;" };
            for (var i = 119; i >= 0; i--)
            {
                var d = end.AddMonths(-i);
                lines.Add($"{Indicator};Analogiczny miesiąc poprzedniego roku = 100;{d.Year};{d.Month};103,0;;;");
            }

            return Windows1250(string.Join("\r\n", lines));
        }

        const string linked = "https://stat.gov.pl/download/miesieczne_wskazniki_cen_towarow_i_uslug_konsumpcyjnych_od_1982roku_9.csv";
        var handler = new FakeHttpMessageHandler(request => request.RequestUri!.AbsoluteUri switch
        {
            GusInflationProvider.GusCsvFallback => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Csv(3)) },
            GusInflationProvider.GusPage => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"<a href=\"{linked}\">CSV</a>") },
            linked => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Csv(1)) },
            _ => FakeHttpMessageHandler.Status(HttpStatusCode.NotFound),
        });
        var provider = new GusInflationProvider(handler.CreateClient(), NullLogger<GusInflationProvider>.Instance);

        var result = await provider.GetCpiAsync();

        var expected = DateTime.Today.AddMonths(-1);
        Assert.StartsWith(linked, result.Source, StringComparison.Ordinal);
        Assert.Contains($"{expected.Year}-{expected.Month:00}", result.Source, StringComparison.Ordinal);
    }
}
