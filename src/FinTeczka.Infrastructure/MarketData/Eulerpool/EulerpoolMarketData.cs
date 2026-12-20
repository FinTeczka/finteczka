using System.Globalization;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Valuation;
using FinTeczka.Infrastructure.MarketData.Funds;

namespace FinTeczka.Infrastructure.MarketData.Eulerpool;

/// <summary>
/// Eulerpool jako zapasowe źródło po Yahoo (darmowy klucz: notowania z końca dnia i opóźnione, limit miesięczny). Akcje spoza USA z przyrostkiem
/// giełdy (np. PKN.WA) w walucie bez jednostki podrzędnej - paczkami po <see cref="LatestBatchSize"/> symboli (<c>market/quotes/latest</c>: jedna
/// paczka to jedno zapytanie w limicie, a kurs GPW jest w niej o cykl migawek świeższy niż na liście giełd - pomiar 17.11.2026); pozostałe akcje
/// i te, których paczka nie dała, po ISIN: notowania ze wszystkich giełd waloru (<c>market/quotes/exchanges</c>) - wybierane to w walucie waloru,
/// najchętniej z giełdy jego symbolu (USA i London z pensami tylko tak - paczka podaje tam ceny bez waluty albo nieprawdziwe);
/// historia (<c>equity/quotes</c>, same zamknięcia), dywidendy, podziały i profil po ISIN, terminy wyników po symbolu w stylu Yahoo
/// (<c>calendar/earnings-by-symbol</c>, np. CDR.WA). ETF-y Eulerpool notuje tylko z jednej, „głównej” giełdy (np. VWCE - Londyn, z błędem
/// jednostek), więc kurs ETF-u jest brany tylko wtedy, gdy główny symbol z profilu ETF-u to symbol notowań waloru. Kryptowaluty (symbol
/// jak w Yahoo, np. BTC-EUR): bieżąca cena z notowań z ciągu dnia (<c>crypto-extended/intraday</c>, w USD), w innej walucie przeliczona
/// kursami BTC do walut (<c>crypto-extended/btc-exchange-rates</c>, pamiętane godzinę); historia (<c>crypto/quotes</c>) tylko dla par z USD
/// - historycznych kursów walut źródło nie podaje. Świece z Binance (<c>crypto-extended/candles</c>) są nieaktualne, a pary bez USDT puste.
/// Opcje z USA: łańcuch opcji waloru bazowego na termin (<c>market/options/{ticker}?expiration=RRRR-MM-DD</c>) - jedno zapytanie na walor bazowy
/// i termin, kontrakt dopasowany po rodzaju, cenie wykonania i terminie (<see cref="ParseOptionChain"/>); historii opcji źródło nie podaje.
/// Indeksów i walut nie pyta. Walor jest pytany o notowanie najwyżej raz na <see cref="QuoteInterval"/>, a profil i główny symbol ETF-u
/// pamiętane są dłużej - darmowy klucz ma miesięczny limit.
/// </summary>
public sealed class EulerpoolMarketData(EulerpoolClient client, FundSourceCache cache, IAppClock clock) : IBackupMarketData
{
    /// <summary>Walor pytany o bieżące notowanie najwyżej raz na tyle (darmowy klucz ma notowania z końca dnia i limit 1 000 zapytań/mc).</summary>
    public static readonly TimeSpan QuoteInterval = TimeSpan.FromHours(4);
    /// <summary>Walor nieznany Eulerpool (404 / inna giełda główna) albo z zamrożonym kursem sprzed > 30 dni nie jest pytany przez tydzień.</summary>
    public static readonly TimeSpan NotFoundQuoteInterval = TimeSpan.FromDays(7);
    /// <summary>Zapasowe wydarzenia (wyniki, dywidendy) oraz konsensus analityków: 24 h gdy źródło ma dane, 7 dni gdy zwróciło 404 / brak.</summary>
    public static readonly TimeSpan EventsInterval = TimeSpan.FromHours(24);
    public static readonly TimeSpan NotFoundEventsInterval = TimeSpan.FromDays(7);
    public static readonly TimeSpan AnalystTargetInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan FrozenQuoteAge = TimeSpan.FromDays(30);
    private static readonly TimeSpan ProfileLifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan EtfSymbolLifetime = TimeSpan.FromDays(7);
    private static readonly TimeSpan CryptoRatesLifetime = TimeSpan.FromHours(1);
    /// <summary>Najwięcej symboli w jednej paczce notowań (darmowy klucz: 10; Builder: 50).</summary>
    public const int LatestBatchSize = 10;
    /// <summary>Tyle lat historii dywidend trafia do wydarzeń spółki (jak ze źródła podstawowego).</summary>
    private const int DividendYears = 6;

    public string Name => EulerpoolClient.Provider;

    public long NetworkCalls => client.NetworkCalls;

    public Task<bool> IsEnabledAsync(CancellationToken ct = default) => client.IsEnabledAsync(ct);

    /// <summary>Stan giełd (<c>market/market-status</c>) - najtańsze zapytanie, które wymaga ważnego klucza (omija lokalną blokadę, żeby zsynchronizować licznik z API).</summary>
    public async Task CheckAsync(CancellationToken ct = default)
    {
        if (!await client.IsEnabledAsync(ct))
        {
            throw new InvalidOperationException("Klucz Eulerpool nie jest zapisany.");
        }

        _ = await client.GetAsync("market/market-status", ignoreLocalQuota: true, ct) ?? throw new HttpRequestException("Eulerpool: brak odpowiedzi na zapytanie próbne.");
    }

    private static bool HasIsin(Instrument instrument) => instrument.Isin is { Length: 12 } && !string.IsNullOrWhiteSpace(instrument.QuoteSymbol);

    private static string Id(Instrument instrument) => Uri.EscapeDataString(instrument.Isin!.Trim().ToUpperInvariant());

    // --- Bieżące notowania ---

