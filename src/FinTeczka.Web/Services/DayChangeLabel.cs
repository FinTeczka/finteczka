using System.Globalization;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Instruments;

namespace FinTeczka.Web.Services;

/// <summary>Etykieta i opis zmiany dziennej do wyświetlenia na Pulpicie, w Portfelu, na koncie i na stronie waloru.</summary>
/// <param name="Label">Krótka etykieta przy kwocie (np. „dziś” albo „ostatnia sesja (11.12)” w weekend / przed otwarciem giełd).</param>
/// <param name="ShortHeader">Krótki nagłówek nad liczbą w karcie konta („Dziś” albo „Sesja 11.12”).</param>
/// <param name="Tooltip">Dokładny opis w dymku: od kiedy do kiedy liczona jest zmiana i jak zachowuje się dla obecnych typów aktywów.</param>
/// <param name="MoversTitle">Nagłówek kafelka zmian dnia na Pulpicie („Dziś w portfelu” albo „Ostatnia sesja”).</param>
/// <param name="MoversSubtitle">Podtytuł kafelka zmian dnia na Pulpicie.</param>
public sealed record DayChangeInfo(string Label, string ShortHeader, string Tooltip, string MoversTitle, string MoversSubtitle);

/// <summary>
/// Ustala opis zmiany dziennej („dziś” vs „ostatnia sesja (dd.MM)”) na podstawie daty ostatnich notowań w strefie polskiej:
/// w weekend, święto i przed otwarciem giełd akcje/ETF-y pokazują wynik ostatniej zamkniętej sesji (np. piątku względem czwartku),
/// więc etykieta nie wprowadza w błąd słowem „dziś”.
/// </summary>
public static class DayChangeLabel
{
    public static DayChangeInfo ForHoldings(IEnumerable<HoldingView> holdings, IAppClock clock) =>
        ForHoldings(holdings, clock.Today, utc => DateOnly.FromDateTime(clock.ToLocal(utc)));

    public static DayChangeInfo ForHoldings(IEnumerable<HoldingView> holdings, DateOnly today, Func<DateTime, DateOnly> toLocalDate)
    {
        var hasMarket = false;
        var hasBonds = false;
        var hasCrypto = false;
        DateOnly? latestMarketDate = null;

        foreach (var h in holdings)
        {
            if (!h.HasLivePrice || h.Quantity == 0 || h.Instrument.IsExpiredOption(today))
            {
                continue;
            }

            if (h.Instrument.Type == InstrumentType.TreasuryBond)
            {
                hasBonds = true;
                continue;
            }

            if (h.Instrument.LastPrice is null || h.Instrument.PreviousClose is null)
            {
                continue;
            }

            if (h.Instrument.Type == InstrumentType.Crypto)
            {
                hasCrypto = true;
                continue;
            }

            hasMarket = true;
            if (h.Instrument.LastPriceTimeUtc is { } ts)
            {
                var marketDate = toLocalDate(ts);
                if (latestMarketDate is null || marketDate > latestMarketDate)
                {
                    latestMarketDate = marketDate;
                }
            }
        }

        if (hasMarket && latestMarketDate is { } d && d < today)
        {
            var shortDate = d.ToString("dd.MM", CultureInfo.InvariantCulture);
            var fullDate = d.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
            var parts = new List<string>
            {
                $"Brak dzisiejszych notowań giełdowych - dla akcji i ETF-ów to wynik sesji z {fullDate} względem poprzedniego zamknięcia",
            };
            if (hasBonds)
            {
                parts.Add("dla obligacji skarbowych: dzienny przyrost odsetek od wczoraj");
            }

            if (hasCrypto)
            {
                parts.Add("dla kryptowalut: zmiana dobowa (rynek 24/7)");
            }

            var tooltip = string.Join("; ", parts) + ". Gotówka i wahania kursów walut nie wchodzą do tej kwoty.";
            return new DayChangeInfo($"ostatnia sesja ({shortDate})", $"Sesja {shortDate}", tooltip, "Ostatnia sesja", $"największe zmiany ({shortDate})");
        }

        if (hasMarket)
        {
            var parts = new List<string> { "Zmiana od zamknięcia poprzedniej sesji giełdowej" };
            if (hasBonds)
            {
                parts.Add("obligacje skarbowe: przyrost odsetek od wczoraj");
            }

            if (hasCrypto)
            {
                parts.Add("kryptowaluty: zmiana dobowa (24/7)");
            }

            var tooltip = string.Join("; ", parts) + ". Gotówka i wahania kursów walut nie wchodzą do tej kwoty.";
            return new DayChangeInfo("dziś", "Dziś", tooltip, "Dziś w portfelu", "największe zmiany dnia");
        }

        if (hasBonds && !hasCrypto)
        {
            return new DayChangeInfo("dziś", "Dziś",
                "Dzienny przyrost odsetek obligacji skarbowych od wczoraj (odsetki naliczają się codziennie, także w weekendy).",
                "Dziś w portfelu", "największe zmiany dnia");
        }

        if (hasCrypto)
        {
            var tooltip = hasBonds
                ? "Zmiana dobowa kryptowalut względem poprzedniego zamknięcia (rynek 24/7) oraz dzienny przyrost odsetek obligacji od wczoraj."
                : "Zmiana dobowa kryptowalut względem poprzedniego zamknięcia (rynek 24/7).";
            return new DayChangeInfo("dziś", "Dziś", tooltip, "Dziś w portfelu", "największe zmiany dnia");
        }

        return new DayChangeInfo("dziś", "Dziś",
            "Zmiana od poprzedniego kursu zamknięcia (brak pozycji z dziennym odniesieniem).",
            "Dziś w portfelu", "największe zmiany dnia");
    }

    public static (string Label, string Tooltip) ForInstrument(Instrument instrument, IAppClock clock) =>
        ForInstrument(instrument, clock.Today, utc => DateOnly.FromDateTime(clock.ToLocal(utc)));

    public static (string Label, string Tooltip) ForInstrument(Instrument instrument, DateOnly today, Func<DateTime, DateOnly> toLocalDate)
    {
        if (instrument.Type == InstrumentType.TreasuryBond)
        {
            return ("dziś", "Dzienny przyrost wartości obligacji względem wczoraj (narosłe odsetki).");
        }

        if (instrument.LastPrice is null || instrument.PreviousClose is null)
        {
            return ("dziś", "Brak dziennego odniesienia (walor bez kursu zamknięcia z poprzedniej sesji).");
        }

        if (instrument.Type == InstrumentType.Crypto)
        {
            return ("dziś", "Zmiana dobowa względem poprzedniego zamknięcia (rynek 24/7).");
        }

        if (instrument.LastPriceTimeUtc is { } ts)
        {
            var marketDate = toLocalDate(ts);
            var fullDate = marketDate.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
            if (marketDate < today)
            {
                return ($"sesja {marketDate.ToString("dd.MM", CultureInfo.InvariantCulture)}",
                    $"Zmiana z ostatniej sesji ({fullDate}) względem poprzedniego kursu zamknięcia.");
            }

            return ("dziś", $"Zmiana z dzisiejszej sesji ({fullDate}) względem poprzedniego kursu zamknięcia.");
        }

        return ("dziś", "Zmiana względem poprzedniego kursu zamknięcia.");
    }
}
