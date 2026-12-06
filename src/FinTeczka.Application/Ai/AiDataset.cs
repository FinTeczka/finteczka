using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Valuation;

namespace FinTeczka.Application.Ai;

/// <summary>Pozycja użytkownika w walorze - trafia do danych dla AI tylko wtedy, gdy użytkownik to zaznaczy. Bez nazw i numerów kont.</summary>
public sealed record AiPosition(
    decimal Quantity,
    decimal AveragePrice,
    decimal ValuePln,
    decimal CostPln,
    decimal WeightPercent,
    DateTime FirstPurchase,
    IReadOnlyList<string> AccountKinds);

/// <summary>Wejście zestawu danych: walor tak, jak widzi go użytkownik, jego historia notowań, wycena (spółki) i - na życzenie - pozycja.</summary>
internal sealed record AiDatasetInput(
    Instrument Instrument,
    IReadOnlyList<PricePoint> History,
    DateOnly Today,
    DateTime? QuoteTimeLocal,
    TargetPriceView? Valuation,
    CompanyFundamentals? Fundamentals,
    bool PositionRequested,
    AiPosition? Position,
    CompanyInsights? Insights = null);

/// <summary>
/// Zestaw danych o walorze dla modelu AI (JSON z polskimi nazwami pól): opis waloru, notowanie, stopy zwrotu, wskaźniki techniczne liczone
/// w aplikacji, notowania dzienne (ostatnie sesje), tygodniowe i miesięczne, wycena z ceny docelowej i wyniki kwartalne, a po zaznaczeniu
/// przez użytkownika - jego pozycja. Liczby zaokrąglone do sensownej dokładności, puste pola pominięte - mniej tokenów.
/// </summary>
internal static class AiDataset
{
    public const int DailySessions = 60;
    public const int WeeklyBars = 53;
    public const int MonthlyBars = 120;
    public const int Quarters = 8;

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions Indented = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true };

    /// <summary>JSON zestawu - polskie litery wprost (krócej niż sekwencje \u), wcięcia tylko do podglądu dla użytkownika.</summary>
    public static string ToJson(JsonObject data, bool indented = false) => data.ToJsonString(indented ? Indented : Compact);

    public static JsonObject Build(AiDatasetInput input)
    {
        var instrument = input.Instrument;
        var notes = new List<string>();
        var bars = input.History.OrderBy(p => p.Date)
            .Select(p => new IndicatorBar(p.Date, (double)p.Close, (double?)p.Open, (double?)p.High, (double?)p.Low, p.Volume))
            .ToList();

        // Kurs bieżący nowszy niż ostatnia sesja w historii - jako sesja dzisiejsza (wskaźniki na dziś, nie na wczoraj).
        if (instrument.LastPrice is { } live && live > 0 && input.QuoteTimeLocal is { } quoteTime
            && DateOnly.FromDateTime(quoteTime) is var quoteDay && (bars.Count == 0 || quoteDay > bars[^1].Date))
        {
            bars.Add(new IndicatorBar(quoteDay, (double)live, null, (double?)instrument.DayHigh, (double?)instrument.DayLow, instrument.Volume));
            notes.Add($"Ostatnia sesja ({Date(quoteDay)}) pochodzi z kursu bieżącego - może jeszcze trwać.");
        }

        var digits = PriceDigits(bars.Count > 0 ? bars[^1].Close : (double)(instrument.LastPrice ?? 0));
        var data = new JsonObject
        {
            ["data_analizy"] = Date(input.Today),
            ["walor"] = InstrumentInfo(instrument),
        };

        if (Quote(instrument, input.QuoteTimeLocal, digits) is { } quote)
        {
            data["notowanie"] = quote;
        }

        if (TechnicalIndicators.Snapshot(bars) is { } snapshot)
        {
            data["historia"] = History(bars);
            data["wskazniki_techniczne"] = Indicators(snapshot, digits);
            data["notowania_dzienne"] = Table(bars.Skip(Math.Max(0, bars.Count - DailySessions)), digits, Columns.Daily);
            data["notowania_tygodniowe"] = Table(TechnicalIndicators.Weekly(bars).TakeLast(WeeklyBars), digits, Columns.Weekly);
            data["notowania_miesieczne"] = Table(TechnicalIndicators.Monthly(bars).TakeLast(MonthlyBars), digits, Columns.Monthly);
        }
        else
        {
            notes.Add("Brak historii notowań w aplikacji - wskaźniki techniczne niedostępne.");
        }

        if (Valuation(input.Valuation, input.Fundamentals, digits) is { } valuation)
        {
            data["wycena"] = valuation;
        }
        else if (instrument.Type == InstrumentType.Stock && input.Insights is null)
        {
            notes.Add("Brak prognoz i wyników spółki w aplikacji (pobierane po podaniu klucza Alpha Vantage albo Eulerpool przez administratora).");
        }

        if (EulerpoolSection(input.Insights) is { } insightsJson)
        {
            data["fundamenty_eulerpool"] = insightsJson;
        }

        if (input.PositionRequested)
        {
            data["pozycja_uzytkownika"] = input.Position is { } position
                ? Position(position, digits, instrument.Currency)
                : "Użytkownik nie ma tego waloru w portfelu.";
        }

        if (notes.Count > 0)
        {
            data["uwagi"] = Strings(notes);
        }

        return data;
    }

    // ---------------------------------------------------------------- sekcje

    private static JsonObject InstrumentInfo(Instrument i)
    {
        var o = new JsonObject { ["symbol"] = i.Symbol, ["nazwa"] = i.Name, ["typ"] = i.TypeName, ["waluta"] = i.Currency };
        Put(o, "isin", i.Isin);
        Put(o, "gielda", i.Exchange);
        Put(o, "symbol_notowan", i.QuoteSymbol);
        Put(o, "kraj", i.Country);
        Put(o, "sektor", i.Sector);
        Put(o, "strona_www", i.Website);
        return o;
    }

    private static JsonObject? Quote(Instrument i, DateTime? timeLocal, int digits)
    {
        if (i.LastPrice is not { } last)
        {
            return null;
        }

        var o = new JsonObject { ["kurs"] = R(last, digits) };
        Put(o, "czas_notowania_pl", timeLocal?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        Put(o, "poprzednie_zamkniecie", R(i.PreviousClose, digits));
        Put(o, "zmiana_dzienna_proc", R(i.DayChangePercent, 2));
        Put(o, "maksimum_dnia", R(i.DayHigh, digits));
        Put(o, "minimum_dnia", R(i.DayLow, digits));
        Put(o, "wolumen", i.Volume);
        if (i.HasCurrentExtendedPrice)
        {
            Put(o, "kurs_poza_sesja", R(i.ExtendedPrice, digits));
            Put(o, "zmiana_poza_sesja_proc", R(i.ExtendedChangePercent, 2));
        }

        return o;
    }

    private static JsonObject History(List<IndicatorBar> bars)
    {
        var last = bars[^1].Date;
        var returns = new JsonObject();
        void Return(string key, DateOnly since) => Put(returns, key, Percent(TechnicalIndicators.ChangeSince(bars, since)));
        Return("1_tydzien", last.AddDays(-7));
        Return("1_miesiac", last.AddMonths(-1));
        Return("3_miesiace", last.AddMonths(-3));
        Return("6_miesiecy", last.AddMonths(-6));
        Return("od_poczatku_roku", new DateOnly(last.Year - 1, 12, 31));
        Return("1_rok", last.AddYears(-1));
        Return("3_lata", last.AddYears(-3));
        Return("5_lat", last.AddYears(-5));
        Return("10_lat", last.AddYears(-10));
        return new JsonObject
        {
            ["od"] = Date(bars[0].Date),
            ["do"] = Date(last),
            ["sesji"] = bars.Count,
            ["stopy_zwrotu_proc"] = returns,
        };
    }

    private static JsonObject Indicators(TechnicalSnapshot s, int digits)
    {
        var o = new JsonObject();
        Put(o, "sma20", R(s.Sma20, digits));
        Put(o, "sma50", R(s.Sma50, digits));
        Put(o, "sma200", R(s.Sma200, digits));
        Put(o, "ema12", R(s.Ema12, digits));
        Put(o, "ema26", R(s.Ema26, digits));
        Put(o, "kurs_wzgledem_sma50_proc", Percent(Relative(s.Close, s.Sma50)));
        Put(o, "kurs_wzgledem_sma200_proc", Percent(Relative(s.Close, s.Sma200)));
        Put(o, "rsi14", R(s.Rsi14, 1));
        if (s.Macd is { } macd)
        {
            var small = Math.Min(digits + 2, 8);
            Put(o, "macd", R(macd.Macd, small));
            Put(o, "macd_sygnal", R(macd.Signal, small));
            Put(o, "macd_histogram", R(macd.Histogram, small));
        }

        if (s.Bollinger is { } bands)
        {
            Put(o, "bollinger_gorna", R(bands.Upper, digits));
            Put(o, "bollinger_srodek", R(bands.Middle, digits));
            Put(o, "bollinger_dolna", R(bands.Lower, digits));
            Put(o, "bollinger_szerokosc_proc", Percent(bands.Width));
            Put(o, "bollinger_polozenie_kursu_proc", R(bands.PercentB(s.Close) * 100, 1));
        }

        Put(o, "atr14", R(s.Atr14, digits));
        Put(o, "atr14_proc_kursu", Percent(s.Atr14 / s.Close));
        Put(o, "maksimum_52_tyg", R(s.High52Weeks, digits));
        Put(o, "minimum_52_tyg", R(s.Low52Weeks, digits));
        Put(o, "odleglosc_od_maksimum_52_tyg_proc", Percent(Relative(s.Close, s.High52Weeks)));
        Put(o, "odleglosc_od_minimum_52_tyg_proc", Percent(Relative(s.Close, s.Low52Weeks)));
        Put(o, "zmiennosc_roczna_proc", R(s.Volatility * 100, 1));
        Put(o, "najwieksze_obsuniecie_1_rok_proc", R(s.MaxDrawdown1Year * 100, 1));
        Put(o, "sredni_wolumen_20_sesji", R(s.AverageVolume20, 0));
        Put(o, "wolumen_ostatniej_sesji", s.LastVolume);
        if (s.LastCross is { } cross)
        {
            o["ostatnie_przeciecie_sma50_sma200"] = new JsonObject
            {
                ["data"] = Date(cross.Date),
                ["rodzaj"] = cross.Golden ? "złoty krzyż (SMA50 przebiła SMA200 od dołu)" : "krzyż śmierci (SMA50 przebiła SMA200 od góry)",
            };
        }

        return o;
    }

    private enum Columns
    {
        Daily,
        Weekly,
        Monthly,
    }

    /// <summary>Notowania jako tabela: nazwy kolumn raz, wiersze jako listy wartości (dużo krócej niż obiekt na każdą sesję).</summary>
    private static JsonObject Table(IEnumerable<IndicatorBar> rows, int digits, Columns columns)
    {
        string[] names = columns switch
        {
            Columns.Daily => ["data", "otwarcie", "maksimum", "minimum", "zamkniecie", "wolumen"],
            Columns.Weekly => ["koniec_tygodnia", "zamkniecie", "maksimum", "minimum"],
            _ => ["miesiac", "zamkniecie"],
        };

        var table = new JsonArray();
        foreach (var bar in rows)
        {
            table.Add(columns switch
            {
                Columns.Daily => new JsonArray(Date(bar.Date), R(bar.Open, digits), R(bar.High, digits), R(bar.Low, digits), R(bar.Close, digits), bar.Volume),
                Columns.Weekly => new JsonArray(Date(bar.Date), R(bar.Close, digits), R(bar.HighOrClose, digits), R(bar.LowOrClose, digits)),
                _ => new JsonArray(bar.Date.ToString("yyyy-MM", CultureInfo.InvariantCulture), R(bar.Close, digits)),
            });
        }

        return new JsonObject { ["kolumny"] = Strings(names), ["wiersze"] = table };
    }

    private static JsonObject? Valuation(TargetPriceView? view, CompanyFundamentals? company, int digits)
    {
        if (view is null || (view.DataStatus != ValuationDataStatus.Ready && view.Result.Conservative is null))
        {
            return null;
        }

        var o = new JsonObject();
        Put(o, "zrodlo_danych", view.Source);
        Put(o, "dane_pobrane", view.FetchedAtUtc is { } fetched ? Date(DateOnly.FromDateTime(fetched)) : null);
        if (view.HasAssumption)
        {
            o["zalozenia_wpisane_przez_uzytkownika"] = true;
        }

        Put(o, "prognoza_eps_12m", R(view.Input(ValuationInputKind.Eps).Value, 4));
        Put(o, "prognoza_przychodu_na_akcje_12m", R(view.Input(ValuationInputKind.RevenuePerShare).Value, 4));
        Put(o, "pe_obecne_forward", R(view.CurrentPe?.Value, 2));
        Put(o, "pe_percentyl_w_historii_proc", R(view.CurrentPe?.Rank * 100, 0));
        Put(o, "ps_obecne_forward", R(view.CurrentPs?.Value, 2));
        Put(o, "ps_percentyl_w_historii_proc", R(view.CurrentPs?.Rank * 100, 0));
        Multiple(o, "pe", view.Analysis?.Pe);
        Multiple(o, "ps", view.Analysis?.Ps);
        Put(o, "okres_historii_mnoznikow_lat", view.HistoryYears);
        Put(o, "cena_docelowa_12m_konserwatywna", R(view.Result.Conservative, digits));
        Put(o, "cena_docelowa_12m_optymistyczna", R(view.Result.Optimistic, digits));
        Put(o, "cena_ostrzegawcza", R(view.Result.WarningPrice, digits));
        Put(o, "sredni_cel_analitykow", R(view.AnalystTarget, digits));

        if (view.Analysis is { } analysis)
        {
            Put(o, "ostatni_raport", analysis.LastReported is { } reported ? Date(reported) : null);
            if (analysis.Warnings.ToList() is { Count: > 0 } warnings)
            {
                o["ostrzezenia_metody"] = Strings(warnings);
            }

            if (analysis.YearEstimates.Count > 0)
            {
                var estimates = new JsonArray();
                foreach (var e in analysis.YearEstimates.OrderBy(e => e.FiscalEnd))
                {
                    var item = new JsonObject { ["koniec_roku_obrotowego"] = Date(e.FiscalEnd) };
                    Put(item, "eps", R(e.Eps, 4));
                    Put(item, "przychody", R(e.Revenue, 0));
                    Put(item, "liczba_analitykow", e.EpsAnalysts);
                    estimates.Add(item);
                }

                o["prognozy_roczne"] = estimates;
            }
        }

        if (company?.Quarters.Where(q => q.Eps is not null || q.Revenue is not null).OrderByDescending(q => q.FiscalEnd).Take(Quarters).ToList() is { Count: > 0 } quarters)
        {
            var list = new JsonArray();
            foreach (var q in quarters)
            {
                var item = new JsonObject { ["koniec_kwartalu"] = Date(q.FiscalEnd) };
                Put(item, "data_raportu", q.ReportedDate is { } date ? Date(date) : null);
                Put(item, "eps", R(q.Eps, 4));
                Put(item, "przychody", R(q.Revenue, 0));
                list.Add(item);
            }

            o["wyniki_kwartalne"] = list;
        }

        return o;
    }

    private static void Multiple(JsonObject o, string prefix, MultipleStats? stats)
    {
        if (stats is null)
        {
            return;
        }

        Put(o, $"{prefix}_historia_mediana", R(stats.Median, 2));
        Put(o, $"{prefix}_historia_dobre_czasy_p90", R(stats.High, 2));
        Put(o, $"{prefix}_historia_zle_czasy_p10", R(stats.Low, 2));
        Put(o, $"{prefix}_linia_trendu_dzis", R(stats.TrendNow, 2));
    }

    private static JsonObject Position(AiPosition p, int digits, string currency)
    {
        var o = new JsonObject
        {
            ["ilosc"] = R(p.Quantity, 6),
            ["srednia_cena_zakupu"] = R(p.AveragePrice, digits),
            ["waluta_ceny"] = currency,
            ["wartosc_pln"] = R(p.ValuePln, 2),
            ["koszt_zakupu_pln"] = R(p.CostPln, 2),
            ["wynik_niezrealizowany_pln"] = R(p.ValuePln - p.CostPln, 2),
            ["udzial_w_portfelu_proc"] = R(p.WeightPercent, 2),
            ["pierwszy_zakup"] = Date(DateOnly.FromDateTime(p.FirstPurchase)),
            ["rodzaje_kont"] = Strings(p.AccountKinds),
        };
        if (p.CostPln != 0)
        {
            o["wynik_proc"] = R((p.ValuePln - p.CostPln) / p.CostPln * 100, 2);
        }

        return o;
    }

    // ---------------------------------------------------------------- pomocnicze

    /// <summary>Miejsca po przecinku dla cen: drogie walory - 2, typowe - 3, groszowe - 6.</summary>
    private static int PriceDigits(double price) => price >= 100 ? 2 : price >= 1 ? 3 : 6;

    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static double? Relative(double value, double? basis) => basis is > 0 ? value / basis.Value - 1 : null;

    private static double? Percent(double? fraction) => R(fraction * 100, 2);

    private static double? R(double? value, int digits) => value is { } v && double.IsFinite(v) ? Math.Round(v, Math.Clamp(digits, 0, 15)) : null;

    /// <summary>Zaokrąglenie bez końcowych zer (12,500000 → 12,5) - krócej w JSON.</summary>
    private static decimal? R(decimal? value, int digits) =>
        value is { } v ? Math.Round(v, Math.Clamp(digits, 0, 28)) / 1.0000000000000000000000000000m : null;

    private static JsonObject? EulerpoolSection(CompanyInsights? insights)
    {
        if (insights is not { HasAnyData: true })
        {
            return null;
        }

        var o = new JsonObject();
        if (insights.Overview is { } ov)
        {
            var ovObj = new JsonObject();
            Put(ovObj, "waluta", ov.Currency);
            Put(ovObj, "pe", ov.Pe);
            Put(ovObj, "ps", ov.Ps);
            Put(ovObj, "stopa_dywidendy_proc", ov.DividendYieldPercent);
            Put(ovObj, "kapitalizacja_mln", ov.MarketCap);
            Put(ovObj, "min_52_tyg", ov.Week52Low);
            Put(ovObj, "max_52_tyg", ov.Week52High);
            Put(ovObj, "fair_value_dochodowe", ov.FairValueIncome);
            Put(ovObj, "fair_value_przychodowe", ov.FairValueRevenue);
            Put(ovObj, "branza", ov.Industry);
            if (ovObj.Count > 0) o["przeglad"] = ovObj;
        }

        if (insights.Aaqs is { } aaqs)
        {
            var a = new JsonObject { ["wynik_0_10"] = aaqs.Score };
            Put(a, "wzrost_przychodow_10l_proc", aaqs.RevenueGrowth10Y);
            Put(a, "wzrost_przychodow_3l_proc", aaqs.RevenueGrowth3Y);
            Put(a, "wzrost_ebit_10l_proc", aaqs.EbitGrowth10Y);
            Put(a, "wzrost_ebit_3l_proc", aaqs.EbitGrowth3Y);
            Put(a, "ciaglosc_zyskow_10l", aaqs.ProfitContinuity10Y);
            Put(a, "maks_spadek_ebit_10l_proc", aaqs.EbitMaxDrawdown10Y);
            Put(a, "dlug_netto_do_ebit", aaqs.NetDebtToEbit);
            Put(a, "roe_proc", aaqs.ReturnOnEquity);
            Put(a, "roce_proc", aaqs.Roce);
            Put(a, "oczekiwany_zwrot_proc", aaqs.ExpectedReturn);
            o["jakosc_aaqs"] = a;
        }

        if (insights.Rating is { } rat)
        {
            var r = new JsonObject { ["ocena"] = rat.Grade };
            Put(r, "pe_1_5", rat.PeScore);
            Put(r, "pb_1_5", rat.PbScore);
            Put(r, "dlug_do_kapitalu_1_5", rat.DebtToEquityScore);
            Put(r, "roe_1_5", rat.RoeScore);
            Put(r, "roa_1_5", rat.RoaScore);
            Put(r, "dcf_1_5", rat.DcfScore);
            o["rating"] = r;
        }

        if (insights.Ratios is { } ratios)
        {
            var rt = new JsonObject();
            Put(rt, "marza_brutto_ttm_proc", ratios.GrossMargin);
            Put(rt, "marza_ebit_ttm_proc", ratios.EbitMargin);
            Put(rt, "marza_ebitda_ttm_proc", ratios.EbitdaMargin);
            Put(rt, "marza_netto_ttm_proc", ratios.NetMargin);
            Put(rt, "plynnosc_biezaca", ratios.CurrentRatio);
            Put(rt, "plynnosc_szybka", ratios.QuickRatio);
            Put(rt, "gotowka_na_akcje", ratios.CashPerShare);
            Put(rt, "fcf_na_akcje", ratios.FreeCashFlowPerShare);
            if (rt.Count > 0) o["wskazniki_ttm"] = rt;
        }

        if (insights.Annuals.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var row in insights.Annuals.TakeLast(6))
            {
                var item = new JsonObject { ["rok"] = row.Year };
                Put(item, "przychody", row.Revenue);
                Put(item, "ebit", row.Ebit);
                Put(item, "zysk_netto", row.NetIncome);
                Put(item, "fcf", row.FreeCashFlow);
                Put(item, "eps", row.DilutedEps);
                Put(item, "gotowka", row.Cash);
                Put(item, "kapital_wlasny", row.Equity);
                Put(item, "dlug", row.TotalDebt);
                arr.Add(item);
            }

            o["finanse_roczne"] = arr;
        }

        if (insights.Surprises.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var s in insights.Surprises.Take(4))
            {
                var item = new JsonObject { ["data"] = Date(s.Date) };
                Put(item, "eps_prognoza", s.EpsEstimate);
                Put(item, "eps_wynik", s.EpsActual);
                Put(item, "zaskoczenie_proc", s.SurprisePercent);
                arr.Add(item);
            }

            o["zaskoczenia_eps"] = arr;
        }

        return o.Count > 0 ? o : null;
    }

    private static JsonArray Strings(IEnumerable<string> items) => new(items.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());

    private static void Put(JsonObject o, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            o[key] = value;
        }
    }

    private static void Put(JsonObject o, string key, double? value)
    {
        if (value is { } v && double.IsFinite(v))
        {
            o[key] = v;
        }
    }

    private static void Put(JsonObject o, string key, decimal? value)
    {
        if (value is { } v)
        {
            o[key] = v;
        }
    }

    private static void Put(JsonObject o, string key, long? value)
    {
        if (value is { } v)
        {
            o[key] = v;
        }
    }

    private static void Put(JsonObject o, string key, int? value)
    {
        if (value is { } v)
        {
            o[key] = v;
        }
    }
}
