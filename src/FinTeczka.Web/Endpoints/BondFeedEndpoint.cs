using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Bonds;
using FinTeczka.Domain.Common;

namespace FinTeczka.Web.Endpoints;

/// <summary>
/// Feed historycznych wartości obligacji dla Portfolio Performance - zgodny z calculate-polish-bond-interest.php:
/// <c>/api/bond-feed?api_key=...&amp;bond_type=EDO&amp;purchase_date=2024-09-23&amp;rate_first_year=6.55&amp;margin_next_years=1.50</c>.
/// W Portfolio Performance: Path to Date = <c>$[*].date</c>, Path to Close = <c>$[*].close</c>.
/// Klucz API ustawia się w konfiguracji <c>BondFeed:ApiKey</c> (brak klucza = endpoint wyłączony).
/// </summary>
public static class BondFeedEndpoint
{
    public static void MapBondFeed(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/bond-feed", async (HttpContext http, IConfiguration config, BondService bonds, FinTeczka.Application.Abstractions.IAppClock clock) =>
        {
            var expected = config["BondFeed:ApiKey"];
            var provided = http.Request.Query["api_key"].ToString();
            if (string.IsNullOrWhiteSpace(expected)
                || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(provided)))
            {
                return Results.NotFound();
            }

            var q = http.Request.Query;
            if (!TreasuryBondDefinition.TryParseCode(q["bond_type"].FirstOrDefault() ?? "EDO", out var type))
            {
                return Error("Nieznany bond_type. Dozwolone: EDO, EDO10, ROS, ROS6, ROD, ROS12, COI, COI4, TOS, OTS.");
            }

            if (!DateOnly.TryParseExact(q["purchase_date"].FirstOrDefault(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var purchase))
            {
                return Error("Nieprawidłowy purchase_date. Oczekiwany format: YYYY-MM-DD.");
            }

            static decimal Dec(string? s, decimal fallback) =>
                decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : fallback;

            var rate = Dec(q["rate_first_year"].FirstOrDefault(), 0);
            var margin = Dec(q["margin_next_years"].FirstOrDefault(), 0);
            var nominal = Dec(q["nominal"].FirstOrDefault(), 100);
            var cumulative = q["coupon_mode"].FirstOrDefault() == "cumulative";
            DateOnly? from = DateOnly.TryParseExact(q["from"].FirstOrDefault(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var f) ? f : null;
            var definition = TreasuryBondDefinition.For(type);
            if (rate <= 0)
            {
                return Error("Brak lub nieprawidłowy rate_first_year (stopa 1. okresu odsetkowego w %).");
            }

            if (definition.InflationIndexed && definition.PeriodCount > 1 && margin <= 0)
            {
                return Error($"Brak margin_next_years - marża od 2. okresu odsetkowego jest wymagana dla {definition.Code}.");
            }

            var today = clock.Today;
            if (purchase > today)
            {
                return Error("purchase_date jest w przyszłości.");
            }

            var cpi = await bonds.GetCpiTableAsync();
            var parameters = new TreasuryBondParameters(type, rate, margin, nominal);
            try
            {
                if (q["debug"].FirstOrDefault() is "1" or "true")
                {
                    var periods = TreasuryBondCalculator.GetPeriods(parameters, purchase, today, cpi);
                    return Results.Json(new
                    {
                        bond_type = definition.Code,
                        purchase = purchase.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        maturity = TreasuryBondCalculator.MaturityDate(type, purchase).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        cpi_latest = cpi.Latest is { } l ? $"{l.Year}-{l.Month:00}" : null,
                        periods = periods.Select(p => new { nr = p.Number, od = p.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), @do = p.End.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), dni = p.Days, stopa = p.RatePercent }),
                    });
                }

                // Jak wzorzec PHP: stopa oszacowana z nieaktualnego CPI nie może trafić do historii notowań w Portfolio Performance
                // (zapisuje je trwale, a odpowiedź jest dodatkowo cache'owana) - błąd 502 zamiast szacunku.
                var warnings = new List<string>();
                if (TreasuryBondCalculator.GetPeriods(parameters, purchase, today, cpi, warnings).Any(p => p.IsRateEstimated))
                {
                    return Results.Json(new { error = "Brak wskaźnika CPI GUS potrzebnego do stopy bieżącego okresu - dane GUS są niekompletne. " + string.Join(" ", warnings) },
                        statusCode: StatusCodes.Status502BadGateway);
                }

                var series = TreasuryBondCalculator.DailySeries(parameters, purchase, today, cpi, from);
                if (cumulative && !definition.Capitalized)
                {
                    // Tryb "cumulative" (COI): kurs zawiera sumę wypłaconych kuponów - jak w skrypcie PHP.
                    var coupons = TreasuryBondCalculator.Value(parameters, purchase, today, cpi).PaidCoupons;
                    series = series.Select(p => (p.Date, p.Value + coupons.Where(c => c.PaymentDate <= p.Date).Sum(c => c.Amount))).ToList();
                }

                http.Response.Headers.CacheControl = "public, max-age=3600";
                return Results.Json(series.Select(p => new { date = p.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), close = MoneyMath.Round2(p.Value) }));
            }
            catch (DomainException ex)
            {
                return Error(ex.Message);
            }
        }).AllowAnonymous();
    }

    private static IResult Error(string message) => Results.Json(new { error = message }, statusCode: StatusCodes.Status400BadRequest);
}
