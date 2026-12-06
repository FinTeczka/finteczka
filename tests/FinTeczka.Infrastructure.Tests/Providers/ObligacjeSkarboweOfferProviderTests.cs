using System.Net;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Bonds;
using FinTeczka.Infrastructure.Bonds;
using FinTeczka.Infrastructure.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinTeczka.Infrastructure.Tests.Providers;

public class ObligacjeSkarboweOfferProviderTests
{
    // Fragment strony oferty (układ jak na obligacjeskarbowe.pl, z encjami HTML).
    private const string EdoPage = """
        <!DOCTYPE html>
        <html lang="pl">
        <head>
          <meta charset="utf-8">
          <title>EDO1036 | Obligacje 10-letnie EDO | Obligacje Skarbowe</title>
        </head>
        <body>
          <section class="product">
            <h1>Obligacje 10-letnie EDO</h1>
            <div class="product__parameters">
              <div class="parameter">
                <strong>Oprocentowanie:</strong>
                <p>5,35&nbsp;% w pierwszym rocznym okresie odsetkowym, w kolejnych rocznych okresach odsetkowych: mar&#380;a 2,00% + inflacja</p>
              </div>
              <div class="parameter">
                <strong>Kapitalizacja odsetek:</strong> <p>co rok</p>
              </div>
            </div>
            <div class="product__info">
              <p>Przedterminowy wykup: Dla emisji zakupionych do 31 sierpnia 2024 r. op&#322;ata wynosi 2,00 zł za każdą obligację,
              a dla emisji zakupionych od 1 września 2024 r. opłata wynosi 3,00&nbsp;zł za każdą obligację.</p>
            </div>
          </section>
        </body>
        </html>
        """;

    private const string TosPage = """
        <html><head><title>
          TOS1128 | Obligacje 3-letnie TOS | Obligacje Skarbowe</title></head>
        <body><div><b>Oprocentowanie:</b><p>4,40%, stałe przez cały 3-letni okres</p></div>
        <p>Kapitalizacja odsetek co 12 miesięcy.</p></body></html>
        """;

    [Fact]
    public void Parse_reads_series_rate_margin_and_current_fee()
    {
        var series = ObligacjeSkarboweOfferProvider.Parse(EdoPage, TreasuryBondType.Edo);

        Assert.NotNull(series);
        Assert.Equal("EDO1036", series.Series);
        Assert.Equal(TreasuryBondType.Edo, series.BondType);
        Assert.Equal(5.35m, series.FirstPeriodRate);
        Assert.Equal(2.00m, series.Margin);
        Assert.Equal(3.00m, series.EarlyRedemptionFee); // obowiązująca (ostatnia) stawka, nie ta sprzed 09.2024
        Assert.Equal("obligacjeskarbowe.pl", series.Source);
        Assert.True(TreasuryBondSeries.TryParse(series.Series, out _, out var maturity));
        Assert.Equal(new DateOnly(2036, 10, 1), maturity);
    }

    [Fact]
    public void Parse_of_fixed_rate_bond_has_zero_margin_and_default_fee()
    {
        var series = ObligacjeSkarboweOfferProvider.Parse(TosPage, TreasuryBondType.Tos);

        Assert.NotNull(series);
        Assert.Equal("TOS1128", series.Series);
        Assert.Equal(4.40m, series.FirstPeriodRate);
        Assert.Equal(0m, series.Margin);
        Assert.Equal(TreasuryBondDefinition.For(TreasuryBondType.Tos).DefaultEarlyRedemptionFee, series.EarlyRedemptionFee);
    }

    [Theory]
    [InlineData("<html><head><title>Oferta obligacji</title></head><body>Oprocentowanie: 5,00%</body></html>")]
    [InlineData("<html><head><title>EDO1036 | EDO</title></head><body>Brak danych o stopie</body></html>")]
    [InlineData("<html><head><title>EDO1036 | EDO</title></head><body>Oprocentowanie: zmienne</body></html>")]
    public void Parse_returns_null_for_pages_without_offer(string html)
    {
        Assert.Null(ObligacjeSkarboweOfferProvider.Parse(html, TreasuryBondType.Edo));
    }

