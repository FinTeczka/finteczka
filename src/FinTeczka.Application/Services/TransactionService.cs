using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Services;

public sealed class TransactionInput
{
    public TransactionType Type { get; set; } = TransactionType.Buy;
    public Guid BrokerAccountId { get; set; }
    public DateTime Date { get; set; } = DateTime.Today;
    public DateOnly? SettlementDate { get; set; }
    public Guid? CashAccountId { get; set; }
    public Guid? SecuritiesAccountId { get; set; }
    public Guid? InstrumentId { get; set; }
    public decimal Quantity { get; set; }
    public decimal Price { get; set; }
    /// <summary>
    /// Kurs waluta instrumentu → waluta rachunku; null = 1 lub kurs NBP z dnia transakcji. Przy edycji zapisany kurs
    /// odesłany bez zmian po zmianie pary walut (albo „1” operacji gotówkowej zmienionej w kupno) też oznacza kurs NBP.
    /// </summary>
    public decimal? FxRate { get; set; }
    /// <summary>
    /// Wartość w walucie rachunku; null = ilość × cena × kurs. Przy edycji kupna, sprzedaży, wykupu i przyjęcia papierów
    /// zapisana kwota odesłana bez zmian jest liczona od nowa, jeśli zmieniły się ilość, cena, kurs, instrument, rachunek lub rodzaj.
    /// </summary>
    public decimal? GrossAmount { get; set; }
    public decimal Fee { get; set; }
    public decimal Tax { get; set; }
    public Guid? CounterCashAccountId { get; set; }
    public Guid? CounterSecuritiesAccountId { get; set; }
    public decimal? CounterAmount { get; set; }
    public decimal? SplitRatio { get; set; }
    /// <summary>Wypłata za akcje: część kosztu nabycia akcji spółki przypisana wypłacie (ułamek 0-1); null - bez kosztu.</summary>
    public decimal? CostShare { get; set; }
    /// <summary>Spółka przejmowana przy zamianie akcji (połączenie spółek).</summary>
    public Guid? RelatedInstrumentId { get; set; }
    public string? Note { get; set; }
    /// <summary>
    /// Partia wskazana przy sprzedaży albo wykupie obligacji (<see cref="Transaction.LotKey"/>, oznaczenie z <see cref="TransactionService.GetSaleLotsAsync"/>);
    /// null = najstarsza (FIFO).
    /// Inne operacje zachowują oznaczenie z importu, dopóki nie zmieni się ich rodzaj.
    /// </summary>
    public string? LotKey { get; set; }
    /// <summary>Opcje: otwarcie albo zamknięcie pozycji (także wygaśnięcie, wykonanie, przydzielenie); inne walory - bez znaczenia.</summary>
    public PositionEffect PositionEffect { get; set; }

    public static TransactionInput From(Transaction t) => new()
    {
        Type = t.Type,
        BrokerAccountId = t.BrokerAccountId,
        Date = t.Date,
        SettlementDate = t.SettlementDate,
        CashAccountId = t.CashAccountId,
        SecuritiesAccountId = t.SecuritiesAccountId,
        InstrumentId = t.InstrumentId,
        Quantity = t.Quantity,
        Price = t.Price,
        FxRate = t.FxRate,
        GrossAmount = t.GrossAmount,
        Fee = t.Fee,
        Tax = t.Tax,
        CounterCashAccountId = t.CounterCashAccountId,
        CounterSecuritiesAccountId = t.CounterSecuritiesAccountId,
        CounterAmount = t.CounterAmount,
        SplitRatio = t.SplitRatio,
        CostShare = t.CostShare,
        RelatedInstrumentId = t.RelatedInstrumentId,
        Note = t.Note,
        LotKey = t.LotKey,
        PositionEffect = t.PositionEffect,
    };
}

public sealed class TransactionFilter
{
    public Guid? BrokerAccountId { get; set; }
    public Guid? InstrumentId { get; set; }
    public TransactionType? Type { get; set; }
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
}

public sealed record CashBalanceAfter(string AccountName, string Currency, decimal Balance);

/// <summary>
/// Partia do wskazania przy sprzedaży: oznaczenie do <see cref="TransactionInput.LotKey"/>, data nabycia, liczba sztuk na rachunku tuż przed
/// sprzedażą, cena zakupu (bez prowizji, średnia, gdy oznaczenie obejmuje kilka partii) i oznaczenie brokera („pozycja XTB 123”).
/// </summary>
public sealed record SaleLot(string Key, DateTime OpenDate, decimal Quantity, decimal UnitPrice, string PriceCurrency, string? BrokerName);

/// <summary>Operacja nabycia partii do potwierdzenia usunięcia: opis operacji i ostrzeżenia księgi, które pojawią się bez niej.</summary>
public sealed record LotAcquisition(Transaction Transaction, string Description, IReadOnlyList<string> Effects);

public sealed record TransactionView(
    Transaction Transaction,
    string BrokerAccountName,
    string? CashAccountName,
    string? SecuritiesAccountName,
    Instrument? Instrument,
    string? CounterAccountName,
    decimal CashEffect)
{
    public BrokerKind Broker { get; init; }

    /// <summary>Rodzaj konta (IKE, IKZE, PPK, OKI, PPE) - znacznik przy nazwie konta.</summary>
    public AccountWrapper Wrapper { get; init; }

    /// <summary>Nazwa konta jednoznaczna w filtrach (z rodzajem konta, a przy powtórzonych nazwach z końcówką numeru).</summary>
    public string AccountLabel { get; init; } = string.Empty;

    /// <summary>Saldo rachunku pieniężnego tej operacji po niej (ze wszystkich jego operacji, niezależnie od filtra listy).</summary>
    public decimal? BalanceAfter { get; init; }
    public string? BalanceCurrency { get; init; }
    public string? BalanceAccountName { get; init; }

    /// <summary>Salda pozostałych rachunków pieniężnych konta w tej chwili (np. EUR przy operacji w PLN) - razem dają „Środki finansowe”.</summary>
    public IReadOnlyList<CashBalanceAfter> OtherBalances { get; init; } = [];

    /// <summary>Pozycja operacji w kolejności salda narastająco (<see cref="BalanceAfter"/>) - od najstarszej.</summary>
    public int Sequence { get; init; }

    /// <summary>Waluta kwoty <see cref="CashEffect"/> (dla przelewu/wymiany przychodzącej - waluta rachunku docelowego).</summary>
    public string CashCurrency { get; init; } = Transaction.Currency;

    /// <summary>Waluta ceny jednostkowej (<see cref="Price"/>) - zapisana w operacji lub z instrumentu.</summary>
    public string? PriceCurrency => !string.IsNullOrWhiteSpace(Transaction.PriceCurrency)
        ? Transaction.PriceCurrency
        : Price > 0 ? Instrument?.Currency : null;

    /// <summary>Wpływ na gotówkę (<see cref="CashEffect"/>) przeliczony na PLN; null przy operacji bez przepływu gotówki lub braku kursu NBP.</summary>
    public decimal? CashEffectPln { get; init; }

    /// <summary>
    /// Kurs waluty tej operacji względem PLN: faktyczny kurs z operacji (przewalutowanie przy kupnie/sprzedaży z rachunku PLN
    /// lub wymiana walut z udziałem PLN) albo kurs średni NBP z dnia operacji (lub ostatniego wcześniejszego) dla operacji w walucie obcej.
    /// Null dla operacji w całości w PLN oraz bez przepływu gotówki i ceny.
    /// </summary>
    public decimal? ExchangeRate { get; init; }

    /// <summary>Para walut dla <see cref="ExchangeRate"/>, np. „USD/PLN”.</summary>
    public string? ExchangeRatePair { get; init; }

    /// <summary>Data tabeli NBP dla <see cref="ExchangeRate"/>; null, gdy kurs pochodzi bezpośrednio z operacji.</summary>
    public DateOnly? ExchangeRateDate { get; init; }

    /// <summary>Czy <see cref="ExchangeRate"/> to faktyczny kurs z operacji (broker/wymiana), a nie kurs średni NBP.</summary>
    public bool ExchangeRateIsActual { get; init; }

    /// <summary>Dodatkowy kurs między walutą ceny a walutą rachunku (albo w wymianie walut obcych), gdy obie są inne niż PLN.</summary>
    public decimal? TradeFxRate { get; init; }

    /// <summary>Para walut dla <see cref="TradeFxRate"/>, np. „GBP/USD”.</summary>
    public string? TradeFxPair { get; init; }

    public Guid Id => Transaction.Id;
    public DateTime Date => Transaction.Date;

    /// <summary>
    /// Data do sortowania tabeli: operacje z tego samego dnia w kolejności salda narastająco (pozycja jako ułamek sekundy, niewidoczny
    /// w dacie) - przy samej dacie tabela zostawiałaby je w dowolnej kolejności, a saldo czytane wiersz po wierszu by się nie zgadzało.
    /// </summary>
    public DateTime Moment => Date.AddTicks(Sequence);
    /// <summary>Rodzaj operacji; przy opcji z otwarciem albo zamknięciem pozycji (np. „Kupno · wygaśnięcie”, „Sprzedaż · otwarcie”).</summary>
    public string TypeName => Transaction.PositionEffect == PositionEffect.None
        ? Transaction.Type.DisplayName()
        : $"{Transaction.Type.DisplayName()} · {Transaction.PositionEffect.DisplayName()}";
    public string? Symbol => Instrument?.Symbol;
    public decimal Quantity => Transaction.Quantity;
    public decimal Price => Transaction.Price;
    public decimal GrossAmount => Transaction.GrossAmount;
    public decimal Fee => Transaction.Fee;
    public decimal Tax => Transaction.Tax;
    public string Currency => Transaction.Currency;
    public string? Note => Transaction.Note;
    public string Source => Transaction.Source;
}