    public async Task<IReadOnlyDictionary<Guid, QuoteResult>> GetQuotesAsync(IReadOnlyList<Instrument> instruments,
        IReadOnlyDictionary<Guid, decimal>? references = null, CancellationToken ct = default)
    {
        var result = new Dictionary<Guid, QuoteResult>();
        if (!await client.IsEnabledAsync(ct))
        {
            return result;
        }

        Exception? failure = null;
        var serviceDown = false;
        static string Mark(Instrument instrument) => $"eulerpool:quote:{instrument.Id}";
        var now = clock.UtcNow;
        var asked = instruments.Where(i => !i.IsLikelyDelisted(now)
                                           && (i.Type is InstrumentType.Stock or InstrumentType.Etf && HasIsin(i) || CryptoPair(i) is not null || IsUsOption(i)))
            .Where(i => cache.TryMark(Mark(i), QuoteInterval)).ToList();
        void UnmarkUnanswered()
        {
            foreach (var instrument in asked.Where(i => !result.ContainsKey(i.Id)))
            {
                cache.Unmark(Mark(instrument)); // wyczerpany limit albo odrzucony klucz - walory nie czekają doby na kolejną próbę
            }
        }

        foreach (var batch in asked.Where(InLatestBatch).Chunk(LatestBatchSize))
        {
            try
            {
                foreach (var (id, quote) in await LatestAsync(batch, ct))
                {
                    result[id] = quote;
                    if (quote.MarketTimeUtc is { } qt && now - qt > FrozenQuoteAge)
                    {
                        var inst = batch.FirstOrDefault(i => i.Id == id);
                        if (inst is not null)
                        {
                            cache.Unmark(Mark(inst));
                            cache.TryMark(Mark(inst), NotFoundQuoteInterval);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not (ApiQuotaExhaustedException or ApiKeyRejectedException) && !ct.IsCancellationRequested)
            {
                failure ??= ex; // walory paczki - pojedynczo niżej
                if (serviceDown = IsServiceDown(ex))
                {
                    break;
                }
            }
            catch
            {
                UnmarkUnanswered();
                throw;
            }
        }

        // Opcje: łańcuch na walor bazowy i termin - wszystkie kontrakty tego terminu jednym zapytaniem.
        foreach (var chain in asked.Where(IsUsOption).GroupBy(i => (Underlying: ChainTicker(i.Option!), i.Option!.Expiry)))
        {
            if (serviceDown)
            {
                break;
            }

            try
            {
                if (await client.GetAsync($"market/options/{Uri.EscapeDataString(chain.Key.Underlying)}?expiration={chain.Key.Expiry:yyyy-MM-dd}", ct) is { } json)
                {
                    foreach (var (id, quote) in ParseOptionChain(json, chain.ToList()))
                    {
                        result[id] = quote;
                    }
                }
            }
            catch (Exception ex) when (ex is not (ApiQuotaExhaustedException or ApiKeyRejectedException) && !ct.IsCancellationRequested)
            {
                foreach (var option in chain)
                {
                    cache.Unmark(Mark(option));
                }

                failure ??= ex;
                serviceDown = IsServiceDown(ex);
            }
            catch
            {
                UnmarkUnanswered();
                throw;
            }
        }

        if (serviceDown)
        {
            UnmarkUnanswered(); // usługa nie odpowiada - opcje (i walory niżej) bez czekania doby na kolejną próbę
        }

        foreach (var instrument in asked.Where(i => !result.ContainsKey(i.Id) && !IsUsOption(i)))
        {
            if (serviceDown)
            {
                UnmarkUnanswered(); // usługa nie odpowiada - kolejne zapytania w tym przebiegu też by nie przeszły (a każde liczy się do limitu)
                break;
            }

            try
            {
                var quote = instrument.Type switch
                {
                    InstrumentType.Crypto => await CryptoQuoteAsync(instrument, ct),
                    InstrumentType.Etf => await EtfQuoteAsync(instrument, ct),
                    _ => await StockQuoteAsync(instrument, references?.GetValueOrDefault(instrument.Id) ?? instrument.LastPrice, ct),
                };
                if (quote is not null)
                {
                    result[instrument.Id] = quote;
                    if (quote.MarketTimeUtc is { } qt && now - qt > FrozenQuoteAge)
                    {
                        cache.Unmark(Mark(instrument));
                        cache.TryMark(Mark(instrument), NotFoundQuoteInterval);
                    }
                }
                else
                {
                    // Walor nieznany (404 / inna giełda główna ETF-u) - nie pytamy go codziennie, dopiero za tydzień.
                    cache.Unmark(Mark(instrument));
                    cache.TryMark(Mark(instrument), NotFoundQuoteInterval);
                }
            }
            catch (Exception ex) when (ex is not (ApiQuotaExhaustedException or ApiKeyRejectedException) && !ct.IsCancellationRequested)
            {
                // Błąd jednego waloru (np. 500 na jego ISIN) nie przerywa pozostałych; bez żadnego notowania - błąd całego zapytania.
                cache.Unmark(Mark(instrument)); // walor nie jest winny - kolejna próba bez czekania doby
                failure ??= ex;
                serviceDown = IsServiceDown(ex);
            }
            catch
            {
                UnmarkUnanswered();
                throw; // wyczerpany limit albo odrzucony klucz - dotyczy wszystkich walorów
            }
        }

        if (failure is not null && result.Count == 0)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }

        return result;
    }

    /// <summary>
    /// Błąd całej usługi, a nie jednego waloru: brak połączenia, przekroczony czas, 429 i 502-504. Błąd konkretnego waloru (np. 500 na jego ISIN)
    /// nie przerywa pozostałych.
    /// </summary>
    internal static bool IsServiceDown(Exception ex) =>
        ex is TaskCanceledException or TimeoutException
        || ex is HttpRequestException { StatusCode: null or System.Net.HttpStatusCode.TooManyRequests or System.Net.HttpStatusCode.BadGateway
            or System.Net.HttpStatusCode.ServiceUnavailable or System.Net.HttpStatusCode.GatewayTimeout };

    /// <summary>Opcja z USA (łańcuchy opcji Eulerpool są z CBOE) przed terminem - po terminie nie ma notowań.</summary>
    private bool IsUsOption(Instrument instrument) =>
        instrument.Option is { } option && !option.IsExpired(clock.Today) && Currencies.Normalize(instrument.Currency) == Currencies.Usd;

    /// <summary>Ticker waloru bazowego w zapytaniu o łańcuch opcji: „BRK B” z raportu IB → „BRK.B”.</summary>
    private static string ChainTicker(OptionContract option) => option.Underlying.Trim().Replace(' ', '.').Replace('-', '.').ToUpperInvariant();

    /// <summary>
    /// Łańcuch opcji na termin (<c>{"ticker", "asOf", "expirations": [{"expiration_date", "calls": […], "puts": […]}]}</c>, kontrakt: <c>option_symbol</c>
    /// w zapisie OCC, <c>bid</c>, <c>ask</c>, <c>last_price</c>, <c>prev_close</c>, <c>high</c>, <c>low</c>, <c>volume</c>, <c>last_trade_time</c>) dla opcji
    /// z łańcucha: kontrakt dopasowany po rodzaju, cenie wykonania i terminie z symbolu OCC (symbol waloru bazowego bywa zapisany inaczej, np. BRKB).
    /// Kurs - środek między ceną kupna i sprzedaży (jak wycena brokera; ostatnia transakcja rzadko handlowanej opcji bywa sprzed dni), bez nich - ostatnia
    /// transakcja. Kontrakt bez ceny - pominięty.
    /// </summary>
    public static Dictionary<Guid, QuoteResult> ParseOptionChain(byte[] json, IReadOnlyList<Instrument> options)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("expirations", out var expirations) || expirations.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("brak listy terminów w łańcuchu opcji");
        }

        var asOf = EulerpoolClient.Date(root, "asOf");
        var contracts = new Dictionary<(OptionRight, decimal, DateOnly), JsonElement>();
        foreach (var expiration in expirations.EnumerateArray())
        {
            foreach (var side in new[] { "calls", "puts" })
            {
                if (!expiration.TryGetProperty(side, out var list) || list.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var row in list.EnumerateArray())
                {
                    if (row.TryGetProperty("option_symbol", out var symbol) && symbol.ValueKind == JsonValueKind.String
                        && OptionContract.TryParseOcc(symbol.GetString(), OptionContract.DefaultMultiplier, out var contract))
                    {
                        contracts.TryAdd((contract.Right, contract.Strike, contract.Expiry), row);
                    }
                }
            }
        }

        var result = new Dictionary<Guid, QuoteResult>();
        foreach (var instrument in options)
        {
            if (instrument.Option is not { } option || !contracts.TryGetValue((option.Right, option.Strike, option.Expiry), out var row))
            {
                continue;
            }

            var bid = EulerpoolClient.Number(row, "bid");
            var ask = EulerpoolClient.Number(row, "ask");
            var last = EulerpoolClient.Number(row, "last_price");
            var quoted = bid is > 0 && ask is > 0 && ask >= bid;
            var price = quoted ? (bid!.Value + ask!.Value) / 2 : last;
            if (price is not > 0)
            {
                continue;
            }

            // Środek kupna i sprzedaży jest z chwili łańcucha (asOf) - ostatnia transakcja rzadko handlowanej opcji bywa sprzed dni, a starszy czas
            // przegrałby z zapisanym kursem; sama ostatnia transakcja - z jej czasem.
            var tradedAt = EulerpoolClient.Time(row, "last_trade_time");
            var chainAt = asOf?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            var at = quoted && chainAt is { } chain && (tradedAt is not { } traded || traded < chain) ? chain : tradedAt ?? chainAt;

            var volume = EulerpoolClient.Number(row, "volume");
            result[instrument.Id] = new QuoteResult(option.OccSymbol, Math.Round(price.Value, 4),
                EulerpoolClient.Number(row, "prev_close") is > 0 and var previous ? Math.Round(previous, 4) : null,
                EulerpoolClient.Number(row, "high") is > 0 and var high ? high : null,
                EulerpoolClient.Number(row, "low") is > 0 and var low ? low : null,
                volume is >= 0 ? (long)volume.Value : null,
                Currencies.Normalize(instrument.Currency), at, null, "CBOE", null);
        }

        return result;
    }