    [Fact]
    public async Task GetCurrentOffer_collects_available_pages_and_skips_failures()
    {
        var handler = new FakeHttpMessageHandler(r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path.Contains("obligacje-10-letnie-edo", StringComparison.Ordinal))
            {
                return FakeHttpMessageHandler.Html(EdoPage);
            }

            if (path.Contains("obligacje-3-letnie-tos", StringComparison.Ordinal))
            {
                return FakeHttpMessageHandler.Html(TosPage);
            }

            return path.Contains("obligacje-4-letnie-coi", StringComparison.Ordinal)
                ? FakeHttpMessageHandler.Status(HttpStatusCode.InternalServerError)
                : FakeHttpMessageHandler.Html("<html><title>Strona w przebudowie</title></html>");
        });
        var provider = new ObligacjeSkarboweOfferProvider(handler.CreateClient(), NullLogger<ObligacjeSkarboweOfferProvider>.Instance);

        var offer = await provider.GetCurrentOfferAsync();

        Assert.Equal(["EDO1036", "TOS1128"], offer.Select(s => s.Series));
        Assert.Equal(6, handler.Requests.Count);
        Assert.All(handler.Requests, u => Assert.Equal("www.obligacjeskarbowe.pl", u.Host));
    }

    // Karta archiwalnej serii - strona nie podaje oprocentowania I okresu, tylko marżę.
    private const string OldEdoPage = """
        <html><head><title>EDO0327 | Obligacje 10-letnie EDO | Oferta obligacji</title></head><body>
        <li><strong>Oprocentowanie:</strong><span>
            w pierwszym rocznym okresie odsetkowym, w kolejnych rocznych okresach odsetkowych: marża 1,50% + inflacja, z roczną kapitalizacją odsetek.
        </span></li>
        <p>Przedterminowy wykup: opłata wynosi 2,00 zł od każdej obligacji dziesięcioletniej. Dla emisji zakupionych od 1 września 2024 r. opłata wynosi 3,00 zł od każdej obligacji dziesięcioletniej.</p>
        <p><em>Przykład: Jan kupił 1 sztukę obligacji EDO0524 (oprocentowanie wynosi 4,00% w pierwszym okresie odsetkowym), za którą zapłacił 100 zł.</em></p>
        </body></html>
        """;

    // Starsza karta jak na obligacjeskarbowe.pl: pole „Oprocentowanie:” z samą marżą, stopa pierwszego okresu w nagłówku (podpis ilustracji)
    // i w opisie cech serii, a w przykładzie - stopa innej serii (dane syntetyczne).
    private const string OldCoiPage = """
        <html><head><title>COI0322 | Obligacje 4-letnie COI | Oferta obligacji</title></head><body>
        <figure class="hero__image"> <img src="/static/hero.svg" alt=""> <figcaption> <span class=" colors--green "> 2,10<sub>%</sub> </span> </figcaption> </figure>
        <li><strong class="product-details__list-label">Oprocentowanie:</strong> <span class="product-details__list-value"> w pierwszym rocznym okresie
            odsetkowym, w kolejnych rocznych okresach odsetkowych: marża 1,00% + inflacja, z wypłatą odsetek co roku. </span></li>
        <ul><li>oprocentowanie jest zmienne. W pierwszym rocznym okresie odsetkowym wynosi 2,10%. W kolejnych rocznych okresach odsetkowych jest sumą inflacji i marży.</li></ul>
        <p><em>Przykład: Jan kupił 1 sztukę obligacji COI0519 (oprocentowanie wynosi 2,30% w pierwszym okresie odsetkowym), za którą zapłacił 100 zł.</em></p>
        <p>Przedterminowy wykup: opłata wynosi 0,70 zł od każdej obligacji czteroletniej.</p>
        </body></html>
        """;

    [Fact]
    public void Parse_of_archived_series_reads_first_period_rate_from_the_series_description_or_the_page_header_not_from_an_example()
    {
        var series = ObligacjeSkarboweOfferProvider.Parse(OldCoiPage, TreasuryBondType.Coi);

        Assert.NotNull(series);
        Assert.Equal(("COI0322", 2.10m, 1.00m, 0.70m, "obligacjeskarbowe.pl"),
            (series.Series, series.FirstPeriodRate, series.Margin, series.EarlyRedemptionFee, series.Source));

        // Bez zdania w opisie cech serii - z nagłówka karty (przykład dotyczy innej serii).
        var headerOnly = ObligacjeSkarboweOfferProvider.Parse(
            OldCoiPage.Replace("W pierwszym rocznym okresie odsetkowym wynosi 2,10%.", string.Empty, StringComparison.Ordinal), TreasuryBondType.Coi);
        Assert.Equal(2.10m, headerOnly!.FirstPeriodRate);
    }

    [Fact]
    public void Parse_of_archived_series_without_first_period_rate_takes_neither_margin_nor_an_example_of_another_series_and_uses_fee_from_its_sale_date()
    {
        var series = ObligacjeSkarboweOfferProvider.Parse(OldEdoPage, TreasuryBondType.Edo);

        Assert.NotNull(series);
        Assert.Equal(("EDO0327", 0m, 1.50m), (series.Series, series.FirstPeriodRate, series.Margin));
        Assert.Equal(2.00m, series.EarlyRedemptionFee); // seria z 2017 r. - stawka sprzed 09.2024
        Assert.Contains("bez oprocentowania", series.Source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetSeries_reads_the_series_card_and_rejects_other_or_missing_series()
    {
        var handler = new FakeHttpMessageHandler(r => r.RequestUri!.AbsolutePath switch
        {
            "/oferta-obligacji/obligacje-10-letnie-edo/edo0327/" => FakeHttpMessageHandler.Html(OldEdoPage),
            "/oferta-obligacji/obligacje-10-letnie-edo/edo1036/" => FakeHttpMessageHandler.Html(EdoPage),
            "/oferta-obligacji/obligacje-10-letnie-edo/edo0999/" => FakeHttpMessageHandler.Html(EdoPage), // przekierowanie na bieżącą serię
            _ => FakeHttpMessageHandler.Status(HttpStatusCode.NotFound),
        });
        var provider = new ObligacjeSkarboweOfferProvider(handler.CreateClient(), NullLogger<ObligacjeSkarboweOfferProvider>.Instance);

        Assert.Equal((0m, 1.50m), ((await provider.GetSeriesAsync("EDO0327"))!.FirstPeriodRate, (await provider.GetSeriesAsync("edo0327"))!.Margin));
        Assert.Equal(5.35m, (await provider.GetSeriesAsync("EDO1036"))!.FirstPeriodRate);
        Assert.Null(await provider.GetSeriesAsync("EDO0999")); // strona innej serii
        Assert.Null(await provider.GetSeriesAsync("ROD0137")); // 404
        Assert.Null(await provider.GetSeriesAsync("XYZ1234")); // nieznany kod - bez zapytania
        Assert.DoesNotContain(handler.Requests, u => u.AbsolutePath.Contains("xyz", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetSeries_reports_an_unavailable_source_instead_of_a_missing_series()
    {
        var handler = new FakeHttpMessageHandler(r => r.RequestUri!.AbsolutePath switch
        {
            "/oferta-obligacji/obligacje-10-letnie-edo/edo0327/" => FakeHttpMessageHandler.Status(HttpStatusCode.ServiceUnavailable),
            "/oferta-obligacji/obligacje-10-letnie-edo/edo0427/" => FakeHttpMessageHandler.Html("<html><head><title>Przerwa techniczna</title></head><body>Wrócimy wkrótce</body></html>"),
            "/oferta-obligacji/obligacje-10-letnie-edo/edo0527/" => throw new HttpRequestException("Connection refused"),
            "/oferta-obligacji/obligacje-10-letnie-edo/edo0627/" => throw new TaskCanceledException("Przekroczony czas"),
            "/oferta-obligacji/obligacje-10-letnie-edo/edo0727/" => FakeHttpMessageHandler.Html("<html><head><title>EDO0727 | EDO</title></head><body>Brak danych o stopie</body></html>"),
            _ => FakeHttpMessageHandler.Status(HttpStatusCode.NotFound),
        });
        var provider = new ObligacjeSkarboweOfferProvider(handler.CreateClient(), NullLogger<ObligacjeSkarboweOfferProvider>.Instance);

        // Błąd serwera, strona bez karty serii, brak połączenia i przekroczony czas: nie wiadomo, czy seria jest - do ponowienia później.
        foreach (var code in new[] { "EDO0327", "EDO0427", "EDO0527", "EDO0627" })
        {
            await Assert.ThrowsAsync<BondOfferUnavailableException>(() => provider.GetSeriesAsync(code));
        }

        // Strona nie zna serii (404) albo jej karta nie podaje parametrów - brak serii, nie niedostępność; przerwanie przez wywołującego - przerwanie.
        Assert.Null(await provider.GetSeriesAsync("EDO0827"));
        Assert.Null(await provider.GetSeriesAsync("EDO0727"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetSeriesAsync("EDO0327", new CancellationToken(canceled: true)));
    }
}

