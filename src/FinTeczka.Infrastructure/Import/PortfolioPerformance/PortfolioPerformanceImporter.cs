using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.PortfolioPerformance;

/// <summary>
/// Import z pliku Portfolio Performance (XML - także spakowany ZIP). Obsługuje oba sposoby zapisu referencji
/// XStream: względne ścieżki XPath (starsze wersje) oraz atrybuty id/reference (nowsze wersje).
/// Konto papierów PP ("portfolio") staje się kontem maklerskim z rachunkiem papierów i rachunkami gotówki,
/// z których rozliczano transakcje; samodzielne konta gotówkowe - osobnymi kontami.
/// </summary>
public sealed class PortfolioPerformanceImporter : ITransactionImporter
{
    private const decimal AmountFactor = 100m;
    private const decimal SharesFactor = 100_000_000m;

    public string Key => "portfolio-performance";
    public string DisplayName => "Portfolio Performance";
    public string Description => "Plik danych Portfolio Performance zapisany jako XML (Plik → Zapisz jako → XML). Pliki zaszyfrowane i binarne nie są obsługiwane.";
    public BrokerKind Broker => BrokerKind.Other;
    public IReadOnlyList<string> FileExtensions => [".xml", ".portfolio"];
    public bool IsMock => false;

    public async Task<ImportParseResult> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();
        return Parse(bytes);
    }

    public ImportParseResult Parse(byte[] bytes)
    {
        var xml = OpenXml(bytes);
        var doc = XDocument.Parse(xml, LoadOptions.None);
        return new Parser(doc).Run();
    }

    private static string OpenXml(byte[] bytes)
    {
        if (bytes.Length > 2 && bytes[0] == 'P' && bytes[1] == 'K')
        {
            using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            var entry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) ?? zip.Entries.First();
            using var reader = new StreamReader(LimitedReadStream.Open(entry, "Plik Portfolio Performance"), Encoding.UTF8);
            return reader.ReadToEnd();
        }

        var head = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 16));
        if (head.StartsWith("PPPBV1", StringComparison.Ordinal))
        {
            throw new DomainException("To plik w formacie binarnym Portfolio Performance. Zapisz go jako XML (Plik → Zapisz jako → XML) i zaimportuj ponownie.");
        }

        if (head.StartsWith("PORTFOLIO", StringComparison.Ordinal))
        {
            throw new DomainException("Plik jest zaszyfrowany hasłem. Zapisz go w Portfolio Performance jako niezaszyfrowany XML.");
        }

        return Encoding.UTF8.GetString(bytes);
    }

    private sealed class Parser(XDocument doc)
    {
        private readonly Dictionary<string, XElement> _ids = doc.Descendants().Where(e => e.Attribute("id") is not null)
            .GroupBy(e => e.Attribute("id")!.Value).ToDictionary(g => g.Key, g => g.First());
        private readonly ImportParseResult _result = new() { Source = "Portfolio Performance" };
        private readonly HashSet<string> _processed = [];
        private readonly Dictionary<string, string> _accountCurrency = [];
        private readonly Dictionary<string, string> _securityCurrency = [];
        private decimal _quoteFactor = SharesFactor;

        public ImportParseResult Run()
        {
            var client = doc.Root ?? throw new DomainException("Pusty plik XML.");
            if (client.Name.LocalName != "client")
            {
                throw new DomainException("To nie jest plik Portfolio Performance (brak elementu <client>).");
            }

            var version = int.TryParse(client.Element("version")?.Value, out var v) ? v : 0;
            _quoteFactor = version is > 0 and < 51 ? 10_000m : SharesFactor;

            var securities = Elements(client, "securities", "security").ToList();
            var accounts = Elements(client, "accounts", "account").ToList();
            var portfolios = Elements(client, "portfolios", "portfolio").ToList();

            foreach (var a in accounts)
            {
                _accountCurrency[Uuid(a)] = a.Element("currencyCode")?.Value ?? Currencies.Pln;
            }

            foreach (var s in securities)
            {
                _securityCurrency[Uuid(s)] = s.Element("currencyCode")?.Value ?? Currencies.Pln;
            }

            BuildAccounts(accounts, portfolios);
            foreach (var s in securities)
            {
                _result.Instruments.Add(ToInstrument(s));
            }

            foreach (var account in accounts)
            {
                foreach (var tx in Children(account.Element("transactions"), "account-transaction"))
                {
                    ConvertAccountTransaction(tx, Uuid(account));
                }
            }

            foreach (var portfolio in portfolios)
            {
                foreach (var tx in Children(portfolio.Element("transactions"), "portfolio-transaction"))
                {
                    ConvertPortfolioTransaction(tx, Uuid(portfolio));
                }
            }

            if (_result.Transactions.Count == 0)
            {
                _result.Warnings.Add("Nie znaleziono transakcji w pliku.");
            }

            // Tylko papiery z operacji - obserwowane, porównawcze i wycofane nie trafiają do wspólnego katalogu (ani ich ceny do historii).
            var used = _result.Transactions.SelectMany(t => new[] { t.InstrumentKey, t.RelatedInstrumentKey, t.RuleInstrument?.Key }).OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
            var unused = _result.Instruments.RemoveAll(i => !used.Contains(i.Key));
            if (unused > 0)
            {
                _result.Warnings.Add($"Pominięto {unused} papierów bez operacji w pliku (listy obserwowanych, indeksy porównawcze, papiery wycofane).");
            }

            return _result;
        }

        // ---- Konta ----

        private void BuildAccounts(List<XElement> accounts, List<XElement> portfolios)
        {
            var assigned = new Dictionary<string, string>(); // konto gotówkowe -> klucz konta maklerskiego
            var members = portfolios.Select(p => (Key: Uuid(p), Name: p.Element("name")?.Value ?? "Portfel", Cash: PortfolioCash(p))).ToList();
            // Portfele ze wspólnym kontem gotówkowym (PP na to pozwala) - jedno konto maklerskie z osobnymi rachunkami papierów;
            // osobne konta rozdzieliłyby gotówkę i papiery tych samych operacji między dwa konta.
            var groups = new List<List<int>>();
            for (var i = 0; i < members.Count; i++)
            {
                var touching = groups.Where(g => g.Any(j => members[j].Cash.Intersect(members[i].Cash).Any())).ToList();
                groups.RemoveAll(touching.Contains);
                groups.Add([.. touching.SelectMany(g => g), i]);
            }

            foreach (var group in groups.Select(g => g.Order().Select(i => members[i]).ToList()).OrderBy(g => members.IndexOf(g[0])))
            {
                var key = group[0].Key;
                var cash = group.SelectMany(m => m.Cash).Distinct().ToList();
                foreach (var c in cash)
                {
                    assigned[c] = key;
                }

                var cashAccounts = cash.Select(c => accounts.First(a => Uuid(a) == c))
                    .Select(a => new ImportedCashAccount(Uuid(a), a.Element("name")?.Value ?? "Gotówka", a.Element("currencyCode")?.Value ?? Currencies.Pln))
                    .ToList();
                var baseCurrency = cashAccounts.FirstOrDefault()?.Currency ?? Currencies.Pln;
                var name = string.Join(" + ", group.Select(m => m.Name));
                if (group.Count > 1)
                {
                    _result.Warnings.Add($"Portfele {string.Join(", ", group.Select(m => $"„{m.Name}”"))} mają wspólne konto gotówkowe - "
                                         + "zaimportowano je jako jedno konto z osobnymi rachunkami papierów.");
                }

                _result.Accounts.Add(new ImportedBrokerAccount(key, name, GuessBroker(name), baseCurrency, cashAccounts,
                    group.Select(m => new ImportedSecuritiesAccount(m.Key, m.Name, m.Cash.FirstOrDefault() ?? cashAccounts.FirstOrDefault()?.Key)).ToList()));
            }

            foreach (var a in accounts.Where(a => !assigned.ContainsKey(Uuid(a))))
            {
                var name = a.Element("name")?.Value ?? "Konto";
                var currency = a.Element("currencyCode")?.Value ?? Currencies.Pln;
                _result.Accounts.Add(new ImportedBrokerAccount("acc:" + Uuid(a), name, GuessBroker(name), currency,
                    [new ImportedCashAccount(Uuid(a), name, currency)], []));
            }
        }

        /// <summary>Konta gotówkowe portfela: referencyjne i użyte w jego kupnach i sprzedażach.</summary>
        private List<string> PortfolioCash(XElement p)
        {
            var cashKeys = new List<string>();
            if (Resolve(p.Element("referenceAccount")) is { } reference)
            {
                cashKeys.Add(Uuid(reference));
            }

            foreach (var raw in Children(p.Element("transactions"), "portfolio-transaction"))
            {
                var cross = Resolve(Resolve(raw)?.Element("crossEntry"));
                if (cross?.Attribute("class")?.Value == "buysell" && Resolve(cross.Element("account")) is { } acc)
                {
                    cashKeys.Add(Uuid(acc));
                }
            }

            return cashKeys.Distinct().ToList();
        }

        private static BrokerKind GuessBroker(string name)
        {
            var n = name.ToUpperInvariant();
            return n.Contains("XTB", StringComparison.Ordinal) ? BrokerKind.Xtb
                : n.Contains("IBKR", StringComparison.Ordinal) || n.Contains("INTERACTIVE", StringComparison.Ordinal) ? BrokerKind.InteractiveBrokers
                : n.Contains("TRADE REPUBLIC", StringComparison.Ordinal) ? BrokerKind.TradeRepublic
                : n.Contains("MBANK", StringComparison.Ordinal) || n.Contains("EMAKLER", StringComparison.Ordinal) ? BrokerKind.MBank
                : n.Contains("BOSSA", StringComparison.Ordinal) ? BrokerKind.Bossa
                : n.Contains("OBLIGAC", StringComparison.Ordinal) ? BrokerKind.TreasuryBonds
                : n.Contains("REVOLUT", StringComparison.Ordinal) ? BrokerKind.Revolut
                : n.Contains("DEGIRO", StringComparison.Ordinal) ? BrokerKind.Degiro
                : BrokerKind.Other;
        }

        // ---- Instrumenty ----

        private ImportedInstrument ToInstrument(XElement s)
        {
            var name = s.Element("name")?.Value ?? "?";
            var isin = Clean(s.Element("isin")?.Value);
            var ticker = Clean(s.Element("tickerSymbol")?.Value);
            var feed = s.Element("feed")?.Value ?? string.Empty;
            var currency = s.Element("currencyCode")?.Value ?? Currencies.Pln;
            var upper = name.ToUpperInvariant();
            var type = upper.Contains("ETF", StringComparison.Ordinal) || upper.Contains("UCITS", StringComparison.Ordinal) ? InstrumentType.Etf
                : upper.Contains("OBLIGAC", StringComparison.Ordinal) || upper.Contains("BOND", StringComparison.Ordinal) ? InstrumentType.Bond
                : InstrumentType.Stock;

            var prices = Children(s.Element("prices"), "price")
                .Select(p => (Date: ParseDate(p.Attribute("t")?.Value), Value: p.Attribute("v")?.Value))
                .Where(p => p.Date is not null && long.TryParse(p.Value, out _))
                .Select(p => (DateOnly.FromDateTime(p.Date!.Value), long.Parse(p.Value!, CultureInfo.InvariantCulture) / _quoteFactor))
                .ToList();

            var quoteSymbol = ticker is not null && (feed.Contains("YAHOO", StringComparison.OrdinalIgnoreCase) || feed.Length == 0) ? ticker.ToUpperInvariant() : null;
            var symbol = ticker is not null ? StripSuffix(ticker) : isin ?? name;
            return new ImportedInstrument(Uuid(s), symbol.ToUpperInvariant(), name, currency, type, isin, quoteSymbol, null,
                isin is { Length: >= 2 } ? isin[..2] : null, prices);
        }

        private static string StripSuffix(string ticker)
        {
            var dot = ticker.LastIndexOf('.');
            return dot > 0 && ticker.Length - dot <= 3 ? ticker[..dot] : ticker;
        }

        // ---- Transakcje rachunku gotówkowego ----

        private void ConvertAccountTransaction(XElement raw, string accountKey)
        {
            var tx = Resolve(raw)!;
            var uuid = Uuid(tx);
            if (!_processed.Add(uuid))
            {
                return;
            }

            var type = tx.Element("type")?.Value ?? string.Empty;
            var date = ParseDate(tx.Element("date")?.Value) ?? DateTime.Today;
            var currency = tx.Element("currencyCode")?.Value ?? _accountCurrency.GetValueOrDefault(accountKey, Currencies.Pln);
            var amount = Amount(tx.Element("amount")?.Value);
            var (fee, tax, gross, forex, rate) = Units(tx);
            var security = Resolve(tx.Element("security"));
            var note = Clean(tx.Element("note")?.Value);
            var cross = Resolve(tx.Element("crossEntry"));

            ImportedTransaction Base(TransactionType t) => new()
            {
                ExternalId = "pp:" + uuid,
                Type = t,
                Date = date,
                CashKey = accountKey,
                Currency = currency,
                Note = note,
            };

            switch (type)
            {
                case "DEPOSIT":
                    _result.Transactions.Add(Base(TransactionType.Deposit) with { GrossAmount = amount });
                    break;
                case "REMOVAL":
                    _result.Transactions.Add(Base(TransactionType.Withdrawal) with { GrossAmount = amount });
                    break;
                case "INTEREST":
                    _result.Transactions.Add(Base(TransactionType.Interest) with
                    {
                        GrossAmount = gross ?? amount + tax + fee, Tax = tax, Fee = fee,
                        InstrumentKey = security is null ? null : Uuid(security),
                    });
                    break;
                case "INTEREST_CHARGE" or "FEES":
                    _result.Transactions.Add(Base(TransactionType.Fee) with { GrossAmount = amount, Note = note ?? (type == "INTEREST_CHARGE" ? "Odsetki zapłacone" : null) });
                    break;
                case "FEES_REFUND":
                    _result.Transactions.Add(Base(TransactionType.FeeRefund) with { GrossAmount = amount });
                    break;
                case "TAXES":
                    _result.Transactions.Add(Base(TransactionType.Tax) with { GrossAmount = amount });
                    break;
                case "TAX_REFUND":
                    _result.Transactions.Add(Base(TransactionType.TaxRefund) with { GrossAmount = amount });
                    break;
                case "DIVIDENDS":
                    if (security is null)
                    {
                        _result.Warnings.Add($"{date:yyyy-MM-dd}: dywidenda bez papieru - pominięto.");
                        break;
                    }

                    _result.Transactions.Add(Base(TransactionType.Dividend) with
                    {
                        InstrumentKey = Uuid(security),
                        GrossAmount = gross ?? amount + tax + fee,
                        Tax = tax,
                        Fee = fee,
                        Quantity = Shares(tx.Element("shares")?.Value),
                    });
                    break;
                case "BUY" or "SELL" when cross?.Attribute("class")?.Value == "buysell":
                    ConvertBuySell(cross, accountKey);
                    break;
                case "TRANSFER_OUT" or "TRANSFER_IN" when cross?.Attribute("class")?.Value == "account-transfer":
                    ConvertCashTransfer(cross);
                    break;
                default:
                    _result.Warnings.Add($"{date:yyyy-MM-dd}: nieobsługiwany typ operacji gotówkowej {type} - pominięto.");
                    break;
            }
        }

        private void ConvertBuySell(XElement cross, string accountKey)
        {
            var ptx = Resolve(cross.Element("portfolioTransaction"));
            var portfolio = Resolve(cross.Element("portfolio"));
            var account = Resolve(cross.Element("account"));
            var atx = Resolve(cross.Element("accountTransaction"));
            if (ptx is null || portfolio is null)
            {
                return;
            }

            _processed.Add(Uuid(ptx));
            if (atx is not null)
            {
                _processed.Add(Uuid(atx));
            }

            var type = ptx.Element("type")?.Value == "SELL" ? TransactionType.Sell : TransactionType.Buy;
            var security = Resolve(ptx.Element("security"));
            if (security is null)
            {
                return;
            }

            var cashKey = account is not null ? Uuid(account) : accountKey;
            var currency = ptx.Element("currencyCode")?.Value ?? _accountCurrency.GetValueOrDefault(cashKey, Currencies.Pln);
            var amount = Amount(ptx.Element("amount")?.Value);
            var shares = Shares(ptx.Element("shares")?.Value);
            var (fee, tax, gross, forex, rate) = Units(ptx);
            var grossValue = gross ?? (type == TransactionType.Buy ? amount - fee - tax : amount + fee + tax);
            var securityCurrency = _securityCurrency.GetValueOrDefault(Uuid(security), currency);
            var priceBase = forex ?? grossValue;
            var fx = forex is > 0 ? grossValue / forex.Value : 1m;

            _result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = "pp:" + Uuid(ptx),
                Type = type,
                Date = ParseDate(ptx.Element("date")?.Value) ?? DateTime.Today,
                CashKey = cashKey,
                SecuritiesKey = Uuid(portfolio),
                InstrumentKey = Uuid(security),
                Quantity = shares,
                Price = shares == 0 ? 0 : Math.Round(priceBase / shares, 6),
                PriceCurrency = securityCurrency,
                FxRate = Math.Round(fx, 8),
                GrossAmount = grossValue,
                Fee = fee,
                Tax = tax,
                Currency = currency,
                Note = Clean(ptx.Element("note")?.Value),
            });
        }

        private void ConvertCashTransfer(XElement cross)
        {
            var from = Resolve(cross.Element("accountFrom"));
            var to = Resolve(cross.Element("accountTo"));
            var txFrom = Resolve(cross.Element("transactionFrom"));
            var txTo = Resolve(cross.Element("transactionTo"));
            if (from is null || to is null || txFrom is null || txTo is null)
            {
                return;
            }

            _processed.Add(Uuid(txFrom));
            _processed.Add(Uuid(txTo));
            var fromCurrency = _accountCurrency.GetValueOrDefault(Uuid(from), Currencies.Pln);
            var toCurrency = _accountCurrency.GetValueOrDefault(Uuid(to), Currencies.Pln);
            _result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = "pp:" + Uuid(txFrom),
                Type = fromCurrency == toCurrency ? TransactionType.CashTransfer : TransactionType.CurrencyExchange,
                Date = ParseDate(txFrom.Element("date")?.Value) ?? DateTime.Today,
                CashKey = Uuid(from),
                CounterCashKey = Uuid(to),
                GrossAmount = Amount(txFrom.Element("amount")?.Value),
                CounterAmount = Amount(txTo.Element("amount")?.Value),
                Currency = fromCurrency,
                CounterCurrency = toCurrency,
                Note = Clean(txFrom.Element("note")?.Value),
            });
        }

        // ---- Transakcje rachunku papierów ----

        private void ConvertPortfolioTransaction(XElement raw, string portfolioKey)
        {
            var tx = Resolve(raw)!;
            var uuid = Uuid(tx);
            if (_processed.Contains(uuid))
            {
                return;
            }

            var cross = Resolve(tx.Element("crossEntry"));
            var crossClass = cross?.Attribute("class")?.Value;
            if (crossClass == "buysell" && cross is not null)
            {
                var account = Resolve(cross.Element("account"));
                ConvertBuySell(cross, account is null ? string.Empty : Uuid(account));
                return;
            }

            _processed.Add(uuid);
            var type = tx.Element("type")?.Value ?? string.Empty;
            var security = Resolve(tx.Element("security"));
            if (security is null)
            {
                return;
            }

            var date = ParseDate(tx.Element("date")?.Value) ?? DateTime.Today;
            var currency = tx.Element("currencyCode")?.Value ?? _securityCurrency.GetValueOrDefault(Uuid(security), Currencies.Pln);
            var amount = Amount(tx.Element("amount")?.Value);
            var shares = Shares(tx.Element("shares")?.Value);
            var (fee, tax, gross, forex, _) = Units(tx);

            switch (type)
            {
                case "DELIVERY_INBOUND" or "DELIVERY_OUTBOUND":
                    var grossValue = gross ?? (type == "DELIVERY_INBOUND" ? amount - fee - tax : amount + fee + tax);
                    var priceBase = forex ?? grossValue;
                    _result.Transactions.Add(new ImportedTransaction
                    {
                        ExternalId = "pp:" + uuid,
                        Type = type == "DELIVERY_INBOUND" ? TransactionType.DeliveryIn : TransactionType.DeliveryOut,
                        Date = date,
                        SecuritiesKey = portfolioKey,
                        InstrumentKey = Uuid(security),
                        Quantity = shares,
                        Price = shares == 0 ? 0 : Math.Round(priceBase / shares, 6),
                        PriceCurrency = _securityCurrency.GetValueOrDefault(Uuid(security), currency),
                        FxRate = forex is > 0 ? grossValue / forex.Value : 1m,
                        GrossAmount = type == "DELIVERY_INBOUND" ? grossValue : 0,
                        Fee = type == "DELIVERY_INBOUND" ? fee + tax : 0,
                        Currency = currency,
                        Note = Clean(tx.Element("note")?.Value),
                    });
                    break;
                case "TRANSFER_OUT" or "TRANSFER_IN" when crossClass == "portfolio-transfer" && cross is not null:
                    var pFrom = Resolve(cross.Element("portfolioFrom"));
                    var pTo = Resolve(cross.Element("portfolioTo"));
                    var tFrom = Resolve(cross.Element("transactionFrom"));
                    var tTo = Resolve(cross.Element("transactionTo"));
                    if (tFrom is not null)
                    {
                        _processed.Add(Uuid(tFrom));
                    }

                    if (tTo is not null)
                    {
                        _processed.Add(Uuid(tTo));
                    }

                    if (pFrom is null || pTo is null)
                    {
                        return;
                    }

                    _result.Transactions.Add(new ImportedTransaction
                    {
                        ExternalId = "pp:" + (tFrom is null ? uuid : Uuid(tFrom)),
                        Type = TransactionType.SecurityTransfer,
                        Date = date,
                        SecuritiesKey = Uuid(pFrom),
                        CounterSecuritiesKey = Uuid(pTo),
                        InstrumentKey = Uuid(security),
                        Quantity = shares,
                        Price = shares == 0 ? 0 : Math.Round(amount / shares, 6),
                        Currency = currency,
                    });
                    break;
                default:
                    _result.Warnings.Add($"{date:yyyy-MM-dd}: nieobsługiwany typ operacji na papierach {type} - pominięto.");
                    break;
            }
        }

        // ---- Pomocnicze ----

        private (decimal Fee, decimal Tax, decimal? Gross, decimal? Forex, decimal? Rate) Units(XElement tx)
        {
            decimal fee = 0, tax = 0;
            decimal? gross = null, forex = null, rate = null;
            foreach (var unit in Children(tx.Element("units"), "unit").Select(u => Resolve(u)!))
            {
                var amount = Amount(unit.Element("amount")?.Attribute("amount")?.Value);
                switch (unit.Attribute("type")?.Value)
                {
                    case "FEE":
                        fee += amount;
                        break;
                    case "TAX":
                        tax += amount;
                        break;
                    case "GROSS_VALUE":
                        gross = amount;
                        if (unit.Element("forex")?.Attribute("amount")?.Value is { } fx)
                        {
                            forex = Amount(fx);
                        }

                        if (decimal.TryParse(unit.Element("exchangeRate")?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var r))
                        {
                            rate = r;
                        }

                        break;
                }
            }

            return (fee, tax, gross, forex, rate);
        }

        private IEnumerable<XElement> Elements(XElement root, string container, string item) =>
            Children(root.Element(container), item).Select(e => Resolve(e)!).Where(e => e is not null);

        private static IEnumerable<XElement> Children(XElement? parent, string name) =>
            parent?.Elements(name) ?? [];

        /// <summary>Rozwiązuje referencję XStream (id lub względna ścieżka XPath).</summary>
        private XElement? Resolve(XElement? element)
        {
            for (var guard = 0; element is not null && guard < 10; guard++)
            {
                var reference = element.Attribute("reference")?.Value;
                if (reference is null)
                {
                    return element;
                }

                element = reference.All(char.IsDigit) ? _ids.GetValueOrDefault(reference) : Navigate(element, reference);
            }

            return element;
        }

        private static XElement? Navigate(XElement start, string path)
        {
            XElement? current = start;
            foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (current is null)
                {
                    return null;
                }

                if (segment == "..")
                {
                    current = current.Parent;
                    continue;
                }

                if (segment == ".")
                {
                    continue;
                }

                var name = segment;
                var index = 1;
                var bracket = segment.IndexOf('[', StringComparison.Ordinal);
                if (bracket > 0)
                {
                    name = segment[..bracket];
                    index = int.Parse(segment[(bracket + 1)..^1], CultureInfo.InvariantCulture);
                }

                current = current.Elements(name).Skip(index - 1).FirstOrDefault();
            }

            return current;
        }

        private static string Uuid(XElement e) => e.Element("uuid")?.Value ?? e.Attribute("id")?.Value ?? e.GetHashCode().ToString(CultureInfo.InvariantCulture);

        private static decimal Amount(string? value) =>
            long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v / AmountFactor : 0m;

        private static decimal Shares(string? value) =>
            long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v / SharesFactor : 0m;

        private static DateTime? ParseDate(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            string[] formats = ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd"];
            return DateTime.TryParseExact(value.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
        }

        private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