/// <summary>Rejestrowanie operacji: wpłaty, wypłaty, kupno, sprzedaż, dywidendy, przelewy, wymiany walut itd.</summary>
public sealed class TransactionService(
    ITransactionRepository transactions,
    IBrokerAccountRepository accountRepository,
    IInstrumentRepository instruments,
    InstrumentCatalog instrumentCatalog,
    AccessService access,
    FxService fx,
    CorporateActionsService corporateActions,
    AppEvents events,
    BackgroundSignals signals,
    IAppClock clock)
{
    public async Task<OperationResult<Transaction>> CreateAsync(Guid userId, TransactionInput input, CancellationToken ct = default)
    {
        var account = await access.GetEditableAsync(userId, input.BrokerAccountId, ct);
        var tx = new Transaction { OwnerUserId = userId, BrokerAccountId = account.Id, Source = "Manual", CreatedAtUtc = clock.UtcNow };
        await MapAsync(userId, account, input, tx, null, ct);
        var warnings = (await ValidateLedgerAsync(account, tx, null, checkLot: tx.LotKey is not null, ct)).ToList();
        // Np. ręcznie dodane akcje Lotosu sprzed połączenia z Orlenem - zamiana akcji z katalogu znanych połączeń.
        var conversions = await corporateActions.KnownConversionsAsync(userId, [tx.BrokerAccountId], [tx], null, warnings, ct);
        await transactions.AddAsync(tx, ct);
        if (conversions.Count > 0)
        {
            await transactions.AddRangeAsync(conversions, ct);
        }

        events.RaisePortfolioChanged(userId);
        if (tx.Type.IsAcquisition())
        {
            signals.RequestQuoteRefresh(); // instrument mógł właśnie wejść do portfela - pobierz notowania i historię
        }

        return new OperationResult<Transaction>(tx, warnings);
    }

    public async Task<OperationResult<Transaction>> UpdateAsync(Guid userId, Guid transactionId, TransactionInput input, CancellationToken ct = default)
    {
        var tx = await transactions.GetByIdAsync(transactionId, ct) ?? throw new DomainException("Operacja nie istnieje.");
        var account = await access.GetEditableAsync(userId, tx.BrokerAccountId, ct);
        if (input.BrokerAccountId != tx.BrokerAccountId)
        {
            account = await access.GetEditableAsync(userId, input.BrokerAccountId, ct);
        }

        var stored = StoredAmounts.Of(tx);
        var lotChoice = LotChoice.Of(tx);
        tx.BrokerAccountId = account.Id;
        await MapAsync(userId, account, input, tx, stored, ct);
        tx.UpdatedAtUtc = clock.UtcNow;
        // Wskazana partia sprawdzana, gdy zmieniło się coś, od czego zależy - poprawka notatki czy prowizji sprzedaży z importu, której partii
        // brak (ostrzeżenie księgi), przechodzi bez tego.
        var warnings = await ValidateLedgerAsync(account, tx, tx.Id, checkLot: tx.LotKey is not null && LotChoice.Of(tx) != lotChoice, ct);
        if (tx.OutsidePortfolio && await OutsideRefusalAsync(account, tx, ct) is not null)
        {
            (tx.OutsidePortfolio, tx.HolderLabel) = (false, null);
            warnings = [.. warnings, "Operacja nie jest już zakupem obligacji na zwykłym rachunku - partia wraca do portfela (bez etykiety)."];
        }

        await transactions.UpdateAsync(tx, ct);
        events.RaisePortfolioChanged(userId);
        return new OperationResult<Transaction>(tx, warnings);
    }

    /// <param name="allowShortage">Usunięcie mimo operacji, które zostaną bez pokrycia w partiach (po potwierdzeniu skutków z <see cref="GetDeletionProblemsAsync(Guid, Guid, CancellationToken)"/>).</param>
    public Task DeleteAsync(Guid userId, Guid transactionId, bool allowShortage = false, CancellationToken ct = default) =>
        DeleteAsync(userId, [transactionId], allowShortage, ct);

    /// <summary>
    /// Usunięcie wielu operacji naraz (zaznaczone w tabeli): skutki dla księgi liczone bez wszystkich naraz, jeden zapis - wszystkie albo
    /// żadna - i jedno zdarzenie zmiany portfela.
    /// </summary>
    /// <returns>Liczba usuniętych operacji.</returns>
    public async Task<int> DeleteAsync(Guid userId, IReadOnlyCollection<Guid> transactionIds, bool allowShortage = false, CancellationToken ct = default)
    {
        var removed = await EditableTransactionsAsync(userId, transactionIds, ct);
        if (!allowShortage && await DeletionProblemsAsync(userId, removed, ct) is { Count: > 0 } problems)
        {
            // Jak przy edycji: zakup pod późniejszą sprzedaż nie może zniknąć bez ostrzeżenia (sprzedaż bez kosztu w PIT-38).
            throw new DomainException((removed.Count == 1 ? "Bez tej operacji: " : "Bez tych operacji: ") + string.Join(" ", problems));
        }

        if (removed.Count > 0)
        {
            await transactions.ApplyChangesAsync(removed.Select(t => t.Id).ToList(), [], [], ct);
            events.RaisePortfolioChanged(userId);
        }

        return removed.Count;
    }

    /// <summary>Skutki usunięcia operacji dla księgi (sprzedaże i przeniesienia bez pokrycia) - do potwierdzenia przed usunięciem.</summary>
    public Task<IReadOnlyList<string>> GetDeletionProblemsAsync(Guid userId, Guid transactionId, CancellationToken ct = default) =>
        GetDeletionProblemsAsync(userId, [transactionId], ct);

    /// <summary>Skutki usunięcia wielu operacji naraz - księga bez nich wszystkich.</summary>
    public async Task<IReadOnlyList<string>> GetDeletionProblemsAsync(Guid userId, IReadOnlyCollection<Guid> transactionIds, CancellationToken ct = default) =>
        await DeletionProblemsAsync(userId, await EditableTransactionsAsync(userId, transactionIds, ct), ct);

    /// <summary>Operacje o podanych identyfikatorach (każda raz) - wszystkie z własnych kont użytkownika, który może zmieniać dane.</summary>
    private async Task<List<Transaction>> EditableTransactionsAsync(Guid userId, IReadOnlyCollection<Guid> transactionIds, CancellationToken ct)
    {
        var result = new List<Transaction>();
        var accounts = new HashSet<Guid>();
        foreach (var id in transactionIds.Distinct())
        {
            var tx = await transactions.GetByIdAsync(id, ct) ?? throw new DomainException("Operacja nie istnieje.");
            if (accounts.Add(tx.BrokerAccountId))
            {
                await access.GetEditableAsync(userId, tx.BrokerAccountId, ct);
            }

            result.Add(tx);
        }

        return result;
    }

    /// <param name="ownerUserId">Właściciel usuwanych operacji (zmieniać wolno tylko własne konta).</param>
    private async Task<IReadOnlyList<string>> DeletionProblemsAsync(Guid ownerUserId, IReadOnlyCollection<Transaction> removed, CancellationToken ct)
    {
        var owned = await accountRepository.GetByOwnerAsync(ownerUserId, ct);
        var existing = await transactions.GetByBrokerAccountsAsync(owned.Select(a => a.Id).ToList(), ct);
        var instrumentMap = (await instruments.GetByIdsAsync(existing
            .Where(t => t.InstrumentId is not null).Select(t => t.InstrumentId!.Value).Distinct().ToList(), ct)).ToDictionary(i => i.Id);
        var engine = new FifoEngine(new AccountCatalog(owned), instrumentMap, FxRateTable.Empty, ConversionMode.Valuation);
        var removedIds = removed.Select(t => t.Id).ToHashSet();
        return NewLedgerProblems(engine.Process(existing).Warnings, engine.Process(existing.Where(t => !removedIds.Contains(t.Id)).ToList()).Warnings)
            .Select(w => w.Message).Distinct().ToList();
    }

    /// <summary>
    /// Operacja nabycia partii z opisem i skutkami usunięcia - do potwierdzenia przy partii. Usuwana jest cała operacja,
    /// więc skutki to sprzedaże, przeniesienia i zamiany akcji, które bez niej zostaną bez pokrycia w partiach.
    /// </summary>
    public async Task<LotAcquisition> GetLotAcquisitionAsync(Guid userId, Lot lot, CancellationToken ct = default)
    {
        var (tx, account, description) = await LotAcquisitionAsync(userId, lot, ct);
        var owned = await accountRepository.GetByOwnerAsync(account.OwnerUserId, ct);
        var existing = await transactions.GetByBrokerAccountsAsync(owned.Select(a => a.Id).ToList(), ct);
        var instrumentMap = (await instruments.GetByIdsAsync(existing
            .Where(t => t.InstrumentId is not null).Select(t => t.InstrumentId!.Value).Distinct().ToList(), ct)).ToDictionary(i => i.Id);

        var engine = new FifoEngine(new AccountCatalog(owned), instrumentMap, FxRateTable.Empty, ConversionMode.Valuation);
        var before = engine.Process(existing).Warnings.Select(w => w.Message).ToHashSet();
        var effects = engine.Process(existing.Where(t => t.Id != tx.Id)).Warnings
            .Select(w => w.Message).Where(m => !before.Contains(m)).Distinct().ToList();
        return new LotAcquisition(tx, description, effects);
    }

    /// <summary>Usuwa operację nabycia partii - tylko taką, która utworzyła partię na tym samym rachunku i walorze.</summary>
    public async Task DeleteLotAcquisitionAsync(Guid userId, Lot lot, CancellationToken ct = default)
    {
        var (tx, _, _) = await LotAcquisitionAsync(userId, lot, ct);
        await transactions.DeleteAsync(tx.Id, ct);
        events.RaisePortfolioChanged(userId);
    }

    /// <summary>Najdłuższa etykieta partii poza portfelem.</summary>
    public const int HolderLabelMaxLength = 60;

    /// <summary>
    /// Partia obligacji poza portfelem (Opis.txt pkt 37: np. obligacje kupione dla dziecka) z etykietą - albo z powrotem w portfelu. Partia zostaje
    /// do wglądu, a wartość, wyniki, wskaźniki i podatek liczą się bez niej (<see cref="OutsidePortfolioLots"/>). Tylko nabycie obligacji na zwykłym
    /// rachunku: na IKE, IKZE, PPK, OKI i PPE to zawsze pieniądze właściciela, a zakup liczony jak wypłata zmieniałby limity wpłat i ulgę IKZE.
    /// </summary>
    /// <param name="acquisitionId">Operacja nabycia partii (<see cref="Lot.OpenTransactionId"/>).</param>
    public Task SetOutsidePortfolioAsync(Guid userId, Guid acquisitionId, bool outside, string? label, CancellationToken ct = default) =>
        SetOutsidePortfolioAsync(userId, [acquisitionId], outside, label, ct);

    /// <summary>
    /// To samo dla wielu partii naraz (zaznaczone w tabeli): wszystkie dostają tę samą etykietę albo wracają do portfela. Najpierw sprawdzenie
    /// wszystkich - odmowa przy jednej nie zmienia żadnej - potem jeden zapis i jedno zdarzenie zmiany portfela (strony przeliczają się raz).
    /// </summary>
    /// <returns>Liczba zmienionych partii (partie już w żądanym stanie się nie liczą).</returns>
    public async Task<int> SetOutsidePortfolioAsync(Guid userId, IReadOnlyCollection<Guid> acquisitionIds, bool outside, string? label,
        CancellationToken ct = default)
    {
        var holder = outside ? NormalizeHolderLabel(label) : null;
        var accounts = new Dictionary<Guid, BrokerAccount>();
        var changed = new List<Transaction>();
        foreach (var id in acquisitionIds.Distinct())
        {
            var tx = await transactions.GetByIdAsync(id, ct) ?? throw new DomainException("Operacja nie istnieje.");
            if (!accounts.TryGetValue(tx.BrokerAccountId, out var account))
            {
                accounts[tx.BrokerAccountId] = account = await access.GetEditableAsync(userId, tx.BrokerAccountId, ct);
            }

            if (outside && await OutsideRefusalAsync(account, tx, ct) is { } refusal)
            {
                throw new DomainException(refusal);
            }

            if (tx.OutsidePortfolio != outside || tx.HolderLabel != holder)
            {
                (tx.OutsidePortfolio, tx.HolderLabel, tx.UpdatedAtUtc) = (outside, holder, clock.UtcNow);
                changed.Add(tx);
            }
        }

        if (changed.Count > 0)
        {
            await transactions.ApplyChangesAsync([], changed, [], ct);
            events.RaisePortfolioChanged(userId);
        }

        return changed.Count;
    }

    /// <summary>Dlaczego operacji nie można oznaczyć jako poza portfelem; null - można.</summary>
    private async Task<string?> OutsideRefusalAsync(BrokerAccount account, Transaction tx, CancellationToken ct) =>
        !tx.Type.IsAcquisition() || tx.InstrumentId is not { } instrumentId
        || await instruments.GetByIdAsync(instrumentId, ct) is not { Type: InstrumentType.TreasuryBond or InstrumentType.Bond }
            ? "Poza portfelem można oznaczyć tylko zakup (albo przyjęcie) obligacji."
            : OutsideAccountRefusal(account);

    /// <summary>Rachunek z ulgą podatkową (IKE, IKZE, PPK, OKI, PPE) - obligacje na nim są zawsze właściciela; null - zwykły rachunek.</summary>
    public static string? OutsideAccountRefusal(BrokerAccount account) => account.Wrapper == AccountWrapper.Standard ? null
        : $"Obligacje na rachunku {account.Wrapper.DisplayName()} są zawsze Twoje - poza portfelem można oznaczyć tylko obligacje ze zwykłego rachunku.";

    /// <summary>Etykieta bez zbędnych odstępów; pusta - bez etykiety; za długa - <see cref="DomainException"/>.</summary>
    public static string? NormalizeHolderLabel(string? label)
    {
        var text = string.Join(' ', (label ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length > HolderLabelMaxLength
            ? throw new DomainException($"Etykieta może mieć najwyżej {HolderLabelMaxLength} znaków.")
            : text.Length == 0 ? null : text;
    }

    /// <summary>
    /// Operacja wskazana przez partię. FifoEngine zostawia w partii identyfikator pierwotnego nabycia przy przeniesieniu papierów
    /// (całej partii lub jej części) i przy zamianie akcji - wtedy jest to nabycie z innego konta albo innego waloru, którego
    /// nie wolno usuwać z poziomu tej partii.
    /// </summary>
    private async Task<(Transaction Transaction, BrokerAccount Account, string Description)> LotAcquisitionAsync(Guid userId, Lot lot, CancellationToken ct)
    {
        var tx = await transactions.GetByIdAsync(lot.OpenTransactionId, ct) ?? throw new DomainException("Operacja nabycia partii nie istnieje.");
        var account = await access.GetEditableAsync(userId, tx.BrokerAccountId, ct);
        var symbol = tx.InstrumentId is { } instrumentId ? (await instruments.GetByIdAsync(instrumentId, ct))?.Symbol : null;
        var description = $"{tx.Type.DisplayName()} {tx.Quantity:0.########} szt. {symbol} z {tx.Date:dd.MM.yyyy} (konto „{account.Name}”)";
        if (tx.InstrumentId != lot.InstrumentId || tx.SecuritiesAccountId != lot.SecuritiesAccountId || tx.BrokerAccountId != lot.BrokerAccountId)
        {
            var origin = tx.InstrumentId != lot.InstrumentId ? "powstała z zamiany akcji (połączenie spółek)" : "trafiła na ten rachunek przez przeniesienie papierów";
            throw new DomainException($"Partia {origin} i pochodzi z operacji: {description}. " +
                                      "Tej operacji nie można usunąć z poziomu partii - usuń lub popraw ją w historii operacji.");
        }

        return (tx, account, description);
    }

    public async Task<Transaction?> GetByIdAsync(Guid viewerId, Guid transactionId, CancellationToken ct = default)
    {
        var tx = await transactions.GetByIdAsync(transactionId, ct);
        if (tx is null)
        {
            return null;
        }

        await access.GetViewableAsync(viewerId, tx.BrokerAccountId, ct);
        return tx;
    }

    /// <summary>
    /// Partie waloru na rachunku papierów tuż przed sprzedażą z dnia <paramref name="date"/> (w kolejności FIFO) - do wskazania partii w formularzu.
    /// Partie z tym samym oznaczeniem (części jednej pozycji u brokera, partia przeniesiona i zwrócona) razem.
    /// </summary>
    /// <param name="saleId">Edytowana sprzedaż - jej samej nie liczy, a z kilku sprzedaży z tą samą chwilą bierze te zapisane przed nią.</param>
    public async Task<IReadOnlyList<SaleLot>> GetSaleLotsAsync(Guid userId, Guid brokerAccountId, Guid securitiesAccountId, Guid instrumentId, DateTime date,
        Guid? saleId = null, CancellationToken ct = default)
    {
        var account = await access.GetEditableAsync(userId, brokerAccountId, ct);
        var owned = await accountRepository.GetByOwnerAsync(account.OwnerUserId, ct);
        var existing = await transactions.GetByBrokerAccountsAsync(owned.Select(a => a.Id).ToList(), ct);
        var stored = existing.FirstOrDefault(t => t.Id == saleId);
        var sale = new Transaction
        {
            Id = stored?.Id ?? Guid.NewGuid(), Type = TransactionType.Sell, Date = date, CreatedAtUtc = stored?.CreatedAtUtc ?? clock.UtcNow,
            BrokerAccountId = account.Id, SecuritiesAccountId = securitiesAccountId, InstrumentId = instrumentId,
        };
        var instrumentMap = (await instruments.GetByIdsAsync(existing
            .Where(t => t.InstrumentId is not null).Select(t => t.InstrumentId!.Value).Distinct().ToList(), ct)).ToDictionary(i => i.Id);
        var engine = new FifoEngine(new AccountCatalog(owned), instrumentMap, FxRateTable.Empty, ConversionMode.Valuation);
        return LotsBefore(engine, existing.Where(t => t.Id != sale.Id), sale)
            .GroupBy(LotKeys.Of)
            .Select(g =>
            {
                var quantity = g.Sum(l => l.Quantity);
                return new SaleLot(g.Key, g.Min(l => l.OpenDate), quantity, g.Sum(l => l.UnitPrice * l.Quantity) / quantity, g.First().PriceCurrency,
                    LotKeys.BrokerName(g.Key));
            })
            .ToList();
    }

    /// <summary>Otwarte partie waloru sprzedaży na jej rachunku papierów tuż przed nią (kolejność księgi: data, nabycia przed zbyciami, chwila zapisu).</summary>
    private static IEnumerable<Lot> LotsBefore(FifoEngine engine, IEnumerable<Transaction> others, Transaction sale) => engine
        .Process(FifoEngine.Order(others.Append(sale)).TakeWhile(t => t.Id != sale.Id).ToList())
        .OpenLots.Where(l => l.SecuritiesAccountId == sale.SecuritiesAccountId && l.InstrumentId == sale.InstrumentId && !l.IsShort);

    public async Task<IReadOnlyList<TransactionView>> GetAsync(Guid viewerId, Guid ownerId, TransactionFilter? filter = null, CancellationToken ct = default)
    {
        filter ??= new TransactionFilter();
        var visible = await access.GetVisibleAccountsAsync(viewerId, ownerId, ct);
        var scope = filter.BrokerAccountId is { } only ? visible.Where(a => a.Id == only).ToList() : visible.ToList();
        if (scope.Count == 0)
        {
            return [];
        }

        var catalog = new AccountCatalog(visible);
        var list = await transactions.GetByBrokerAccountsAsync(scope.Select(a => a.Id).ToList(), ct);
        var instrumentIds = list.Where(t => t.InstrumentId is not null).Select(t => t.InstrumentId!.Value).Distinct().ToList();
        var instrumentMap = (await instrumentCatalog.GetAsync(ownerId, instrumentIds, ct)).ToDictionary(i => i.Id); // nazwy w wersji właściciela

        var scopeIds = scope.Select(a => a.Id).ToHashSet();
        var ordered = BalanceOrder(list);
        var sequence = ordered.Select((t, i) => (t.Id, i)).ToDictionary(x => x.Id, x => x.i);
        var balances = RunningBalances(ordered, scopeIds, catalog);
        // Od najnowszej, dokładnie odwrotnie niż saldo narastająco - pierwszy wiersz pokazuje saldo bieżące.
        var matching = list
            .Where(t => filter.InstrumentId is null || t.InstrumentId == filter.InstrumentId || t.RelatedInstrumentId == filter.InstrumentId)
            .Where(t => filter.Type is null || t.Type == filter.Type)
            .Where(t => filter.From is null || t.TradeDate >= filter.From)
            .Where(t => filter.To is null || t.TradeDate <= filter.To)
            .OrderByDescending(t => sequence[t.Id])
            .ToList();

        // Kursy NBP ładujemy wyłącznie, gdy wśród pasujących operacji są operacje w walucie obcej wymagające przeliczenia na PLN.
        IFxRateLookup fxTable = FxRateTable.Empty;
        var foreignNeedsNbp = matching
            .Select(t => (Tx: t, Currency: EffectiveCashCurrency(t, scopeIds), Cash: EffectiveCashEffect(t, scopeIds)))
            .Where(x => !Currencies.IsPln(x.Currency)
                        && (x.Cash != 0 || x.Tx.GrossAmount > 0 || x.Tx.Price > 0)
                        && !IsPlnCurrencyExchange(x.Tx))
            .ToList();
        if (foreignNeedsNbp.Count > 0)
        {
            var currencies = foreignNeedsNbp.Select(x => x.Currency).Distinct().ToList();
            var minDate = foreignNeedsNbp.Min(x => x.Tx.TradeDate);
            var maxDate = foreignNeedsNbp.Max(x => x.Tx.TradeDate);
            fxTable = await fx.GetTableAsync(currencies, minDate, maxDate, ensure: true, ct);
        }

        return matching
            .Select(t => ToView(t, scopeIds, catalog, instrumentMap, balances.GetValueOrDefault(t.Id), sequence[t.Id], fxTable))
            .ToList();
    }

    /// <summary>
    /// Ostatnie operacje bez liczenia salda narastająco - dla Pulpitu, gdzie potrzebnych jest kilka najnowszych wierszy
    /// bez wczytywania i odszyfrowywania całej historii transakcji.
    /// </summary>
    public async Task<IReadOnlyList<TransactionView>> GetRecentAsync(Guid viewerId, Guid ownerId, int limit, CancellationToken ct = default)
    {
        if (limit <= 0)
        {
            return [];
        }

        var visible = await access.GetVisibleAccountsAsync(viewerId, ownerId, ct);
        if (visible.Count == 0)
        {
            return [];
        }

        var catalog = new AccountCatalog(visible);
        var scopeIds = visible.Select(a => a.Id).ToHashSet();
        var list = await transactions.GetRecentByBrokerAccountsAsync(scopeIds, limit, ct);
        if (list.Count == 0)
        {
            return [];
        }

        var instrumentIds = list.Where(t => t.InstrumentId is not null).Select(t => t.InstrumentId!.Value).Distinct().ToList();
        var instrumentMap = (await instrumentCatalog.GetAsync(ownerId, instrumentIds, ct)).ToDictionary(i => i.Id);
        return list.Select((t, i) => ToView(t, scopeIds, catalog, instrumentMap, balance: null, sequence: list.Count - 1 - i, FxRateTable.Empty)).ToList();
    }

    private static TransactionView ToView(
        Transaction t,
        IReadOnlySet<Guid> scopeIds,
        AccountCatalog catalog,
        IReadOnlyDictionary<Guid, Instrument> instrumentMap,
        BalanceAfterOperation? balance,
        int sequence,
        IFxRateLookup fxTable)
    {
        var incoming = !scopeIds.Contains(t.BrokerAccountId);
        var balanceAccount = balance is not null ? catalog.CashAccounts.GetValueOrDefault(balance.Account) : null;
        var instrument = t.InstrumentId is { } i ? instrumentMap.GetValueOrDefault(i) : null;
        var cashEffect = incoming ? t.CounterCashEffect : t.CashEffect;
        var cashCurrency = incoming ? (t.CounterCurrency ?? t.Currency) : t.Currency;
        var resolvedFx = ResolveFx(t, instrument, cashEffect, cashCurrency, fxTable);
        return new TransactionView(
            t,
            catalog.BrokerAccounts.TryGetValue(t.BrokerAccountId, out var ba) ? ba.Name : "(konto niedostępne)",
            t.CashAccountId is { } c && catalog.CashAccounts.TryGetValue(c, out var ca) ? ca.Name : null,
            t.SecuritiesAccountId is { } s && catalog.SecuritiesAccounts.TryGetValue(s, out var sa) ? sa.Name : null,
            instrument,
            t.CounterCashAccountId is { } cc && catalog.CashAccounts.TryGetValue(cc, out var cca)
                ? $"{catalog.BrokerAccounts.GetValueOrDefault(cca.BrokerAccountId)?.Name} / {cca.Name}"
                : t.CounterSecuritiesAccountId is { } cs && catalog.SecuritiesAccounts.TryGetValue(cs, out var csa)
                    ? $"{catalog.BrokerAccounts.GetValueOrDefault(csa.BrokerAccountId)?.Name} / {csa.Name}"
                    : null,
            cashEffect)
        {
            Broker = ba?.Broker ?? BrokerKind.Other,
            Wrapper = ba?.Wrapper ?? AccountWrapper.Standard,
            AccountLabel = catalog.Labels.GetValueOrDefault(t.BrokerAccountId, "(konto niedostępne)"),
            BalanceAfter = balance?.Balance,
            Sequence = sequence,
            BalanceCurrency = balanceAccount?.Currency,
            BalanceAccountName = balanceAccount?.Name,
            OtherBalances = balance?.Others ?? [],
            CashCurrency = cashCurrency,
            CashEffectPln = resolvedFx.CashEffectPln,
            ExchangeRate = resolvedFx.ExchangeRate,
            ExchangeRatePair = resolvedFx.ExchangeRatePair,
            ExchangeRateDate = resolvedFx.ExchangeRateDate,
            ExchangeRateIsActual = resolvedFx.ExchangeRateIsActual,
            TradeFxRate = resolvedFx.TradeFxRate,
            TradeFxPair = resolvedFx.TradeFxPair,
        };
    }

    private static string EffectiveCashCurrency(Transaction t, IReadOnlySet<Guid> scopeIds) =>
        !scopeIds.Contains(t.BrokerAccountId) ? (t.CounterCurrency ?? t.Currency) : t.Currency;

    private static decimal EffectiveCashEffect(Transaction t, IReadOnlySet<Guid> scopeIds) =>
        !scopeIds.Contains(t.BrokerAccountId) ? t.CounterCashEffect : t.CashEffect;

    private static bool IsPlnCurrencyExchange(Transaction t) =>
        t.Type == TransactionType.CurrencyExchange
        && t.GrossAmount > 0
        && t.CounterAmount is > 0
        && !string.IsNullOrWhiteSpace(t.CounterCurrency)
        && (Currencies.IsPln(t.Currency) ^ Currencies.IsPln(t.CounterCurrency));

    private readonly record struct ResolvedFx(
        decimal? CashEffectPln,
        decimal? ExchangeRate,
        string? ExchangeRatePair,
        DateOnly? ExchangeRateDate,
        bool ExchangeRateIsActual,
        decimal? TradeFxRate,
        string? TradeFxPair);

    private static ResolvedFx ResolveFx(
        Transaction t,
        Instrument? instrument,
        decimal cashEffect,
        string cashCurrency,
        IFxRateLookup fxTable)
    {
        var normalizedCash = Currencies.Normalize(cashCurrency);
        var rawPriceCurrency = !string.IsNullOrWhiteSpace(t.PriceCurrency)
            ? t.PriceCurrency
            : t.Price > 0 ? instrument?.Currency : null;
        var normalizedPrice = string.IsNullOrWhiteSpace(rawPriceCurrency) ? null : Currencies.Normalize(rawPriceCurrency);

        // 1. Wymiana walut z udziałem PLN - faktyczny kurs wynika z wymienionych kwot.
        if (IsPlnCurrencyExchange(t))
        {
            var src = Currencies.Normalize(t.Currency);
            var dst = Currencies.Normalize(t.CounterCurrency);
            if (Currencies.IsPln(src))
            {
                var rate = Math.Round(t.GrossAmount / t.CounterAmount!.Value, 6, MidpointRounding.AwayFromZero);
                var pln = cashEffect == 0 ? (decimal?)null
                    : Currencies.IsPln(normalizedCash) ? cashEffect
                    : MoneyMath.Round2(t.GrossAmount);
                return new ResolvedFx(pln, rate, $"{dst}/PLN", null, true, null, null);
            }
            else
            {
                var exactRate = t.CounterAmount!.Value / t.GrossAmount;
                var rate = Math.Round(exactRate, 6, MidpointRounding.AwayFromZero);
                var pln = cashEffect == 0 ? (decimal?)null
                    : Currencies.IsPln(normalizedCash) ? cashEffect
                    : t.Fee == 0 ? -t.CounterAmount.Value
                    : MoneyMath.Round2(cashEffect * exactRate);
                return new ResolvedFx(pln, rate, $"{src}/PLN", null, true, null, null);
            }
        }

        // 2. Rachunek pieniężny w PLN (kwota operacji jest już w PLN).
        if (Currencies.IsPln(normalizedCash))
        {
            var pln = cashEffect == 0 ? (decimal?)null : cashEffect;
            // Walor w walucie obcej na rachunku PLN - pokazujemy faktyczny kurs z operacji (t.FxRate).
            if (normalizedPrice is not null && !Currencies.IsPln(normalizedPrice) && t.FxRate > 0 && t.FxRate != 1m)
            {
                return new ResolvedFx(pln, t.FxRate, $"{normalizedPrice}/PLN", null, true, null, null);
            }

            return new ResolvedFx(pln, null, null, null, false, null, null);
        }

        // 3. Operacje bez przepływu gotówki i bez ceny/kwoty (np. split, przeniesienie papierów) - bez kursu waluty.
        if (cashEffect == 0 && t.GrossAmount <= 0 && t.Price <= 0)
        {
            return default;
        }

        // 4. Operacja w walucie obcej - przeliczenie kursem średnim NBP z dnia operacji (lub ostatniego wcześniejszego).
        var quote = fxTable.GetRateOnOrBefore(normalizedCash, t.TradeDate);
        var plnAmount = cashEffect == 0 || quote is null ? (decimal?)null : MoneyMath.Round2(cashEffect * quote.Value.Rate);

        decimal? tradeFx = null;
        string? tradePair = null;
        if (t.Type == TransactionType.CurrencyExchange && t.GrossAmount > 0 && t.CounterAmount is > 0 && !string.IsNullOrWhiteSpace(t.CounterCurrency))
        {
            var src = Currencies.Normalize(t.Currency);
            var dst = Currencies.Normalize(t.CounterCurrency);
            if (src != dst)
            {
                tradeFx = Math.Round(t.CounterAmount.Value / t.GrossAmount, 6, MidpointRounding.AwayFromZero);
                tradePair = $"{src}/{dst}";
            }
        }
        else if (normalizedPrice is not null && normalizedPrice != normalizedCash && t.FxRate > 0 && t.FxRate != 1m)
        {
            tradeFx = t.FxRate;
            tradePair = $"{normalizedPrice}/{normalizedCash}";
        }

        return new ResolvedFx(
            plnAmount,
            quote?.Rate,
            quote is not null ? $"{normalizedCash}/PLN" : null,
            quote?.Date,
            false,
            tradeFx,
            tradePair);
    }

    private sealed record BalanceAfterOperation(Guid Account, decimal Balance, IReadOnlyList<CashBalanceAfter> Others);


    /// <summary>
    /// Kolejność salda narastająco: jak w silniku portfela, ale w tej samej chwili (np. operacje z samą datą) najpierw wpływy - wpłata na zakup
    /// przed kupnem, wykup przed zakupem w drodze zamiany - żeby saldo nie spadało chwilowo poniżej stanu, którego na rachunku nie było.
    /// </summary>
    private static List<Transaction> BalanceOrder(IEnumerable<Transaction> all) =>
        FifoEngine.Order(all).OrderBy(t => t.Date).ThenBy(t => t.CashEffect >= 0 ? 0 : 1).ToList();

    /// <summary>
    /// Saldo po każdej operacji (w kolejności <see cref="BalanceOrder"/>): narastająco na każdym rachunku pieniężnym. Wiersz pokazuje rachunek,
    /// którego dotyczy (przelew przychodzący z innego konta - rachunek docelowy), oraz salda pozostałych rachunków tego konta, które miały już operacje.
    /// </summary>
    private static Dictionary<Guid, BalanceAfterOperation> RunningBalances(IReadOnlyList<Transaction> ordered, HashSet<Guid> scopeIds, AccountCatalog catalog)
    {
        var running = new Dictionary<Guid, decimal>();
        var result = new Dictionary<Guid, BalanceAfterOperation>();
        foreach (var t in ordered)
        {
            if (t.CashAccountId is { } cash)
            {
                running[cash] = running.GetValueOrDefault(cash) + t.CashEffect;
            }

            if (t.CounterCashAccountId is { } counter)
            {
                running[counter] = running.GetValueOrDefault(counter) + t.CounterCashEffect;
            }

            var shown = scopeIds.Contains(t.BrokerAccountId) ? t.CashAccountId : t.CounterCashAccountId;
            if (shown is not { } account || !catalog.CashAccounts.TryGetValue(account, out var cashAccount))
            {
                continue;
            }

            var others = running.Where(r => r.Key != account)
                .Select(r => (Account: catalog.CashAccounts.GetValueOrDefault(r.Key), Balance: r.Value))
                .Where(x => x.Account?.BrokerAccountId == cashAccount.BrokerAccountId)
                .Select(x => new CashBalanceAfter(x.Account!.Name, x.Account.Currency, MoneyMath.Round2(x.Balance)))
                .OrderBy(o => o.Currency == Currencies.Pln ? 0 : 1).ThenBy(o => o.Currency)
                .ToList();
            result[t.Id] = new BalanceAfterOperation(account, MoneyMath.Round2(running[account]), others);
        }

        return result;
    }

    /// <summary>Operacje, których kwota brutto wynika z ilości, ceny i kursu (formularz nie ma dla nich pola kwoty).</summary>
    private static bool IsPricedTrade(TransactionType type) =>
        type is TransactionType.Buy or TransactionType.Sell or TransactionType.Redemption or TransactionType.DeliveryIn;

    /// <summary>
    /// Wartości operacji sprzed edycji. Formularz odsyła zapisany kurs i kwotę brutto (<see cref="TransactionInput.From"/>),
    /// choć dla kupna, sprzedaży, wykupu i przyjęcia papierów kwoty nie pokazuje - bez porównania z zapisem po poprawce
    /// ilości lub ceny zostałaby stara kwota, a saldo, koszt FIFO i PIT-38 liczyłyby się od niej. Kwota z dokumentu
    /// brokera (inna niż ilość × cena × kurs) zostaje, dopóki zmieniają się tylko pola, od których nie zależy.
    /// </summary>
    private sealed record StoredAmounts(TransactionType Type, Guid? InstrumentId, string? PriceCurrency, string Currency,
        decimal Quantity, decimal Price, decimal FxRate, decimal GrossAmount)
    {
        public static StoredAmounts Of(Transaction t) =>
            new(t.Type, t.InstrumentId, t.PriceCurrency, t.Currency, t.Quantity, t.Price, t.FxRate, t.GrossAmount);

        /// <summary>
        /// Odesłany zapisany kurs to „1” operacji gotówkowej albo dotyczy innej pary walut (zmiana rachunku lub instrumentu).
        /// Sama waluta ceny się nie liczy - import bez kursu NBP zostawia cenę w walucie rachunku z kursem 1.
        /// </summary>
        public bool IsStaleRate(decimal? rate, Transaction tx) =>
            rate == FxRate && (!IsPricedTrade(Type) || !SameCurrency(Currency, tx.Currency)
                               || InstrumentId != tx.InstrumentId && !SameCurrency(PriceCurrency, tx.PriceCurrency));

        /// <summary>Odesłana zapisana kwota nie odpowiada już ilości, cenie, kursowi, instrumentowi, rachunkowi lub rodzajowi.</summary>
        public bool IsStaleGross(decimal? gross, Transaction tx) =>
            gross == GrossAmount && (Type != tx.Type || InstrumentId != tx.InstrumentId || !SameCurrency(Currency, tx.Currency)
                                     || Quantity != tx.Quantity || Price != tx.Price || FxRate != tx.FxRate);

        private static bool SameCurrency(string? a, string? b) => Currencies.Normalize(a) == Currencies.Normalize(b);
    }

    /// <summary>Pola, od których zależy partia zdejmowana przez sprzedaż.</summary>
    private sealed record LotChoice(TransactionType Type, string? Key, Guid? SecuritiesAccountId, Guid? InstrumentId, DateTime Date, decimal Quantity)
    {
        public static LotChoice Of(Transaction t) => new(t.Type, t.LotKey, t.SecuritiesAccountId, t.InstrumentId, t.Date, t.Quantity);
    }

    private async Task MapAsync(Guid userId, BrokerAccount account, TransactionInput input, Transaction tx, StoredAmounts? stored, CancellationToken ct)
    {
        var sameType = stored is not null && tx.Type == input.Type;
        tx.Type = input.Type;
        tx.Date = input.Date;
        tx.SettlementDate = input.SettlementDate;
        tx.Note = string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim();
        tx.Fee = input.Fee;
        tx.Tax = input.Tax;
        // Zamiana dodana automatycznie liczy się z parytetu (FifoEngine.ReceivedShares) - poprawiona ręcznie liczba otrzymanych akcji (np. ułamek
        // rozliczony dopłatą) ma się liczyć, więc zamiana przestaje być automatyczna. Ponowny import jej nie dubluje - znane połączenia szukają
        // zamiany po walorze i rachunku papierów, nie po identyfikatorze.
        if (sameType && input.Type == TransactionType.Conversion && input.Quantity != tx.Quantity && KnownCorporateActions.IsAutomaticConversion(tx.ExternalId))
        {
            tx.ExternalId = tx.ExternalId![KnownCorporateActions.AutomaticConversionIdPrefix.Length..];
        }

        tx.Quantity = input.Type.RequiresInstrument() || input.Type == TransactionType.Split ? input.Quantity : 0;
        tx.Price = input.Price;
        // Wydzielenie (tylko z importu) zachowuje liczbę nowych akcji na akcję macierzystą.
        // Wypłata za akcje: mnożnik kosztu pozostałych akcji ma sens tylko razem z częścią kosztu przypisaną wypłacie.
        tx.CostShare = input.Type == TransactionType.CashInLieu ? input.CostShare : null;
        tx.SplitRatio = input.Type is TransactionType.Split or TransactionType.Conversion ? input.SplitRatio
            : input.Type == TransactionType.SpinOff ? tx.SplitRatio
            : input.Type == TransactionType.CashInLieu && input.CostShare is not null ? input.SplitRatio : null;
        tx.RelatedInstrumentId = input.Type == TransactionType.Conversion ? input.RelatedInstrumentId
            : input.Type == TransactionType.SpinOff ? tx.RelatedInstrumentId : null;
        // Partię wskazuje formularz sprzedaży i wykup obligacji z wiersza partii; inne operacje zachowują oznaczenie z importu (np. numer pozycji
        // XTB przy zakupie).
        tx.LotKey = input.Type is TransactionType.Sell or TransactionType.Redemption ? string.IsNullOrWhiteSpace(input.LotKey) ? null : input.LotKey.Trim()
            : sameType ? tx.LotKey : null;
        if (tx.LotKey is { Length: > 64 })
        {
            throw new DomainException("Nieprawidłowe oznaczenie partii.");
        }
        // Odsetki i wyniki pochodnych mogą wskazywać instrument (pole opcjonalne); podatek i zwrot zachowują spółkę z importu albo reguły.
        tx.InstrumentId = input.Type is TransactionType.Interest || input.Type.IsDerivativeResult() || input.Type.RequiresInstrument() ? input.InstrumentId
            : input.Type is TransactionType.Tax or TransactionType.TaxRefund && sameType ? tx.InstrumentId : null;
        tx.CashAccountId = input.Type.RequiresCashAccount() || input.Type == TransactionType.DeliveryIn ? input.CashAccountId : null;
        tx.SecuritiesAccountId = input.Type.RequiresSecuritiesAccount() ? input.SecuritiesAccountId : null;
        tx.CounterCashAccountId = null;
        tx.CounterSecuritiesAccountId = null;
        tx.CounterBrokerAccountId = null;
        tx.CounterAmount = null;
        tx.CounterCurrency = null;

        CashAccount? cash = null;
        if (tx.CashAccountId is { } cashId)
        {
            cash = account.CashAccounts.FirstOrDefault(c => c.Id == cashId)
                ?? throw new DomainException("Wybrany rachunek pieniężny nie należy do tego konta.");
        }

        if (tx.SecuritiesAccountId is { } secId && account.SecuritiesAccounts.All(s => s.Id != secId))
        {
            throw new DomainException("Wybrany rachunek papierów nie należy do tego konta.");
        }

        Instrument? instrument = null;
        if (tx.InstrumentId is { } instrumentId)
        {
            instrument = await instruments.GetByIdAsync(instrumentId, ct) is { } found && found.IsVisibleTo(account.OwnerUserId)
                ? found
                : throw new DomainException("Instrument nie istnieje."); // prywatny walor innego użytkownika - jak nieistniejący
            if (input.Type.RequiresSecuritiesAccount() && !instrument.Type.IsTradable())
            {
                throw new DomainException($"Instrumentem typu „{instrument.Type.DisplayName()}” nie można handlować.");
            }

            tx.PriceCurrency = instrument.Currency;
        }
        else
        {
            tx.PriceCurrency = null;
        }

        // Otwarcie i zamknięcie pozycji ma znaczenie dla opcji (pozycje wystawione) - u innych walorów zostaje puste. Wynik CFD zachowuje
        // oznaczenie zamknięcia pozycji z importu (do niego należą w podatkach koszty i swapy pozycji).
        tx.PositionEffect = instrument is { Type: InstrumentType.Option }
                            && input.Type is TransactionType.Buy or TransactionType.Sell or TransactionType.DeliveryIn or TransactionType.DeliveryOut
            ? input.Type is TransactionType.DeliveryIn or TransactionType.DeliveryOut && input.PositionEffect.IsClosing() ? PositionEffect.None : input.PositionEffect
            : input.Type is TransactionType.DerivativeGain or TransactionType.DerivativeLoss && input.PositionEffect == PositionEffect.Close
                ? PositionEffect.Close
                : PositionEffect.None;

        tx.Currency = cash?.Currency ?? instrument?.Currency ?? account.BaseCurrency;

        // Kurs przeliczenia waluty instrumentu na walutę rachunku.
        if (IsPricedTrade(input.Type) && instrument is not null)
        {
            tx.FxRate = Currencies.Normalize(instrument.Currency) == Currencies.Normalize(tx.Currency)
                ? 1m
                : input.FxRate is > 0 && stored?.IsStaleRate(input.FxRate, tx) != true
                    ? input.FxRate.Value
                    : await CrossRateAsync(instrument.Currency, tx.Currency, tx.TradeDate, ct);
            tx.GrossAmount = input.GrossAmount is > 0 && stored?.IsStaleGross(input.GrossAmount, tx) != true
                ? input.GrossAmount.Value
                : MoneyMath.Round2(tx.Quantity * tx.Price * tx.FxRate);
        }
        else
        {
            tx.FxRate = 1m;
            tx.GrossAmount = input.GrossAmount ?? 0m;
        }

        if (input.Type is TransactionType.CashTransfer or TransactionType.CurrencyExchange)
        {
            var counterCashId = input.CounterCashAccountId ?? throw new DomainException("Wskaż rachunek docelowy.");
            var counterAccount = await FindOwnAccountOfCashAsync(userId, counterCashId, account, ct);
            var counterCash = counterAccount.CashAccounts.First(c => c.Id == counterCashId);
            tx.CounterCashAccountId = counterCash.Id;
            tx.CounterBrokerAccountId = counterAccount.Id == account.Id ? null : counterAccount.Id;
            tx.CounterCurrency = counterCash.Currency;
            var sameCurrency = counterCash.Currency == tx.Currency;
            tx.Type = sameCurrency ? TransactionType.CashTransfer : TransactionType.CurrencyExchange;
            tx.CounterAmount = sameCurrency
                ? tx.GrossAmount
                : input.CounterAmount is > 0
                    ? input.CounterAmount
                    : MoneyMath.Round2(tx.GrossAmount * await CrossRateAsync(tx.Currency, counterCash.Currency, tx.TradeDate, ct));
        }

        if (input.Type == TransactionType.SecurityTransfer)
        {
            var targetId = input.CounterSecuritiesAccountId ?? throw new DomainException("Wskaż rachunek docelowy papierów.");
            var owned = await accountRepository.GetByOwnerAsync(userId, ct);
            var target = owned.FirstOrDefault(a => a.SecuritiesAccounts.Any(s => s.Id == targetId))
                ?? throw new DomainException("Rachunek docelowy nie należy do Ciebie.");
            tx.CounterSecuritiesAccountId = targetId;
            tx.CounterBrokerAccountId = target.Id == account.Id ? null : target.Id;
        }

        tx.Validate();
    }

    private async Task<BrokerAccount> FindOwnAccountOfCashAsync(Guid userId, Guid cashAccountId, BrokerAccount current, CancellationToken ct)
    {
        if (current.CashAccounts.Any(c => c.Id == cashAccountId))
        {
            return current;
        }

        var owned = await accountRepository.GetByOwnerAsync(userId, ct);
        return owned.FirstOrDefault(a => a.CashAccounts.Any(c => c.Id == cashAccountId))
            ?? throw new DomainException("Rachunek docelowy nie należy do Ciebie.");
    }

    /// <summary>Kurs krzyżowy z kursów średnich NBP (ile jednostek <paramref name="to"/> za 1 <paramref name="from"/>).</summary>
    public async Task<decimal> CrossRateAsync(string from, string to, DateOnly date, CancellationToken ct = default) =>
        await fx.GetCrossRateAsync(from, to, date, ct)
        ?? throw new DomainException($"Brak kursu NBP dla {from}/{to} na {date:yyyy-MM-dd} - podaj kurs ręcznie.");

    /// <summary>
    /// Sprawdza spójność księgi po zmianie: zbycie ponad stan blokuje zapis, ujemne saldo gotówki daje ostrzeżenie.
    /// </summary>
    /// <summary>
    /// Ostrzeżenia księgi, które pojawiły się po zmianie. Niedobory porównywane liczbowo per operacja: problemem jest tylko taki, który
    /// pojawił się albo wzrósł (dopisanie brakującej partii zmniejsza niedobór i zmienia tekst ostrzeżenia). Pozostałe - po operacji i treści.
    /// </summary>
    private static List<LedgerWarning> NewLedgerProblems(IReadOnlyList<LedgerWarning> before, IReadOnlyList<LedgerWarning> after)
    {
        static Dictionary<Guid, decimal> Shortages(IEnumerable<LedgerWarning> warnings) => warnings
            .Where(w => w.Shortage > 0 && w.TransactionId is not null)
            .GroupBy(w => w.TransactionId!.Value).ToDictionary(g => g.Key, g => g.Sum(w => w.Shortage));
        var shortageBefore = Shortages(before);
        var otherBefore = before.Where(w => w.Shortage == 0).Select(w => (w.TransactionId, w.Message)).ToHashSet();
        var grown = Shortages(after).Where(s => s.Value > shortageBefore.GetValueOrDefault(s.Key) + 0.0000001m).Select(s => s.Key).ToHashSet();
        return after.Where(w => w.Shortage > 0 ? grown.Contains(w.TransactionId!.Value) : !otherBefore.Contains((w.TransactionId, w.Message))).ToList();
    }

    /// <param name="checkLot">Sprzedaż ze wskazaną partią nową albo zmienioną: partia musi być na rachunku tuż przed sprzedażą i pokryć całą ilość.</param>
    private async Task<IReadOnlyList<string>> ValidateLedgerAsync(BrokerAccount account, Transaction candidate, Guid? replacedId, bool checkLot, CancellationToken ct)
    {
        var owned = await accountRepository.GetByOwnerAsync(account.OwnerUserId, ct);
        var catalog = new AccountCatalog(owned);
        var existing = await transactions.GetByBrokerAccountsAsync(owned.Select(a => a.Id).ToList(), ct);
        var instrumentMap = (await instruments.GetByIdsAsync(existing.Concat([candidate])
            .Where(t => t.InstrumentId is not null).Select(t => t.InstrumentId!.Value).Distinct().ToList(), ct)).ToDictionary(i => i.Id);

        var engine = new FifoEngine(catalog, instrumentMap, FxRateTable.Empty, ConversionMode.Valuation);
        var baseline = existing.Where(t => t.Id != replacedId).ToList();
        if (checkLot && candidate.LotKey is { } key)
        {
            var lots = LotsBefore(engine, baseline, candidate).Where(l => LotKeys.Matches(l, key)).ToList();
            var held = lots.Sum(l => l.Quantity);
            if (held < candidate.Quantity - 0.000000001m)
            {
                throw new DomainException(lots.Count == 0
                    ? $"Wskazanej partii nie ma na rachunku papierów w dniu sprzedaży ({candidate.Date:dd.MM.yyyy}) - wybierz inną albo najstarszą (FIFO)."
                    : $"Wskazana partia ma {held:0.########} szt. - zmniejsz ilość (resztę zapisz osobną sprzedażą) albo wybierz najstarszą partię (FIFO).");
            }
        }

        var before = engine.Process(existing).Warnings;
        var after = engine.Process(baseline.Append(candidate));

        // Wskazana partia innej sprzedaży zjedzona przez tę zmianę: tamta rozlicza się od najstarszej - ostrzeżenie, nie blokada.
        var allNew = NewLedgerProblems(before, after.Warnings);
        var newProblems = allNew.Where(p => !p.Advisory).ToList();
        if (newProblems.Count > 0)
        {
            var held = engine.Process(baseline.Where(t => t.Date <= candidate.Date))
                .QuantityOf(candidate.SecuritiesAccountId ?? Guid.Empty, candidate.InstrumentId ?? Guid.Empty);
            throw new DomainException($"Niewystarczająca liczba papierów na rachunku (stan na {candidate.Date:dd.MM.yyyy}: {held:0.####}). " +
                                      string.Join(" ", newProblems.Select(p => p.Message)));
        }

        var warnings = allNew.Where(p => p.Advisory).Select(p => p.Message).ToList();
        foreach (var cashId in new[] { candidate.CashAccountId, candidate.CounterCashAccountId }.OfType<Guid>())
        {
            var balance = after.CashBalance(cashId);
            if (balance < 0 && catalog.CashAccounts.TryGetValue(cashId, out var ca))
            {
                warnings.Add($"Saldo rachunku „{ca.Name}” jest ujemne ({balance:N2} {ca.Currency}). Sprawdź, czy nie brakuje wpłaty.");
            }
        }

        return warnings;
    }
}