    /// <summary>
    /// Akcja do paczki <c>market/quotes/latest</c>: przyrostek giełdy znanej Eulerpool (spoza USA) i waluta bez jednostki podrzędnej - paczka
    /// nie podaje waluty, a dla USA (bez przyrostka) i Londynu (pensy albo funty) jej ceny bywają nieprawdziwe.
    /// </summary>
    private static bool InLatestBatch(Instrument instrument) =>
        instrument.Type == InstrumentType.Stock && instrument.QuoteSymbol is { } symbol && symbol.Contains('.') && VenuesOf(symbol).Length > 0
        && Currencies.MinorUnitDivisor(instrument.Currency) is null;

    /// <summary>Jedna paczka do <see cref="LatestBatchSize"/> symboli - jedno zapytanie w limicie.</summary>
    private async Task<Dictionary<Guid, QuoteResult>> LatestAsync(IReadOnlyList<Instrument> batch, CancellationToken ct)
    {
        var symbols = string.Join(',', batch.Select(i => Uri.EscapeDataString(i.QuoteSymbol!.Trim().ToUpperInvariant())).Distinct());
        return await client.GetAsync($"market/quotes/latest?stocks={symbols}", ct) is { } json ? ParseLatest(json, batch) : [];
    }

    /// <summary>
    /// Odpowiedź paczki (<c>{"PKN.WA": {"price": 131.72, "timestamp": …}, …}</c>) dla walorów paczki - po symbolu notowań, w walucie waloru (paczka
    /// jej nie podaje, więc trafiają tu tylko walory z <see cref="InLatestBatch"/>); walor bez ceny w odpowiedzi - pominięty.
    /// </summary>
    public static Dictionary<Guid, QuoteResult> ParseLatest(byte[] json, IReadOnlyList<Instrument> batch)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("odpowiedź paczki notowań nie jest obiektem");
        }

        var rows = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            rows.TryAdd(property.Name.Trim(), property.Value);
        }

        var result = new Dictionary<Guid, QuoteResult>();
        foreach (var instrument in batch)
        {
            var symbol = instrument.QuoteSymbol!.Trim();
            if (rows.TryGetValue(symbol, out var row) && EulerpoolClient.Number(row, "price") is > 0 and var price)
            {
                result[instrument.Id] = new QuoteResult(symbol, Math.Round(price, 6), null, null, null, null, Currencies.Normalize(instrument.Currency),
                    EulerpoolClient.Time(row, "timestamp"), null, VenuesOf(symbol)[0], null);
            }
        }

        return result;
    }

    private async Task<QuoteResult?> StockQuoteAsync(Instrument instrument, decimal? reference, CancellationToken ct) =>
        await client.GetAsync($"market/quotes/exchanges/{Id(instrument)}", ct) is { } json
            ? PickListing(json, instrument.QuoteSymbol!, instrument.Currency, reference)
            : null;

    private async Task<QuoteResult?> EtfQuoteAsync(Instrument instrument, CancellationToken ct)
    {
        if (!await IsMainEtfListingAsync(instrument, ct))
        {
            return null;
        }

        var bars = await EtfBarsAsync(instrument, clock.Today.AddDays(-14), clock.Today, ct);
        return bars.Count == 0
            ? null
            : new QuoteResult(instrument.QuoteSymbol!, bars[^1].Close, bars.Count > 1 ? bars[^2].Close : null, null, null, null, instrument.Currency,
                bars[^1].Date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), null, null, null);
    }

    /// <summary>
    /// Notowanie waloru z listy giełd (<c>{"primary": "Warsaw", "exchanges": [{"exchange", "currency", "bid", "ask", "timestamp"}]}</c>):
    /// tylko w walucie waloru; najchętniej z giełdy jego symbolu (przyrostek jak w Yahoo, np. .WA - Warszawa), potem z giełdy głównej, potem
    /// najświeższe. Cena - środek między kupnem a sprzedażą (albo ta, która jest). Null - żadna giełda nie notuje w walucie waloru.
    /// Walor w walucie z jednostką podrzędną (funt, rand, szekel) dostaje kwotę każdego notowania w tej walucie - oznaczonego „GBP”, „GBX” albo
    /// „GBp” - przez <see cref="MinorUnitPrice"/> z kursem odniesienia <paramref name="reference"/>: Eulerpool zmienia oznaczenia i jednostki
    /// londyńskiej listy w ciągu dnia (18.11.2026: o 10:11 IMB 2865 przyjęte jako funty, o 15:30 „GBX” 28,62).
    /// </summary>
    public static QuoteResult? PickListing(byte[] json, string quoteSymbol, string? currency, decimal? reference = null)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("exchanges", out var exchanges) || exchanges.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("brak listy giełd w odpowiedzi");
        }

        var wanted = Currencies.Normalize(currency);
        var primary = EulerpoolClient.Text(root, "primary");
        var venues = VenuesOf(quoteSymbol);
        var listings = exchanges.EnumerateArray()
            .Select(e => (Exchange: EulerpoolClient.Text(e, "exchange") ?? string.Empty, Unit: EulerpoolClient.Text(e, "currency") is { } c ? Currencies.ToMajor(c) : default,
                Price: Mid(EulerpoolClient.Number(e, "bid"), EulerpoolClient.Number(e, "ask")), Time: EulerpoolClient.Time(e, "timestamp")))
            .Where(l => l is { Price: > 0, Unit.Currency: not null } && l.Unit.Currency == wanted)
            .Select(l => Currencies.MinorUnitDivisor(wanted) is { } divisor ? l with { Price = MinorUnitPrice(l.Price!.Value, divisor, reference) } : l)
            .Where(l => l.Price is > 0)
            .OrderByDescending(l => venues.Any(v => l.Exchange.Contains(v, StringComparison.OrdinalIgnoreCase)))
            .ThenByDescending(l => primary is not null && l.Exchange.Equals(primary, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(l => l.Time)
            .ToList();
        if (listings.Count == 0)
        {
            return null;
        }

        var best = listings[0];
        return new QuoteResult(quoteSymbol, Math.Round(best.Price!.Value, 6), null, null, null, null, wanted, best.Time, null, best.Exchange, null);

        static decimal? Mid(decimal? bid, decimal? ask) => bid is > 0 && ask is > 0 ? (bid + ask) / 2 : bid is > 0 ? bid : ask is > 0 ? ask : null;
    }

    /// <summary>
    /// Cena notowania oznaczonego jednostką podrzędną (pensy GBX / GBp) w walucie głównej. Eulerpool nie trzyma się oznaczeń przy spółkach
    /// z Londynu (pomiary 18.11.2026, Opis.txt pkt 84): lista giełd i ciąg dnia podają przy „GBX” funty (IMB 28,62, VOD 1,14), przegląd spółki,
    /// ostatnia oferta i świece - pensy przy „GBP” albo bez waluty (IMB 2967). Jednostkę rozstrzyga więc kurs odniesienia (ostatni znany, a gdy
    /// ten jest błędem jednostek - mediana zamknięć z historii, <c>LocalMarketDataSource.ReferencePrice</c>): kwota
    /// albo kwota / <paramref name="divisor"/>, która odbiega od niego najwyżej o jedną trzecią; żadna albo brak kursu odniesienia - null
    /// (bez pewności co do jednostki lepiej żadnego kursu niż 100 razy za duży lub za mały).
    /// </summary>
    public static decimal? MinorUnitPrice(decimal value, decimal divisor, decimal? reference) =>
        reference is > 0 && new[] { value, value / divisor }.FirstOrDefault(v => v / reference.Value is >= 0.75m and <= 1.33m) is var price and > 0
            ? price : null;

    /// <summary>Nazwy giełdy symbolu w stylu Yahoo (przyrostek po kropce; bez przyrostka - USA), jak w odpowiedziach Eulerpool.</summary>
    private static string[] VenuesOf(string quoteSymbol)
    {
        var dot = quoteSymbol.LastIndexOf('.');
        return (dot < 0 ? string.Empty : quoteSymbol[(dot + 1)..].ToUpperInvariant()) switch
        {
            "" => ["NASDAQ", "NYSE", "New York"],
            "WA" => ["Warsaw"],
            "DE" => ["XETRA"],
            "F" => ["Frankfurt"],
            "L" or "IL" => ["London"],
            "PA" => ["Paris"],
            "AS" => ["Amsterdam"],
            "BR" => ["Brussels"],
            "MI" => ["Milan", "Borsa"],
            "SW" => ["Swiss", "SIX"],
            "MC" => ["Madrid"],
            "VI" => ["Vienna"],
            "ST" => ["Stockholm"],
            "CO" => ["Copenhagen"],
            "HE" => ["Helsinki"],
            "OL" => ["Oslo"],
            "TO" => ["Toronto"],
            _ => [],
        };
    }

    // --- Kryptowaluty ---

    /// <summary>
    /// Kryptowaluta i waluta notowania z symbolu w stylu Yahoo („BTC-EUR” → BTC, EUR; USDT liczone jak USD) - tylko gdy waluta notowania to waluta
    /// waloru; null - walor nie jest kryptowalutą albo symbol ma inny kształt.
    /// </summary>
    public static (string Coin, string Currency)? CryptoPair(Instrument instrument)
    {
        if (instrument.Type != InstrumentType.Crypto || instrument.QuoteSymbol?.Trim().ToUpperInvariant().Split('-') is not [{ Length: > 0 } coin, { Length: > 0 } quote])
        {
            return null;
        }

        var currency = quote == "USDT" ? Currencies.Usd : quote;
        return currency == Currencies.Normalize(instrument.Currency) ? (coin, currency) : null;
    }

    private async Task<QuoteResult?> CryptoQuoteAsync(Instrument instrument, CancellationToken ct)
    {
        var (coin, currency) = CryptoPair(instrument)!.Value;
        if (await client.GetAsync($"crypto-extended/intraday/{Uri.EscapeDataString(coin)}?hours=1", ct) is not { } json || LastTick(json) is not { } tick)
        {
            return null;
        }

        var rate = currency == Currencies.Usd ? 1m : await UsdRateAsync(currency, ct);
        return rate is > 0
            ? new QuoteResult(instrument.QuoteSymbol!, Math.Round(tick.Price * rate.Value, 8), null, null, null, null, currency, tick.Time, null, null, null)
            : null;
    }

    /// <summary>Ostatnie notowanie z ciągu dnia (<c>[{"timestamp", "price", "volume", …}]</c>, cena w USD); null - brak.</summary>
    public static (DateTime Time, decimal Price)? LastTick(byte[] json) => EulerpoolClient.Rows(json)
        .Select(r => (Time: EulerpoolClient.Time(r, "timestamp"), Price: EulerpoolClient.Number(r, "price")))
        .Where(t => t is { Time: not null, Price: > 0 })
        .OrderBy(t => t.Time)
        .Select(t => ((DateTime Time, decimal Price)?)(t.Time!.Value, t.Price!.Value))
        .LastOrDefault();

    /// <summary>Ile jednostek <paramref name="currency"/> za 1 USD - z kursów BTC do walut (pamiętanych godzinę); null - waluty nie ma.</summary>
    private async Task<decimal?> UsdRateAsync(string currency, CancellationToken ct)
    {
        var rates = await cache.GetAsync("eulerpool:btc-rates", CryptoRatesLifetime, async () =>
            new Cached<Dictionary<string, decimal>>(await client.GetAsync("crypto-extended/btc-exchange-rates", ct) is { } json ? ParseBtcRates(json) : null));
        return rates.Value is { } r && r.TryGetValue(currency, out var target) && r.TryGetValue(Currencies.Usd, out var usd) && usd > 0 ? target / usd : null;
    }

    /// <summary>
    /// Kursy BTC do walut (<c>[{"currency": "eur", "rate": 60229.7, "type": "fiat"}, …]</c>, także w obiekcie pod <c>rates</c> albo <c>data</c>)
    /// - kod waluty wielkimi literami → cena BTC.
    /// </summary>
    public static Dictionary<string, decimal> ParseBtcRates(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var rows = root.ValueKind == JsonValueKind.Array ? root
            : root.ValueKind == JsonValueKind.Object && (root.TryGetProperty("rates", out var nested) || root.TryGetProperty("data", out nested)) && nested.ValueKind == JsonValueKind.Array ? nested
            : throw new JsonException("brak listy kursów BTC w odpowiedzi");
        return rows.EnumerateArray()
            .Select(r => (Currency: EulerpoolClient.Text(r, "currency")?.ToUpperInvariant(), Rate: EulerpoolClient.Number(r, "rate")))
            .Where(r => r is { Currency.Length: 3, Rate: > 0 })
            .GroupBy(r => r.Currency!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Rate!.Value, StringComparer.Ordinal);
    }

    // --- Historia ---

    public async Task<IReadOnlyList<PriceBar>> GetHistoryAsync(Instrument instrument, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        if (instrument.IsLikelyDelisted(clock.UtcNow))
        {
            return [];
        }

        if (CryptoPair(instrument) is { } pair)
        {
            // Historia kryptowaluty jest w USD; innej waluty nie da się przeliczyć bez historycznych kursów.
            return pair.Currency == Currencies.Usd && await client.IsEnabledAsync(ct)
                   && await client.GetAsync($"crypto/quotes/{Uri.EscapeDataString(pair.Coin)}?{Range(from, to)}", ct) is { } prices
                ? ParseStockHistory(prices)
                : [];
        }

        if (!HasIsin(instrument) || !await client.IsEnabledAsync(ct))
        {
            return [];
        }

        if (instrument.Type == InstrumentType.Etf)
        {
            return await IsMainEtfListingAsync(instrument, ct) ? await EtfBarsAsync(instrument, from, to, ct) : [];
        }

        // Notowania akcji po ISIN są z giełdy głównej - bez waluty w odpowiedzi, więc tylko gdy waluta profilu spółki to waluta waloru
        // (spółka z Londynu: profil „GBP” i zamknięcia w funtach - pomiar 18.11.2026).
        if (instrument.Type != InstrumentType.Stock || !ProfileMatches(await ProfileAsync(instrument, ct), instrument))
        {
            return [];
        }

        return await client.GetAsync($"equity/quotes/{Id(instrument)}?{Range(from, to)}", ct) is { } json ? ParseStockHistory(json) : [];
    }

    private static string Range(DateOnly from, DateOnly to) => string.Create(CultureInfo.InvariantCulture,
        $"startdate={new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeMilliseconds()}&enddate={new DateTimeOffset(to.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero).ToUnixTimeMilliseconds()}");

    /// <summary>
    /// Historia akcji (<c>[{"timestamp", "price"}]</c>): ostatnia cena dnia jako zamknięcie (na początku zakresu bywa kilka punktów z jednego dnia).
    /// </summary>
    public static IReadOnlyList<PriceBar> ParseStockHistory(byte[] json) => Daily(EulerpoolClient.Rows(json)
        .Select(r => (Time: EulerpoolClient.Time(r, "timestamp"), Price: EulerpoolClient.Number(r, "price"))));

    /// <summary>Historia ETF-u (<c>[[milisekundy, cena], …]</c>) - jedna cena na dzień.</summary>
    public static IReadOnlyList<PriceBar> ParseEtfHistory(byte[] json) => Daily(EulerpoolClient.Rows(json)
        .Where(r => r.ValueKind == JsonValueKind.Array && r.GetArrayLength() >= 2)
        .Select(r => (Time: EulerpoolClient.Time(r[0]), Price: EulerpoolClient.Number(r[1]))));

    private static List<PriceBar> Daily(IEnumerable<(DateTime? Time, decimal? Price)> points) => points
        .Where(p => p is { Time: not null, Price: > 0 })
        .GroupBy(p => DateOnly.FromDateTime(p.Time!.Value))
        .Select(g => new PriceBar(g.Key, Math.Round(g.OrderBy(p => p.Time).Last().Price!.Value, 6)))
        .OrderBy(b => b.Date)
        .ToList();

    private async Task<IReadOnlyList<PriceBar>> EtfBarsAsync(Instrument instrument, DateOnly from, DateOnly to, CancellationToken ct) =>
        await client.GetAsync($"etf/quotes/{Id(instrument)}?{Range(from, to)}", ct) is { } json ? ParseEtfHistory(json) : [];

    /// <summary>Czy główne notowanie ETF-u u Eulerpool (symbol z profilu, pamiętany tydzień) to symbol notowań waloru.</summary>
    private async Task<bool> IsMainEtfListingAsync(Instrument instrument, CancellationToken ct)
    {
        var main = await cache.GetAsync($"eulerpool:etf-symbol:{instrument.Isin}", EtfSymbolLifetime, async () =>
            new Cached<string>(await client.GetAsync($"etf/profile/{Id(instrument)}", ct) is { } json ? EtfSymbol(json) : null));
        return string.Equals(main.Value, instrument.QuoteSymbol, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Główny symbol ETF-u z profilu (<c>{"isin", "symbol": "VWRP.L", …}</c>).</summary>
    public static string? EtfSymbol(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        return EulerpoolClient.Text(document.RootElement, "symbol");
    }

    // --- Dane spółki ---

    /// <summary>Profil spółki: sektor i branża (GICS) oraz waluta notowań giełdy głównej.</summary>
    public sealed record CompanyProfile(string? Sector, string? Industry, string? Currency);

    /// <summary>
    /// Czy kwoty spółki po ISIN (zamknięcia, dywidendy - bez waluty w odpowiedzi) są w walucie waloru: waluta profilu spółki równa walucie waloru.
    /// Profil w pensach („GBp” - po normalizacji „GBX”) nie pasuje do waloru w funtach, bo jednostka kwot byłaby niepewna (Opis.txt pkt 84).
    /// </summary>
    internal static bool ProfileMatches(CompanyProfile? profile, Instrument instrument) =>
        profile?.Currency is { } currency && Currencies.Normalize(currency) == Currencies.Normalize(instrument.Currency);

    private async Task<CompanyProfile?> ProfileAsync(Instrument instrument, CancellationToken ct) =>
        (await cache.GetAsync($"eulerpool:profile:{instrument.Isin}", ProfileLifetime, async () =>
            new Cached<CompanyProfile>(await client.GetAsync($"equity/profile/{Id(instrument)}", ct) is { } json ? ParseProfile(json) : null))).Value;

    public static CompanyProfile? ParseProfile(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("profil spółki nie jest obiektem");
        }

        var profile = new CompanyProfile(EulerpoolClient.Text(root, "sector"), EulerpoolClient.Text(root, "industry"), EulerpoolClient.Text(root, "currency"));
        return profile is { Sector: null, Industry: null, Currency: null } ? null : profile;
    }

    public async Task<InstrumentProfile?> GetProfileAsync(Instrument instrument, CancellationToken ct = default) =>
        instrument.Type == InstrumentType.Stock && HasIsin(instrument) && await client.IsEnabledAsync(ct)
        && await ProfileAsync(instrument, ct) is { Sector: not null } profile
            ? new InstrumentProfile(profile.Sector, profile.Industry)
            : null;

    public async Task<IReadOnlyList<StockSplit>?> GetSplitsAsync(Instrument instrument, DateOnly from, CancellationToken ct = default)
    {
        if (instrument.Type != InstrumentType.Stock || !HasIsin(instrument) || !await client.IsEnabledAsync(ct))
        {
            return null;
        }

        return await client.GetAsync($"equity/splits/{Id(instrument)}", ct) is { } json ? ParseSplits(json).Where(s => s.Date >= from).ToList() : null;
    }

    /// <summary>Podziały (<c>[{"date", "fromFactor", "toFactor"}]</c>): z jednej akcji <c>toFactor/fromFactor</c> nowych, od najstarszego.</summary>
    public static IReadOnlyList<StockSplit> ParseSplits(byte[] json) => EulerpoolClient.Rows(json)
        .Select(r => (Date: EulerpoolClient.Date(r, "date"), From: EulerpoolClient.Number(r, "fromFactor"), To: EulerpoolClient.Number(r, "toFactor")))
        .Where(s => s is { Date: not null, From: > 0, To: > 0 } && s.From != s.To)
        .Select(s => new StockSplit { Date = s.Date!.Value, Ratio = Math.Round(s.To!.Value / s.From!.Value, 8) })
        .OrderBy(s => s.Date)
        .ToList();

    public async Task<AnalystTargetConsensus?> GetAnalystTargetAsync(Instrument instrument, CancellationToken ct = default)
    {
        if (instrument.Type != InstrumentType.Stock || !HasIsin(instrument) || instrument.IsLikelyDelisted(clock.UtcNow) || !await client.IsEnabledAsync(ct))
        {
            return null;
        }

        // Pamiętane 24 h gdy źródło ma konsensus, a 7 dni przy 404 / braku danych - nie powtarza codziennie 404 dla spółek bez konsensusu.
        return (await cache.GetAsync($"eulerpool:target:{instrument.Id}",
            cached => cached.Value is null ? NotFoundEventsInterval : AnalystTargetInterval,
            async () => new Cached<AnalystTargetConsensus>(
                // Cele po ISIN są w walucie głównej giełdy profilu - zwracamy je tylko, gdy profil zgadza się z walutą waloru (bez mieszania USD/EUR/GBp).
                ProfileMatches(await ProfileAsync(instrument, ct), instrument)
                && await client.GetAsync($"equity/price-target-consensus/{Id(instrument)}", ct) is { } json
                    ? ParseAnalystTarget(json)
                    : null))).Value;
    }

    /// <summary>
    /// Konsensus ceny docelowej (<c>{"latest": {"date", "target_consensus", "target_median", "target_high", "target_low"}, "history": […]}</c>):
    /// średnia, a bez niej mediana, z dniem konsensusu; w historii także najniższa i najwyższa cena docelowa, gdy wpis je ma. Null - brak.
    /// </summary>
    public static AnalystTargetConsensus? ParseAnalystTarget(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("latest", out var latest))
        {
            return null;
        }

        var price = EulerpoolClient.Number(latest, "target_consensus") ?? EulerpoolClient.Number(latest, "target_median");
        var low = EulerpoolClient.Number(latest, "target_low") is > 0 and var lo ? Math.Round(lo, 4) : (decimal?)null;
        var high = EulerpoolClient.Number(latest, "target_high") is > 0 and var hi ? Math.Round(hi, 4) : (decimal?)null;
        var history = new List<AnalystTargetHistoryPoint>();
        if (document.RootElement.TryGetProperty("history", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object))
            {
                if (EulerpoolClient.Date(item, "date") is { } d
                    && (EulerpoolClient.Number(item, "target_consensus") ?? EulerpoolClient.Number(item, "target_median")) is > 0 and var p)
                {
                    var itemLow = EulerpoolClient.Number(item, "target_low") is > 0 and var l ? Math.Round(l, 4) : (decimal?)null;
                    var itemHigh = EulerpoolClient.Number(item, "target_high") is > 0 and var h ? Math.Round(h, 4) : (decimal?)null;
                    history.Add(new AnalystTargetHistoryPoint(d, Math.Round(p, 4), itemLow, itemHigh));
                }
            }
        }

        var ordered = history.Count > 0
            ? history.GroupBy(h => h.Date).Select(g => g.Last()).OrderBy(h => h.Date).TakeLast(260).ToList()
            : null;
        return price is > 0 ? new AnalystTargetConsensus(Math.Round(price.Value, 4), EulerpoolClient.Date(latest, "date"), low, high, ordered) : null;
    }

    public async Task<CompanyFundamentals?> GetFundamentalsAsync(Instrument instrument, CancellationToken ct = default)
    {
        if (instrument.Type != InstrumentType.Stock || !HasIsin(instrument) || !await client.IsEnabledAsync(ct)
            || await client.GetAsync($"equity/fundamentals-quarterly/{Id(instrument)}", ct) is not { } quarterly)
        {
            return null;
        }

        var estimates = await client.GetAsync($"equity/estimates/{Id(instrument)}", ct);
        return ParseFundamentals(quarterly, estimates, (await ProfileAsync(instrument, ct))?.Currency);
    }

    /// <summary>Kwoty w danych kwartalnych są w milionach (przychód, liczba akcji); na akcję - w jednostkach waluty.</summary>
    private const decimal Million = 1_000_000m;

    /// <summary>
    /// Dane spółki do ceny docelowej. Kwartały raportowane z <c>fundamentals-quarterly</c> (<c>[{"period", "revenue", "earnings_ps", "shares", …}]</c>,
    /// przychód i liczba akcji w milionach, zysk na akcję skorygowany o podziały); wiersze z datą zakończoną „e” to prognozy, pomijane - bywa wśród
    /// nich rok zamiast kwartału. Konsensus z <c>estimates</c> (<c>[{"period", "quarter", "epsEstimate", "revenueEstimate", "epsAnalysts"}]</c>,
    /// przychód w jednostkach waluty; bez kwartału - rok obrotowy). Null - brak kwartałów.
    /// </summary>
    public static CompanyFundamentals? ParseFundamentals(byte[] quarterly, byte[]? estimates, string? currency)
    {
        var data = new CompanyFundamentals { Currency = currency is { Length: 3 } ? currency.ToUpperInvariant() : null };
        foreach (var row in EulerpoolClient.Rows(quarterly))
        {
            if (EulerpoolClient.Text(row, "period") is not { } period || period.EndsWith('e') || period.EndsWith('E')
                || !DateOnly.TryParse(period.Length >= 10 ? period[..10] : period, CultureInfo.InvariantCulture, out var end))
            {
                continue;
            }

            var eps = EulerpoolClient.Number(row, "earnings_ps");
            var revenue = EulerpoolClient.Number(row, "revenue") is { } millions ? Math.Round(millions * Million) : (decimal?)null;
            if (eps is not null || revenue is not null)
            {
                data.Quarters.Add(new QuarterlyFigure { FiscalEnd = end, Eps = eps is { } e ? Math.Round(e, 6) : null, Revenue = revenue });
            }

            if (EulerpoolClient.Number(row, "shares") is > 0 and var shares)
            {
                data.Shares.Add(new SharesFigure { Date = end, Diluted = Math.Round(shares * Million) });
            }
        }

        foreach (var row in EulerpoolClient.Rows(estimates))
        {
            if (EulerpoolClient.Date(row, "period") is not { } end)
            {
                continue;
            }

            var eps = EulerpoolClient.Number(row, "epsEstimate");
            var revenue = EulerpoolClient.Number(row, "revenueEstimate");
            if (eps is not null || revenue is not null)
            {
                data.Estimates.Add(new ConsensusEstimate
                {
                    FiscalEnd = end,
                    FiscalYear = EulerpoolClient.Number(row, "quarter") is null,
                    Eps = eps,
                    Revenue = revenue,
                    EpsAnalysts = EulerpoolClient.Number(row, "epsAnalysts") is { } analysts ? (int)analysts : null,
                });
            }
        }

        data.Quarters.Sort((a, b) => a.FiscalEnd.CompareTo(b.FiscalEnd));
        data.Shares.Sort((a, b) => a.Date.CompareTo(b.Date));
        data.Estimates.Sort((a, b) => a.FiscalEnd.CompareTo(b.FiscalEnd));
        return data.Quarters.Count > 0 ? data : null;
    }

    public async Task<CorporateEvents?> GetEventsAsync(Instrument instrument, bool needDividends = true, CancellationToken ct = default)
    {
        if (instrument.Type != InstrumentType.Stock || !HasIsin(instrument) || instrument.IsLikelyDelisted(clock.UtcNow) || !await client.IsEnabledAsync(ct))
        {
            return null;
        }

        var today = clock.Today;
        // Pamiętane 24 h gdy źródło zwróciło dane, a 7 dni przy 404 albo pustej tablicy [] (osobno dla wyników i dywidend).
        var earnings = (await cache.GetAsync($"eulerpool:earnings:{instrument.Id}",
            cached => cached.Value is null ? NotFoundEventsInterval : EventsInterval,
            async () =>
            {
                var raw = await client.GetAsync($"calendar/earnings-by-symbol/{Uri.EscapeDataString(instrument.QuoteSymbol!.Trim())}", ct);
                return new Cached<byte[]>(raw is not null && EulerpoolClient.Rows(raw).Count > 0 ? raw : null);
            })).Value;
        // Dywidendy po ISIN są w walucie profilu spółki - pytane tylko wtedy, gdy Yahoo ich nie podało i waluta profilu zgadza się z walorem.
        byte[]? dividends = null;
        if (needDividends && ProfileMatches(await ProfileAsync(instrument, ct), instrument))
        {
            dividends = (await cache.GetAsync($"eulerpool:dividends:{instrument.Id}",
                cached => cached.Value is null ? NotFoundEventsInterval : EventsInterval,
                async () =>
                {
                    var raw = await client.GetAsync($"equity/dividends/{Id(instrument)}", ct);
                    return new Cached<byte[]>(raw is not null && EulerpoolClient.Rows(raw).Count > 0 ? raw : null);
                })).Value;
        }

        return ParseEvents(earnings, dividends, today);
    }

    /// <summary>
    /// Wydarzenia spółki: najbliższe wyniki (pierwszy termin od dziś, z prognozą zysku na akcję i przychodów; <c>[{"date", "epsEstimate",
    /// "revenueEstimate", …}]</c>) i dywidendy z ostatnich lat (<c>[{"payDate", "period", "dividend"}]</c> - <c>period</c> to dzień ustalenia
    /// prawa, zapowiedziana dywidenda ma <c>payDate</c> null). Null - żadnych danych.
    /// </summary>
    public static CorporateEvents? ParseEvents(byte[]? earnings, byte[]? dividends, DateOnly today)
    {
        var next = EulerpoolClient.Rows(earnings)
            .Select(r => (Date: EulerpoolClient.Date(r, "date"), Eps: EulerpoolClient.Number(r, "epsEstimate"), Revenue: EulerpoolClient.Number(r, "revenueEstimate")))
            .Where(e => e.Date >= today)
            .OrderBy(e => e.Date)
            .FirstOrDefault();
        var payments = EulerpoolClient.Rows(dividends)
            .Select(r => (Ex: EulerpoolClient.Date(r, "period"), Pay: EulerpoolClient.Date(r, "payDate"), Amount: EulerpoolClient.Number(r, "dividend")))
            .Where(d => d is { Ex: not null, Amount: > 0 } && d.Ex >= today.AddYears(-DividendYears))
            .OrderBy(d => d.Ex)
            .ToList();
        if (next.Date is null && payments.Count == 0)
        {
            return null;
        }

        var last = payments.Count > 0 ? payments[^1] : default;
        return new CorporateEvents
        {
            EarningsDate = next.Date,
            EpsEstimate = next.Eps,
            RevenueEstimate = next.Revenue,
            ExDividendDate = last.Ex,
            DividendPayDate = last.Pay,
            Dividends = payments.Select(d => new DividendPayment(d.Ex!.Value, d.Amount!.Value)).ToList(),
        };
    }

    /// <summary>Wynik zapytania w pamięci podręcznej - także „brak” (null), żeby nie pytać o niego ponownie.</summary>
    private sealed record Cached<T>(T? Value) where T : class;
}
