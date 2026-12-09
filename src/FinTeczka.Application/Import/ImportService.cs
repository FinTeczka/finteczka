using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Transactions;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Import;

/// <summary>Import operacji: parsowanie (podgląd), mapowanie kont, zapis z pominięciem duplikatów, wycofanie paczki.</summary>
public sealed class ImportService(
    IEnumerable<ITransactionImporter> importers,
    IBrokerAccountRepository accounts,
    ITransactionRepository transactions,
    IInstrumentRepository instruments,
    IPriceHistoryRepository prices,
    IImportBatchRepository batches,
    IUserRepository users,
    ImportRulesService rules,
    ImportSchemaService schemas,
    CorporateActionsService corporateActions,
    AccessService access,
    LogoService logos,
    InstrumentService instrumentService,
    FxService fx,
    BondService bonds,
    AppEvents events,
    BackgroundSignals signals,
    IAppClock clock,
    ILogger<ImportService> logger)
{
    public IReadOnlyList<ITransactionImporter> Importers => importers.OrderBy(i => i.IsMock).ThenBy(i => i.DisplayName).ToList();

    public ITransactionImporter GetImporter(string key) =>
        importers.FirstOrDefault(i => i.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
        ?? throw new DomainException($"Nieznany format importu: {key}");

    /// <summary>Formaty importu użytkownika: wbudowane i z jego schematów importu (Opis.txt pkt 49).</summary>
    public async Task<IReadOnlyList<ITransactionImporter>> GetImportersAsync(Guid userId, CancellationToken ct = default) =>
        [.. Importers, .. await schemas.GetImportersAsync(userId, ct)];

    /// <summary>Format po kluczu - wbudowany albo ze schematu właściciela („schema:{id}”).</summary>
    public async Task<ITransactionImporter> GetImporterAsync(string key, Guid? ownerUserId, CancellationToken ct = default) =>
        ImportSchemaService.SchemaId(key) is { } schemaId
            ? ownerUserId is { } owner ? await schemas.GetImporterAsync(owner, schemaId, ct) : throw new DomainException("Schemat importu należy do użytkownika.")
            : GetImporter(key);

    /// <summary>
    /// Konto w programie dla konta z pliku: ten sam numer rachunku u tego samego brokera, ta sama nazwa,
    /// jedyne konto tego brokera w tej walucie (albo z takim rachunkiem pieniężnym / kodem waluty w nazwie, bez sprzecznego numeru).
    /// </summary>
    public static BrokerAccount? FindExistingAccount(IReadOnlyCollection<BrokerAccount> accounts, ImportedBrokerAccount imported)
    {
        if (accounts.FirstOrDefault(x => x.Broker == imported.Broker && ImportNumbers.SameAccountNumber(x.AccountNumber, imported.AccountNumber)) is { } byNumber)
        {
            return byNumber;
        }

        if (accounts.FirstOrDefault(x => x.Name.Equals(imported.Name, StringComparison.OrdinalIgnoreCase)) is { } byName)
        {
            return byName;
        }

        if (imported.Broker == BrokerKind.Other)
        {
            return null;
        }

        static bool NumberConflicts(BrokerAccount x, ImportedBrokerAccount imp) =>
            !string.IsNullOrWhiteSpace(x.AccountNumber) && !string.IsNullOrWhiteSpace(imp.AccountNumber)
            && !ImportNumbers.SameAccountNumber(x.AccountNumber, imp.AccountNumber);

        var sameBroker = accounts.Where(x => x.Broker == imported.Broker && x.Wrapper == imported.Wrapper && !NumberConflicts(x, imported)).ToList();
        var baseCurrency = Currencies.Normalize(imported.BaseCurrency);
        var byCurrency = sameBroker.Where(x => Currencies.Normalize(x.BaseCurrency) == baseCurrency).ToList();
        if (byCurrency.Count == 1)
        {
            return byCurrency[0];
        }

        var byCash = sameBroker.Where(x => x.CashAccounts.Any(c => !c.IsArchived && Currencies.Normalize(c.Currency) == baseCurrency)).ToList();
        if (byCash.Count == 1)
        {
            return byCash[0];
        }

        var byNameCurrency = sameBroker.Where(x => ContainsCurrencyToken(x.Name, baseCurrency)).ToList();
        if (byNameCurrency.Count == 1)
        {
            return byNameCurrency[0];
        }

        return null;
    }

    public async Task<ImportParseResult> ParseAsync(string importerKey, Stream content, string fileName, CancellationToken ct = default)
    {
        try
        {
            var importer = GetImporter(importerKey);
            var parsed = await importer.ParseAsync(content, fileName, ct);
            ApplyRules(importer, parsed, importer.DefaultRules);
            return parsed;
        }
        catch (DomainException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Błąd parsowania pliku {File}", fileName);
            throw new DomainException($"Nie udało się odczytać pliku: {ex.Message}", ex);
        }
    }

    /// <summary>Parsowanie jednego lub kilku plików (np. osobne raporty rachunków walutowych XTB, dwa pliki mBanku).</summary>
    public async Task<ImportParseResult> ParseAsync(string importerKey, IReadOnlyList<ImportFile> files, CancellationToken ct = default) =>
        await ParseAsync(importerKey, files, null, ct);

    /// <summary>Parsowanie z regułami importu użytkownika - podgląd pokazuje operacje tak, jak zostaną zapisane.</summary>
    public async Task<ImportParseResult> ParseAsync(string importerKey, IReadOnlyList<ImportFile> files, Guid? ownerUserId, CancellationToken ct = default)
    {
        if (files.Count == 0)
        {
            throw new DomainException("Wybierz co najmniej jeden plik.");
        }

        try
        {
            var importer = await GetImporterAsync(importerKey, ownerUserId, ct);
            var expanded = ImportArchive.Expand(files, importer.FileExtensions);
            if (!importer.SupportsMultipleFiles && expanded.Count > 1)
            {
                throw new DomainException($"Format {importer.DisplayName} przyjmuje jeden plik naraz (w archiwum znaleziono: {expanded.Count}).");
            }

            var parsed = await importer.ParseFilesAsync(expanded, ct);
            ApplyRules(importer, parsed, ownerUserId is { } userId ? (await rules.GetAsync(userId, importer, ct)).Rules : importer.DefaultRules);
            return parsed;
        }
        catch (DomainException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Błąd parsowania plików {Files}", string.Join(", ", files.Select(f => f.FileName)));
            throw new DomainException($"Nie udało się odczytać pliku: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Rozpoznanie plików bez wybierania źródła: każdy format importu użytkownika (wbudowany i ze schematów) próbuje je odczytać - najpierw formaty
    /// z rozszerzeniem plików, a gdy żaden nie pasuje, pozostałe (np. CSV zapisany jako .txt). Pasuje format, który odczytał pliki bez błędu i znalazł
    /// w nich operacje albo stan rejestrów - zwykle jeden, kilka, gdy różni dostawcy mają ten sam format (wtedy wybiera użytkownik). Wynik jest
    /// z regułami użytkownika, jak z <see cref="ParseAsync(string, IReadOnlyList{ImportFile}, Guid?, CancellationToken)"/>, więc idzie wprost
    /// do podglądu. Importery demonstracyjne nie biorą udziału - generują operacje z każdego pliku.
    /// </summary>
    public async Task<ImportRecognition> RecognizeAsync(IReadOnlyList<ImportFile> files, Guid ownerUserId, CancellationToken ct = default)
    {
        if (files.Count == 0)
        {
            throw new DomainException("Wybierz co najmniej jeden plik.");
        }

        var formats = (await GetImportersAsync(ownerUserId, ct)).Where(i => !i.IsMock).ToList();
        var allFormats = formats.ToList();
        var hasZip = files.Any(f => ImportArchive.IsZip(f.FileName));
        var knownExtensions = formats.SelectMany(i => i.FileExtensions).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var expanded = ImportArchive.Expand(files, knownExtensions);
        var byExtension = formats.Where(i => expanded.All(f => i.FileExtensions.Contains(Path.GetExtension(f.FileName), StringComparer.OrdinalIgnoreCase))).ToList();
        var rejections = new List<string>();
        if (expanded.Count > 1)
        {
            rejections.AddRange(byExtension.Where(i => !i.SupportsMultipleFiles).Select(i => $"{i.DisplayName}: przyjmuje jeden plik naraz."));
            formats.RemoveAll(i => !i.SupportsMultipleFiles);
            byExtension.RemoveAll(i => !i.SupportsMultipleFiles);
        }

        var candidates = await TryFormatsAsync(byExtension, expanded, ownerUserId, rejections, ct);
        // Archiwum ZIP z mieszanymi rozszerzeniami (np. raporty .xlsx z XTB oraz towarzyszący readme.txt): próbujemy każdego formatu
        // na podzbiorze plików pasującym do jego rozszerzeń, tak jak przy wyborze źródła w kroku 2.
        if (candidates.Count == 0 && hasZip)
        {
            foreach (var format in allFormats.Except(byExtension))
            {
                var matching = expanded.Where(f => format.FileExtensions.Contains(Path.GetExtension(f.FileName), StringComparer.OrdinalIgnoreCase)).ToList();
                if (matching.Count == 0 || matching.Count > 1 && !format.SupportsMultipleFiles)
                {
                    continue;
                }

                candidates.AddRange(await TryFormatsAsync([format], matching, ownerUserId, rejections, ct));
            }
        }

        if (candidates.Count == 0)
        {
            // Powody odrzucenia tylko z formatów o tym rozszerzeniu - pozostałe nie są tu podpowiedzią.
            candidates = await TryFormatsAsync(formats.Except(byExtension), expanded, ownerUserId, null, ct);
        }

        return new ImportRecognition(candidates
            .OrderBy(c => c.Parsed.Warnings.Count + c.Parsed.Transactions.Count(t => t.IsUnclassified))
            .ThenByDescending(c => c.Parsed.Transactions.Count + c.Parsed.Holdings.Count)
            .ToList(), rejections);
    }

    private async Task<List<ImportCandidate>> TryFormatsAsync(IEnumerable<ITransactionImporter> formats, IReadOnlyList<ImportFile> files, Guid ownerUserId,
        List<string>? rejections, CancellationToken ct)
    {
        var found = new List<ImportCandidate>();
        foreach (var importer in formats)
        {
            try
            {
                var parsed = await importer.ParseFilesAsync(files, ct);
                if (parsed.Transactions.Count == 0 && parsed.Holdings.Count == 0)
                {
                    rejections?.Add($"{importer.DisplayName}: w pliku nie ma operacji, które ten format odczytuje.");
                    continue;
                }

                ApplyRules(importer, parsed, (await rules.GetAsync(ownerUserId, importer, ct)).Rules);
                found.Add(new ImportCandidate(importer, parsed));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Plik w innym formacie - zwykła odpowiedź importera, nie awaria (bez wpisu w dzienniku).
                rejections?.Add($"{importer.DisplayName}: {ex.Message}");
            }
        }

        return found;
    }

    /// <summary>Rodzaje operacji gotówkowych z reguł importu (użytkownika albo domyślnych) - podgląd i zapis widzą to samo.</summary>
    private static void ApplyRules(ITransactionImporter importer, ImportParseResult parsed, IReadOnlyList<ImportRule> ruleSet)
    {
        ImportRules.Apply(parsed, ruleSet);
        importer.AfterRules(parsed);
    }

    /// <summary>
    /// Podgląd przed zapisem: indeksy operacji z <see cref="ImportParseResult.Transactions"/>, które <see cref="CommitAsync"/> pominie jako
    /// zapisane wcześniej - po identyfikatorze (także składowych operacji scalonych i powtórzeń w tym samym imporcie), po treści przy
    /// drugim formacie tego samego brokera (<see cref="ImportParseResult.MatchExistingByContent"/>) i wykup wpisany wcześniej ręcznie.
    /// Operacje, które zapis zastąpi pełniejszą wersją (przeniesienie łączące dwie zapisane strony, większa odtworzona partia), nie są
    /// duplikatami. To szacunek do podglądu: bez dopasowania walorów do katalogu i bez reguły drugiej postaci transakcji
    /// (<see cref="ImportedTransaction.Counterpart"/>) - rozstrzyga zapis.
    /// </summary>
    public async Task<HashSet<int>> FindDuplicatesAsync(
        Guid ownerUserId,
        ImportParseResult parsed,
        IReadOnlyDictionary<string, Guid?> accountMapping,
        CancellationToken ct = default)
    {
        var duplicates = new HashSet<int>();
        if (parsed.Transactions.Count == 0)
        {
            return duplicates;
        }

        var ownedAccounts = await accounts.GetByOwnerAsync(ownerUserId, ct);
        var idsByAccount = new Dictionary<Guid, HashSet<string>>();
        // Identyfikatory dokładnie tak, jak są zapisane - strona przeniesienia zapisana jako osobna operacja zostanie zastąpiona przeniesieniem.
        var storedWhole = new HashSet<string>(StringComparer.Ordinal);
        foreach (var owned in ownedAccounts)
        {
            var rawIds = await transactions.GetExternalIdsAsync(owned.Id, ct);
            storedWhole.UnionWith(rawIds);
            idsByAccount[owned.Id] = rawIds.SelectMany(ImportedTransaction.IdParts).ToHashSet(StringComparer.Ordinal);
        }

        var existingGlobal = idsByAccount.Values.SelectMany(ids => ids).ToHashSet(StringComparer.Ordinal);
        // Klucze rachunków z pliku - jak w zapisie (cashMap, secMap): powtórzony klucz bierze ostatnie konto.
        var cashToAccountKey = new Dictionary<string, string>(StringComparer.Ordinal);
        var secToAccountKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var account in parsed.Accounts)
        {
            foreach (var cash in account.CashAccounts)
            {
                cashToAccountKey[cash.Key] = account.Key;
            }

            foreach (var securities in account.SecuritiesAccounts)
            {
                secToAccountKey[securities.Key] = account.Key;
            }
        }

        // Zapisane operacje są potrzebne tylko regułom porównującym treść - bez nich podgląd nie czyta całej historii właściciela.
        var compareContent = parsed.MatchExistingByContent
                             || parsed.Transactions.Any(t => t.IsReconstructedLot || t.Type == TransactionType.Redemption);
        var stored = compareContent ? await transactions.GetByBrokerAccountsAsync(ownedAccounts.Select(a => a.Id).ToList(), ct) : [];
        var storedInstruments = stored.Any(t => t.InstrumentId is not null) ? (await instruments.GetAllAsync(ct)).ToDictionary(i => i.Id) : [];
        var fileInstruments = parsed.Instruments.GroupBy(i => i.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var recreatedLots = stored.Where(t => t.Type == TransactionType.DeliveryIn && !string.IsNullOrWhiteSpace(t.ExternalId))
            .GroupBy(t => (t.BrokerAccountId, Id: t.ExternalId!)).ToDictionary(g => g.Key, g => g.First());
        var fileIds = parsed.MatchExistingByContent
            ? parsed.Transactions.Where(t => !string.IsNullOrWhiteSpace(t.ExternalId)).SelectMany(t => ImportedTransaction.LeafIds(t.ExternalId!)).ToHashSet(StringComparer.Ordinal)
            : [];
        var matchedStored = new HashSet<Transaction>();

        // Ten sam walor w pliku i w zapisanej operacji - po symbolu notowań, ISIN albo symbolu (podgląd nie dopasowuje walorów do katalogu).
        bool SameInstrument(Guid? storedId, string? fileKey)
        {
            if (storedId is null || fileKey is null)
            {
                return storedId is null && fileKey is null;
            }

            if (!storedInstruments.TryGetValue(storedId.Value, out var known) || !fileInstruments.TryGetValue(fileKey, out var fromFile))
            {
                return false;
            }

            return Same(known.QuoteSymbol, fromFile.QuoteSymbol) || Same(known.Isin, fromFile.Isin) || Same(known.Symbol, fromFile.Symbol);

            static bool Same(string? a, string? b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        var seenGlobal = new HashSet<string>(StringComparer.Ordinal);
        var seenByScope = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        for (var i = 0; i < parsed.Transactions.Count; i++)
        {
            var it = parsed.Transactions[i];
            if (it.IsUnclassified)
            {
                continue;
            }

            string? accountKey = null;
            if (it.CashKey is { } ck && cashToAccountKey.TryGetValue(ck, out var ak1))
            {
                accountKey = ak1;
            }
            else if (it.SecuritiesKey is { } sk && secToAccountKey.TryGetValue(sk, out var ak2))
            {
                accountKey = ak2;
            }

            Guid? targetId = accountKey is not null && accountMapping.TryGetValue(accountKey, out var mapped) ? mapped : null;
            HashSet<string>? existing = null;
            HashSet<string> seen;
            if (!parsed.ExternalIdsScopedToAccount)
            {
                existing = existingGlobal;
                seen = seenGlobal;
            }
            else
            {
                if (targetId is { } tid && idsByAccount.TryGetValue(tid, out var accIds))
                {
                    existing = accIds;
                }

                var scopeKey = targetId?.ToString("N") ?? $"new:{accountKey ?? ""}";
                if (!seenByScope.TryGetValue(scopeKey, out seen!))
                {
                    seenByScope[scopeKey] = seen = new HashSet<string>(StringComparer.Ordinal);
                }
            }

            bool IsKnown(string id) => (existing is not null && existing.Contains(id)) || seen.Contains(id);

            if (it.Parts is { Count: > 0 })
            {
                if (it.Parts.All(p => IsKnown(p.ExternalId)))
                {
                    duplicates.Add(i);
                    continue;
                }

                foreach (var part in it.Parts)
                {
                    seen.UnionWith(ImportedTransaction.LeafIds(part.ExternalId));
                }

                continue;
            }

            if (!string.IsNullOrWhiteSpace(it.ExternalId))
            {
                // Przeniesienie połączone z dwóch wyciągów zastępuje strony zapisane wcześniej jako osobne operacje - nie jest wtedy pomijane.
                var joins = it.Type is TransactionType.SecurityTransfer or TransactionType.CashTransfer or TransactionType.CurrencyExchange && !it.IsCancellation;
                var sides = ImportedTransaction.IdParts(it.ExternalId).Skip(1).ToList();
                // Odtworzona partia większa od zapisanej pod tym samym identyfikatorem zastępuje ją.
                var enlargesLot = it.IsReconstructedLot && targetId is { } lotAccount
                                  && recreatedLots.TryGetValue((lotAccount, it.ExternalId), out var storedLot) && it.Quantity > storedLot.Quantity;
                var isDuplicate = !enlargesLot
                                  && (IsKnown(it.ExternalId) || (sides.Count > 0 && sides.All(side => IsKnown(side) && !(joins && storedWhole.Contains(side)))));
                if (isDuplicate)
                {
                    duplicates.Add(i);
                    continue;
                }
            }

            if (targetId is { } account)
            {
                // Wykup wpisany wcześniej ręcznie: ten sam rachunek, walor, dzień i liczba - zapisany zostaje, z pliku nie dochodzi drugi.
                if (it.Type == TransactionType.Redemption && !string.IsNullOrWhiteSpace(it.ExternalId)
                    && stored.FirstOrDefault(t => t.BrokerAccountId == account && t.Type == TransactionType.Redemption && string.IsNullOrWhiteSpace(t.ExternalId)
                        && t.Date.Date == it.Date.Date && t.Quantity == it.Quantity && SameInstrument(t.InstrumentId, it.InstrumentKey)
                        && !matchedStored.Contains(t)) is { } manual)
                {
                    matchedStored.Add(manual);
                    duplicates.Add(i);
                    continue;
                }

                // Ta sama operacja z drugiego formatu tego brokera (inny identyfikator): rodzaj, dzień, walor, waluta, liczba i kwota.
                // Jedna zapisana operacja pokrywa jedną z pliku.
                if (parsed.MatchExistingByContent && !it.IsOpeningBalance
                    && stored.FirstOrDefault(t => t.BrokerAccountId == account && t.Type == it.Type && t.Date.Date == it.Date.Date
                        && t.Currency == it.Currency && t.GrossAmount == it.GrossAmount && t.Quantity == it.Quantity
                        && SameInstrument(t.InstrumentId, it.InstrumentKey) && !matchedStored.Contains(t)
                        && (string.IsNullOrWhiteSpace(t.ExternalId) || !ImportedTransaction.LeafIds(t.ExternalId).Any(fileIds.Contains))) is { } twin)
                {
                    matchedStored.Add(twin);
                    duplicates.Add(i);
                    continue;
                }
            }

            if (!string.IsNullOrWhiteSpace(it.ExternalId))
            {
                seen.UnionWith(ImportedTransaction.IdParts(it.ExternalId));
            }
        }

        return duplicates;
    }

    /// <summary>Importy jednego właściciela po kolei - równoległy (druga karta) odczytałby identyfikatory operacji przed zapisem pierwszego.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> CommitLocks = new();

    public async Task<ImportCommitResult> CommitAsync(ImportCommitRequest request, CancellationToken ct = default)
    {
        // Także przy mapowaniu na nowe konto - samo zablokowane pole w przeglądarce nie chroni konta demo (hasło jest publiczne).
        await access.EnsureCanModifyAsync(request.OwnerUserId, ct);
        var gate = CommitLocks.GetOrAdd(request.OwnerUserId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        var newAccounts = new List<Guid>();
        try
        {
            return await CommitCoreAsync(request, newAccounts, ct);
        }
        catch
        {
            // Nieudany import (np. brak notowań przy zamianie akcji) nie zostawia pustych kont - ponowna próba z mapowaniem
            // „Utwórz nowe konto” mnożyłaby je. Konta z operacjami (zapis się udał, błąd był później) zostają.
            foreach (var id in newAccounts)
            {
                if ((await transactions.GetByBrokerAccountsAsync([id], CancellationToken.None)).Count == 0)
                {
                    await accounts.DeleteAsync(id, CancellationToken.None);
                }
            }

            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<ImportCommitResult> CommitCoreAsync(ImportCommitRequest request, List<Guid> newAccounts, CancellationToken ct)
    {
        var parsed = request.Parsed;
        var warnings = new List<string>(parsed.Warnings);
        var summary = new List<string>();
        var createdAccounts = 0;
        var createdInstruments = 0;

        // 1) Konta: mapowanie na istniejące lub utworzenie nowych; rachunki dopasowane po walucie.
        var cashMap = new Dictionary<string, (BrokerAccount Account, CashAccount Cash)>();
        var secMap = new Dictionary<string, (BrokerAccount Account, SecuritiesAccount Securities)>();
        var resolvedAccounts = new Dictionary<Guid, BrokerAccount>();
        var startedWithoutNumber = new HashSet<Guid>();
        var changedAccounts = new HashSet<BrokerAccount>();
        // Rachunki ze stanem rejestrów (np. składka podstawowa i dodatkowa PPE) tylko po nazwie - każdy ma swój rachunek papierów.
        var holdingKeys = parsed.Holdings.Select(h => h.SecuritiesKey).ToHashSet(StringComparer.Ordinal);
        foreach (var imported in parsed.Accounts)
        {
            BrokerAccount account;
            var changed = false;
            if (request.AccountMapping.TryGetValue(imported.Key, out var targetId) && targetId is { } id)
            {
                if (!resolvedAccounts.TryGetValue(id, out account!))
                {
                    account = await access.GetEditableAsync(request.OwnerUserId, id, ct);
                    resolvedAccounts[id] = account;
                    if (string.IsNullOrWhiteSpace(account.AccountNumber))
                    {
                        startedWithoutNumber.Add(id);
                    }
                }

                // Konto założone bez numeru dostaje numer z importu; wspólne konto XTB dopisuje także numery kolejnych subkont walutowych.
                if ((startedWithoutNumber.Contains(id) || imported.Broker == BrokerKind.Xtb && account.Broker == BrokerKind.Xtb)
                    && !string.IsNullOrWhiteSpace(imported.AccountNumber))
                {
                    var currentNumbers = (account.AccountNumber ?? string.Empty)
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .ToList();
                    var incomingNumbers = imported.AccountNumber
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    foreach (var n in incomingNumbers)
                    {
                        if (!currentNumbers.Any(c => ImportNumbers.SameAccountNumber(c, n)))
                        {
                            currentNumbers.Add(n);
                            changed = true;
                        }
                    }

                    if (changed)
                    {
                        account.AccountNumber = string.Join(", ", currentNumbers);
                    }
                }
            }
            else
            {
                var wrapper = request.NewAccountWrappers.TryGetValue(imported.Key, out var w) ? w : imported.Wrapper;
                account = BrokerAccount.Create(request.OwnerUserId, imported.Name, imported.Broker, wrapper, imported.BaseCurrency);
                account.AccountNumber = imported.AccountNumber;
                account.CashAccounts.Clear();
                account.SecuritiesAccounts.Clear();
                await accounts.AddAsync(account, ct);
                newAccounts.Add(account.Id);
                createdAccounts++;
            }

            foreach (var c in imported.CashAccounts)
            {
                var cash = account.CashAccounts.FirstOrDefault(x => x.Currency == Currencies.Normalize(c.Currency) && !x.IsArchived);
                if (cash is null)
                {
                    cash = account.AddCashAccount(c.Currency, c.Name);
                    changed = true;
                }

                cashMap[c.Key] = (account, cash);
            }

            var refCashBySecKey = imported.SecuritiesAccounts.ToDictionary(
                s => s.Key,
                s => s.ReferenceCashKey is { } rk && cashMap.TryGetValue(rk, out var rc) ? rc.Cash : null,
                StringComparer.Ordinal);
            foreach (var s in imported.SecuritiesAccounts)
            {
                var refCash = refCashBySecKey[s.Key];
                var refCashId = refCash?.Id;
                var refCurrency = refCash?.Currency;
                var exactNameOnly = holdingKeys.Contains(s.Key)
                    || imported.SecuritiesAccounts.Count(other => refCashBySecKey[other.Key]?.Id == refCashId) > 1;
                var sec = account.SecuritiesAccounts.FirstOrDefault(x => x.Name.Equals(s.Name, StringComparison.OrdinalIgnoreCase))
                    ?? (exactNameOnly
                        ? null
                        : (refCashId is not null
                            ? account.SecuritiesAccounts.FirstOrDefault(x => x.DefaultCashAccountId == refCashId && !MentionsOtherCurrency(x.Name, refCurrency))
                            : null)
                        ?? (refCurrency is not null
                            ? account.SecuritiesAccounts.FirstOrDefault(x => ContainsCurrencyToken(x.Name, refCurrency))
                            : null)
                        ?? (imported.SecuritiesAccounts.Count > 1
                            ? null
                            : account.SecuritiesAccounts.FirstOrDefault(x =>
                                (refCashId is null || x.DefaultCashAccountId is null || x.DefaultCashAccountId == refCashId)
                                && (refCurrency is null || !MentionsOtherCurrency(x.Name, refCurrency)))));
                if (sec is null)
                {
                    sec = account.AddSecuritiesAccount(s.Name, refCashId);
                    changed = true;
                }

                secMap[s.Key] = (account, sec);
            }

            if (changed)
            {
                changedAccounts.Add(account);
            }
        }

        foreach (var modified in changedAccounts)
        {
            await accounts.UpdateAsync(modified, ct);
        }

        if (parsed.Holdings.Count > 0)
        {
            await EnsureNewestValuationAsync(parsed, secMap, ct);
        }

        // 2) Instrumenty: dopasowanie po symbolu notowań, ISIN, symbolu+giełdzie; potem wyszukiwarka notowań
        //    (ISIN / nazwa) - nowe instrumenty dostają od razu notowania i logo; w ostateczności tworzone z danych pliku.
        var instrumentMap = new Dictionary<string, Instrument>();
        var resolved = new Dictionary<string, Instrument?>(StringComparer.OrdinalIgnoreCase);
        var catalogIds = (await instruments.GetAllAsync(ct)).Select(i => i.Id).ToHashSet();
        var knownInstrumentIds = catalogIds.ToHashSet();
        // Katalog instrumentów i historia cen są wspólne dla wszystkich użytkowników - import zwykłego użytkownika nie zmienia
        // instrumentów, które były w katalogu przed nim (ich historii cen tylko dopisuje brakujące dni). Zmieniać je może administrator.
        IReadOnlySet<Guid> sharedIds = await users.GetByIdAsync(request.OwnerUserId, ct) is { IsAdmin: true, IsActive: true } ? new HashSet<Guid>() : catalogIds;
        var keptPrices = 0;
        var keptIsins = new SortedSet<string>(StringComparer.Ordinal);
        // Opcje na końcu - walor bazowy z tego samego pliku jest już wtedy dopasowany.
        foreach (var ii in parsed.Instruments.OrderBy(i => i.Option is not null))
        {
            // Obligacje skarbowe: seria z katalogu (lub z obligacjeskarbowe.pl), bez wyszukiwarki notowań.
            if (ii.Type == InstrumentType.TreasuryBond && Domain.Bonds.TreasuryBondSeries.TryParse(ii.Symbol, out _, out _))
            {
                var (bond, warning) = await bonds.EnsureSeriesForImportAsync(ii.Symbol, ct);
                if (warning is not null)
                {
                    warnings.Add(warning);
                }

                if (knownInstrumentIds.Add(bond.Id))
                {
                    createdInstruments++;
                }

                instrumentMap[ii.Key] = bond;
                continue;
            }

            // Baza główna i prywatne walory importującego (ponowny import pliku trafia na jego wcześniejszy walor) - nie cudze prywatne.
            Instrument? found = null;
            if (!string.IsNullOrWhiteSpace(ii.QuoteSymbol))
            {
                found = await instruments.GetByQuoteSymbolAsync(ii.QuoteSymbol, request.OwnerUserId, ct);
            }

            if (found is null && Isin.FromFile(ii.Isin) is { } fileIsin)
            {
                found = PickListing(await instruments.GetAllByIsinAsync(fileIsin, request.OwnerUserId, ct), ii);
            }

            // CFD i kontrakty po symbolu wśród instrumentów pochodnych - najstarszy walor o tym symbolu bywa akcją (Barrick „GOLD”),
            // którą odrzuca warunek niżej, a bez tego każdy import zakładałby kolejny instrument CFD.
            if (found is null && ii.Type.IsCashSettledDerivative())
            {
                found = await instruments.GetBySymbolOfTypeAsync(ii.Symbol, [InstrumentType.Cfd, InstrumentType.Future], request.OwnerUserId, ct);
            }

            // Opcja po symbolu z warunków („AAPL 17JAN25 200 C”) wśród opcji - opcje spoza USA nie mają symbolu notowań.
            if (found is null && ii.Option is not null)
            {
                found = await instruments.GetBySymbolOfTypeAsync(ii.Symbol, [InstrumentType.Option], request.OwnerUserId, ct);
            }

            // Fundusz bez notowań (PPE): skrót z pliku na tej samej „giełdzie” i ta sama nazwa - przy zbieżności skrótów dwóch funduszy kolejny
            // dostaje numer („GEN-KO-C-2”), bez wyszukiwarki online.
            var newSymbol = ii.Symbol;
            for (var n = 1; ii.WithoutQuotes && found is null && n <= 9; n++)
            {
                newSymbol = n == 1 ? ii.Symbol : $"{ii.Symbol}-{n}";
                if (await instruments.GetBySymbolAsync(newSymbol, ii.Exchange, request.OwnerUserId, ct) is not { } sameSymbol)
                {
                    break;
                }

                if (sameSymbol.Name.Equals(ii.Name, StringComparison.OrdinalIgnoreCase))
                {
                    found = sameSymbol;
                }
            }

            // Po samym symbolu tylko wtedy, gdy nie przeczy temu ISIN: sprzeczne ISIN-y to różne papiery (pseudo-symbol z nazwy „ISHARES”
            // nie skleja funduszy), a bez ISIN-u w katalogu potrzebna jest ta sama giełda albo waluta („ING” z NL w EUR nie trafi na ING BSK
            // z GPW) - inaczej wyszukiwarka online albo nowy instrument.
            if (found is null && !ii.WithoutQuotes && await instruments.GetBySymbolAsync(ii.Symbol, ii.Exchange, request.OwnerUserId, ct) is { } bySymbol
                && (string.IsNullOrWhiteSpace(ii.Isin)
                    || bySymbol.Isin is { Length: > 0 } catalogIsin && catalogIsin.Equals(ii.Isin.Trim(), StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(bySymbol.Isin)
                       && (ii.Exchange is not null || Currencies.Normalize(bySymbol.Currency) == Currencies.Normalize(ii.Currency))))
            {
                found = bySymbol;
            }

            if (found is not null && ii.Type.IsCashSettledDerivative() && !found.Type.IsCashSettledDerivative())
            {
                found = null; // kontrakt CFD na ropę to nie akcja ani ETF o tym samym symbolu
            }

            if (found is not null && (ii.Option is not null) != (found.Type == InstrumentType.Option))
            {
                found = null; // opcja na spółkę to nie jej akcje
            }

            // Opcja bez wyszukiwarki online: nazwa opcji pasowałaby do spółki bazowej, a symbol OCC zna tylko dostawca notowań.
            if (found is null && request.ResolveInstrumentsOnline && !ii.Type.IsCashSettledDerivative() && !ii.WithoutQuotes && ii.Option is null)
            {
                // CFD nie ma notowań w wyszukiwarce giełdowej - „OIL” dopasowałby się np. do funduszu USO.
                found = await ResolveOnlineAsync(ii, resolved, ct);
                if (found is not null && knownInstrumentIds.Add(found.Id))
                {
                    createdInstruments++; // wyszukiwarka mogła wskazać instrument, który już jest w katalogu
                }
            }

            if (found is not null && !await AddIsinAsync(found, ii, sharedIds.Contains(found.Id), ct))
            {
                keptIsins.Add(found.Symbol);
            }

            if (found is null)
            {
                // Z symbolem notowań z pliku (np. „PKN.WA”) - papier z rynku, do bazy głównej; bez niego - walor prywatny importującego
                // (Opis.txt pkt 32; administrator może go przenieść do bazy głównej albo scalić z walorem z Yahoo).
                found = new Instrument
                {
                    OwnerUserId = string.IsNullOrWhiteSpace(ii.QuoteSymbol) ? request.OwnerUserId : null,
                    CreatedByUserId = request.OwnerUserId,
                    Symbol = newSymbol.Trim().ToUpperInvariant(),
                    Name = string.IsNullOrWhiteSpace(ii.Name) ? ii.Symbol : ii.Name,
                    Currency = Currencies.Normalize(ii.Currency),
                    Type = ii.Type,
                    Isin = Isin.FromFile(ii.Isin),
                    QuoteSymbol = ii.QuoteSymbol,
                    Exchange = ii.Exchange,
                    NominalValue = ii.Type == InstrumentType.Bond ? ii.NominalValue : null,
                    // Kwit z Londynu: kraj z pliku i prefiks ISIN wskazują depozytariusza (GDR Samsunga - US), nie spółkę - kraj ustali rejestr spółek.
                    Country = DepositaryReceipts.IsLikelyLondonReceipt(ii.Type, ii.Exchange, ii.Currency) ? null
                        : Domain.Common.Countries.Normalize(ii.Country)
                          ?? (Isin.FromFile(ii.Isin) is { } isin ? Domain.Common.Countries.Normalize(isin[..2]) : null),
                };
                if (ii.Option is { } option)
                {
                    // Walor bazowy: z tego samego pliku albo z katalogu po symbolu notowań (akcje z USA - symbol jak u Yahoo).
                    var underlying = parsed.Instruments.FirstOrDefault(u => u.Option is null && u.Symbol.Equals(option.Underlying.Replace(' ', '.'), StringComparison.OrdinalIgnoreCase))
                        is { } inFile && instrumentMap.TryGetValue(inFile.Key, out var mapped)
                        ? mapped
                        : await instruments.GetByQuoteSymbolAsync(option.Underlying.Trim().Replace(' ', '-'), request.OwnerUserId, ct);
                    InstrumentService.SetOptionTerms(found, option, underlying);
                }

                await instruments.AddAsync(found, ct);
                createdInstruments++;
                try
                {
                    await logos.EnsureLogoAsync(found, ct: ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogDebug(ex, "Logo {Symbol}", found.Symbol);
                }
            }

            instrumentMap[ii.Key] = found;
            // Fundusz bez notowań: cena z pliku to jego wycena - zapisywana zawsze, najnowsza jako bieżąca cena (bez zmiany „dziś” - między
            // wycenami nie wiadomo, jak się zmieniała). Walor z bazy głównej zmienia tylko administrator.
            if (ii.WithoutQuotes && ii.Prices is { Count: > 0 } valuations && string.IsNullOrWhiteSpace(found.QuoteSymbol)
                && (found.OwnerUserId == request.OwnerUserId || !sharedIds.Contains(found.Id))
                && valuations.MaxBy(p => p.Date) is var latest && (found.LastPriceTimeUtc is not { } pricedAt || DateOnly.FromDateTime(pricedAt) <= latest.Date))
            {
                found.LastPrice = latest.Close;
                found.PreviousClose = null;
                found.LastPriceTimeUtc = latest.Date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
                found.QuoteUpdatedAtUtc = clock.UtcNow;
                await instruments.UpdateAsync(found, ct);
            }

            // Opcja: kurs z raportu brokera (pozycje na koniec okresu) uzupełnia notowania - dni bez notowań, a bez bieżącego kursu także kurs.
            if (ii.Option is not null && ii.Prices is { Count: > 0 } marks && found.LastPrice is null && !found.IsExpiredOption(clock.Today)
                && (!sharedIds.Contains(found.Id) || found.OwnerUserId == request.OwnerUserId) && marks.MaxBy(p => p.Date) is var mark)
            {
                found.LastPrice = mark.Close;
                found.LastPriceTimeUtc = mark.Date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
                found.QuoteUpdatedAtUtc = clock.UtcNow;
                await instruments.UpdateAsync(found, ct);
            }

            if ((request.ImportPriceHistory || ii.WithoutQuotes || ii.Option is not null) && ii.Prices is { Count: > 0 } history
                && (string.IsNullOrWhiteSpace(found.QuoteSymbol) || ii.Option is not null))
            {
                var points = history.Select(p => new PricePoint { InstrumentId = found.Id, Date = p.Date, Close = p.Close }).ToList();
                if (sharedIds.Contains(found.Id) && !(ii.WithoutQuotes && found.OwnerUserId == request.OwnerUserId))
                {
                    // Wspólna historia cen: dopisujemy tylko brakujące dni, zapisanych notowań nie nadpisujemy (wycenę własnego funduszu bez notowań - tak).
                    var saved = (await prices.GetAsync(found.Id, ct: ct)).ToDictionary(p => p.Date, p => p.Close);
                    keptPrices += points.Count(p => saved.TryGetValue(p.Date, out var close) && close != p.Close);
                    points = points.Where(p => !saved.ContainsKey(p.Date)).ToList();
                }

                if (points.Count > 0)
                {
                    await prices.UpsertAsync(points, ct);
                }
            }
        }

        if (keptPrices > 0)
        {
            warnings.Add($"Pominięto {keptPrices} notowań z pliku innych niż zapisane już w katalogu - historia cen jest wspólna dla wszystkich " +
                         "użytkowników, zmienić ją może administrator.");
        }

        if (keptIsins.Count > 0)
        {
            warnings.Add($"Nie uzupełniono ISIN-u instrumentów z katalogu ({keptIsins.Count}): {string.Join(", ", keptIsins.Take(5))} - katalog instrumentów " +
                         "jest wspólny dla wszystkich użytkowników, ISIN i kraj emitenta uzupełnić może administrator.");
        }

        // Stan rejestrów bez historii operacji (PPE) - operacje względem stanu konta na dzień wyceny, po rozpoznaniu kont i funduszy.
        var holdingTransactions = parsed.Holdings.Count > 0
            ? await HoldingTransactionsAsync(request, cashMap, secMap, instrumentMap, summary, ct)
            : [];

        // 3) Transakcje
        var batch = new ImportBatch
        {
            OwnerUserId = request.OwnerUserId,
            Source = parsed.Source,
            FileName = request.FileName,
            ImportedAtUtc = clock.UtcNow,
        };
        // Duplikaty wykrywamy we wszystkich kontach właściciela - ponowny import do nowego konta też je rozpozna. Identyfikatory
        // unikalne tylko w obrębie konta (uniwersalny CSV, obligacje) porównujemy z kontem docelowym operacji - inaczej import
        // drugiego konta pominąłby jego operacje o takich samych numerach.
        var ownedAccounts = await accounts.GetByOwnerAsync(request.OwnerUserId, ct);
        var idsByAccount = new Dictionary<Guid, HashSet<string>>();
        foreach (var owned in ownedAccounts)
        {
            idsByAccount[owned.Id] = (await transactions.GetExternalIdsAsync(owned.Id, ct)).SelectMany(ImportedTransaction.IdParts).ToHashSet(StringComparer.Ordinal);
        }

        var existingIds = idsByAccount.Values.SelectMany(ids => ids).ToHashSet(StringComparer.Ordinal);
        HashSet<string> KnownIds(Guid accountId)
        {
            if (!parsed.ExternalIdsScopedToAccount)
            {
                return existingIds;
            }

            if (!idsByAccount.TryGetValue(accountId, out var ids))
            {
                idsByAccount[accountId] = ids = new HashSet<string>(StringComparer.Ordinal);
            }

            return ids;
        }

        var inOtherAccounts = 0;

        var ownedTransactions = await transactions.GetByBrokerAccountsAsync(ownedAccounts.Select(a => a.Id).ToList(), ct);
        // Strony przeniesień zapisane wcześniej, bez drugiej strony (np. wyciąg U75 zaimportowany przed wyciągiem U15).
        var openLegs = ownedTransactions
            .Where(t => ImportTransfers.ParseLeg(t.ExternalId) is not null && (ImportTransfers.IsOutgoing(t.Type) || ImportTransfers.IsIncoming(t.Type)))
            .ToList();
        // Partie odtworzone z arkusza pozycji nowszego raportu - zastąpi je zakup ze starszego raportu (z numerem tej pozycji) na tym samym
        // rachunku (identyfikatory partii bywają takie same na różnych rachunkach, np. ta sama seria obligacji z tego samego dnia w IKE i poza nim).
        var recreatedLots = ownedTransactions.Where(t => t.Type == TransactionType.DeliveryIn && !string.IsNullOrWhiteSpace(t.ExternalId))
            .GroupBy(t => (t.BrokerAccountId, Id: t.ExternalId!)).ToDictionary(g => g.Key, g => g.First());
        var replacedLots = 0;
        var enlargedLots = 0;
        var joinedTransfers = new List<Transaction>();
        var replacedMerged = 0;
        var readDifferently = 0;
        var cancelled = 0;
        var replacedLegs = 0;
        var filledLotKeys = 0;
        // Operacje zapisane drugi raz pod dawnym identyfikatorem (ImportedTransaction.LegacyIds), usunięte przy ponownym imporcie.
        var removedLegacyTwins = 0;
        // Operacje z walorem z zapisanej partii (ImportedTransaction.InstrumentFromLot), których otwarcia nie ma w programie.
        var missingLots = new List<string>();
        var lotInstruments = new Dictionary<Guid, Instrument?>();
        var convertedToCashInLieu = new List<string>();
        var (replacedCounterparts, duplicateCounterparts) = (0, 0);
        var matchedCounterparts = new HashSet<Transaction>();
        // Zapisane operacje, które pokryły już operację z pliku rozpoznaną po treści (ImportParseResult.MatchExistingByContent).
        var matchedByContent = new HashSet<Transaction>();
        // Wykupy wpisane ręcznie, które pokryły już wykup z pliku.
        var matchedManualRedemptions = new HashSet<Transaction>();
        var manualRedemptionDifferences = new List<string>();
        var contentDifferences = new List<string>();
        // Zapisana operacja o identyfikatorze z tego pliku jest tą operacją z pliku - nie pokrywa drugiej, takiej samej z treści
        // (np. dwie jednakowe wpłaty jednego dnia, z których jedna doszła w nowszym raporcie).
        var fileIds = parsed.MatchExistingByContent
            ? parsed.Transactions.Where(t => !string.IsNullOrWhiteSpace(t.ExternalId)).SelectMany(t => ImportedTransaction.LeafIds(t.ExternalId!)).ToHashSet(StringComparer.Ordinal)
            : [];
        // Druga postać transakcji (BOSSA) dotyczy tego samego waloru: ten sam instrument albo ISIN, gdy oba są rozpoznane (ISIN albo symbol
        // notowań) - dwie spółki kupione za tę samą kwotę to różne transakcje. Walor znany tylko z nazwy (np. fundusz z samej historii transakcji,
        // pseudo-symbol „ISHARES”) i operacja bez waloru niczemu nie przeczą.
        var counterpartInstruments = new Dictionary<Guid, Instrument?>();
        async Task<bool> SameSecurityAsync(Transaction stored, Instrument? imported)
        {
            if (imported is null || stored.InstrumentId is not { } storedId || storedId == imported.Id)
            {
                return true;
            }

            if (!counterpartInstruments.TryGetValue(storedId, out var other))
            {
                counterpartInstruments[storedId] = other = await instruments.GetByIdAsync(storedId, ct);
            }

            static bool Recognized(Instrument i) => !string.IsNullOrWhiteSpace(i.Isin) || !string.IsNullOrWhiteSpace(i.QuoteSymbol);
            return other is null || !Recognized(other) || !Recognized(imported)
                   || other.Isin is { Length: > 0 } isin && string.Equals(isin, imported.Isin, StringComparison.OrdinalIgnoreCase);
        }

        var toUpdate = new List<Transaction>();
        // Zapisane operacje rozpoznane po treści z dopisanym identyfikatorem z tego raportu (bez paczki importu).
        var aliased = new List<Transaction>();
        var toDelete = new List<Transaction>();
        // Stan sprzed importu operacji wcześniejszych paczek zmienianych przez ten import - wycofanie paczki go przywróci.
        var updatedBefore = new List<Transaction>();
        int joined = 0, unpairedIn = 0, unpairedOut = 0, withinAccount = 0;

        var toAdd = new List<Transaction>();
        var crossRates = new Dictionary<(string, string, DateOnly), decimal?>();
        var skipped = 0;
        var order = 0;
        var skippedOpening = parsed.Transactions.Count(t => t.IsOpeningBalance && !request.IncludeOpeningBalances);
        if (skippedOpening > 0)
        {
            warnings.Add($"Pominięto {skippedOpening} pozycji stanu początkowego (saldo/pozycje sprzed okresu raportu) - zaznacz opcję, aby je dodać.");
        }

        // Nierozpoznane operacje zapisujemy dopiero, gdy reguła importu ustali ich rodzaj.
        var unclassified = parsed.Transactions.Where(t => t.IsUnclassified).ToList();
        if (unclassified.Count > 0)
        {
            warnings.Add($"Pominięto nierozpoznane operacje ({unclassified.Count}): {string.Join(", ", unclassified.Select(t => $"„{t.SourceLabel}”").Distinct().Take(5))} " +
                         "- dodaj regułę importu, aby je zapisać.");
        }

        foreach (var parsedTx in parsed.Transactions.Where(t => (request.IncludeOpeningBalances || !t.IsOpeningBalance) && !t.IsUnclassified)
                     .Concat(holdingTransactions).OrderBy(t => t.Date))
        {
            var it = parsedTx;
            var (account, cash) = it.CashKey is { } ck && cashMap.TryGetValue(ck, out var cm) ? cm : (null!, null);
            var (secAccount, sec) = it.SecuritiesKey is { } sk && secMap.TryGetValue(sk, out var sm) ? sm : (null!, null);
            var owner = account ?? secAccount;
            if (owner is null)
            {
                warnings.Add($"{it.Date:yyyy-MM-dd} {it.Type.DisplayName()}: brak rachunku - pominięto.");
                continue;
            }

            // Operacja złożona (przeniesienie z dwóch wyciągów) jest duplikatem, gdy znamy ją całą albo obie jej strony.
            var known = KnownIds(owner.Id);
            // Przeniesienie połączone z dwóch wyciągów, którego strona jest zapisana z wcześniejszego importu pojedynczego wyciągu
            // (przyjęcie na koncie docelowym albo wydanie ze źródłowego) - zapisana strona jest zastępowana przeniesieniem,
            // inaczej papiery i gotówka byłyby policzone dwa razy. Obie strony zapisane osobno też zastępuje przeniesienie (nie jest
            // wtedy duplikatem). Zastępowane operacje usuwamy dopiero razem z zapisem przeniesienia.
            List<Transaction> replacedSides = [];
            if (it.Type is TransactionType.SecurityTransfer or TransactionType.CashTransfer or TransactionType.CurrencyExchange && request.SkipDuplicates
                && !it.IsCancellation
                && it.ExternalId is { } transferId && ImportedTransaction.LeafIds(transferId).ToList() is { Count: > 1 } transferSides)
            {
                replacedSides = ownedTransactions.Where(t => !toDelete.Contains(t) && t.ExternalId is { } e && transferSides.Contains(e)).ToList();
            }

            List<Transaction> replacedOverlap = [];
            List<Transaction> removedFromImport = [];

            // Operacja scalona z wierszy raportu (wynik CFD ze swapami, dywidenda z podatkiem i korektami): operacje z jej składowymi
            // zapisane z nakładającego się raportu są zastępowane pełniejszą wersją albo uzupełniane o brakujące składowe.
            if (it.Parts is { Count: > 0 } && request.SkipDuplicates)
            {
                var partIds = it.Parts.Select(p => p.ExternalId).ToHashSet(StringComparer.Ordinal);
                var matching = partIds.Concat(it.LegacyIds ?? []).ToHashSet(StringComparer.Ordinal);
                bool Overlaps(Transaction t) => t.BrokerAccountId == owner.Id && t.ExternalId is { } e && ImportedTransaction.LeafIds(e).Any(matching.Contains);
                var storedOverlap = ownedTransactions.Where(t => !toDelete.Contains(t) && Overlaps(t)).ToList();
                var addedOverlap = toAdd.Where(Overlaps).ToList();
                if (storedOverlap.Count + addedOverlap.Count > 0)
                {
                    var overlap = storedOverlap.Concat(addedOverlap).ToList();
                    var covered = overlap.SelectMany(t => ImportedTransaction.LeafIds(t.ExternalId!)).ToHashSet(StringComparer.Ordinal);
                    if (partIds.All(covered.Contains))
                    {
                        // Wynik i koszty CFD zapisane przed obsługą numerów pozycji: ponowny import uzupełnia numer pozycji, a operacji
                        // z wynikiem - oznaczenie zamknięcia (do niego należą w podatkach koszty i swapy pozycji z innych raportów).
                        if (it.Type is TransactionType.DerivativeGain or TransactionType.DerivativeLoss && it.LotKey is { } positionKey)
                        {
                            var resultIds = it.Parts.Where(p => !p.IsCost).Select(p => p.ExternalId).ToHashSet(StringComparer.Ordinal);
                            foreach (var stored in storedOverlap.Where(t => t.Type is TransactionType.DerivativeGain or TransactionType.DerivativeLoss))
                            {
                                var closes = it.PositionEffect == PositionEffect.Close && ImportedTransaction.LeafIds(stored.ExternalId!).Any(resultIds.Contains);
                                if (stored.LotKey is not null && (!closes || stored.PositionEffect == PositionEffect.Close))
                                {
                                    continue;
                                }

                                if (!toUpdate.Contains(stored))
                                {
                                    updatedBefore.Add(ImportBatchSnapshot.Copy(stored));
                                    toUpdate.Add(stored);
                                }

                                stored.LotKey ??= positionKey;
                                stored.PositionEffect = closes ? PositionEffect.Close : stored.PositionEffect;
                                filledLotKeys++;
                            }
                        }

                        skipped++;
                        continue;
                    }

                    if (overlap.All(t => ImportedTransaction.LeafIds(t.ExternalId!).All(matching.Contains)))
                    {
                        // Nowsza wersja zawiera wszystko, co zapisano wcześniej (i więcej) - zastępuje tamte operacje (po jej zapisie).
                        (replacedOverlap, removedFromImport) = (storedOverlap, addedOverlap);
                    }
                    else if (WithoutKnownParts(it, covered) is { } remaining)
                    {
                        it = remaining;
                    }
                    else
                    {
                        if (it.Type == TransactionType.Dividend)
                        {
                            warnings.Add($"{it.Date:yyyy-MM-dd} dywidenda: korekta z nakładającego się raportu zmniejsza zapisany przychód - zweryfikuj operację ręcznie.");
                        }

                        skipped++;
                        continue;
                    }
                }
            }

            // Operacja zapisana wcześniejszą wersją importera pod innym identyfikatorem (np. schemat: ujemne odsetki dawniej jako przychód,
            // liczba z przecinkiem tysięcy jako ułamek; XTB: numer pozycji czytany dawniej jako „1800000001.0”) - zastępuje ją ta odczytana
            // teraz, zamiast dojść obok niej. Gdy operacja jest już zapisana także pod obecnym identyfikatorem (albo zastępuje ją większa
            // partia), dawny zapis jest jej powtórzeniem i znika - niżej.
            List<Transaction> replacedLegacy = [];
            if (it.Parts is not { Count: > 0 } && it.LegacyIds is { Count: > 0 } legacyIds && request.SkipDuplicates
                && !string.IsNullOrWhiteSpace(it.ExternalId))
            {
                var legacy = legacyIds.ToHashSet(StringComparer.Ordinal);
                replacedLegacy = ownedTransactions.Where(t => t.BrokerAccountId == owner.Id && !toDelete.Contains(t) && t.ExternalId is { } e && legacy.Contains(e)).ToList();
            }

            // Odtworzona partia z większym wolumenem niż zapisana pod tym samym identyfikatorem - zastępuje ją (mniejszą lub równą pomijamy).
            var smallerLot = it.IsReconstructedLot && request.SkipDuplicates && it.ExternalId is { } lotId
                && recreatedLots.TryGetValue((owner.Id, lotId), out var storedLot) && !toDelete.Contains(storedLot)
                && it.Quantity > storedLot.Quantity
                    ? storedLot
                    : null;
            // Strona znana tylko z operacji zastępowanej przez ten import nie czyni przeniesienia duplikatem.
            if (!string.IsNullOrWhiteSpace(it.ExternalId) && request.SkipDuplicates && smallerLot is null
                && (known.Contains(it.ExternalId) || ImportedTransaction.IdParts(it.ExternalId).Skip(1).ToList() is { Count: > 0 } sides
                    && sides.All(s => known.Contains(s) && replacedSides.All(r => r.ExternalId != s))))
            {
                var leaves = ImportedTransaction.LeafIds(it.ExternalId).ToHashSet(StringComparer.Ordinal);
                Transaction? Stored(TransactionType type) => ownedTransactions.FirstOrDefault(t => t.BrokerAccountId == owner.Id && t.Type == type
                    && !toDelete.Contains(t) && t.ExternalId is { } e && ImportedTransaction.LeafIds(e).Any(leaves.Contains));
                void Update(Transaction stored)
                {
                    if (!toUpdate.Contains(stored))
                    {
                        updatedBefore.Add(ImportBatchSnapshot.Copy(stored));
                        toUpdate.Add(stored);
                    }
                }

                // Wypłata za akcje zapisana przed jej obsługą jako dywidenda (XTB: wydzielenie rozliczone gotówką, „Spinoff”) - ponowny import zmienia
                // rodzaj i uzupełnia część kosztu partii, inaczej cała wypłata zostaje dywidendą (inny podatek, bez kosztu w PIT-38).
                if (it.Type == TransactionType.CashInLieu && Stored(TransactionType.Dividend) is { } dividend
                    && (dividend.InstrumentId is null || dividend.InstrumentId == (it.InstrumentKey is { } dk && instrumentMap.TryGetValue(dk, out var di) ? di.Id : null)))
                {
                    Update(dividend);
                    (dividend.Type, dividend.Quantity, dividend.Price, dividend.CostShare, dividend.SplitRatio, dividend.UpdatedAtUtc) =
                        (TransactionType.CashInLieu, it.Quantity, it.Price, it.CostShare, it.SplitRatio, clock.UtcNow);
                    dividend.LotKey ??= it.LotKey;
                    convertedToCashInLieu.Add($"{it.Date:yyyy-MM-dd} {it.InstrumentKey}".TrimEnd());
                }
                // Operacja zapisana przed obsługą wskazanych partii - ponowny import uzupełnia jej oznaczenie partii (XTB: numer pozycji).
                // Wynik CFD scalony z kosztami (zamknięcie pozycji) nie bierze numeru od pojedynczego kosztu z raportu sprzed zamknięcia:
                // z numerem, a bez oznaczenia zamknięcia, czekałby w podatkach jak koszt pozycji otwartej. Numer i zamknięcie dostaje
                // razem - z raportu z zamknięciem (operacja scalona, wyżej).
                else if (it.LotKey is { } lotKey && Stored(it.Type) is { LotKey: null } stored
                         && (it.Type is not (TransactionType.DerivativeGain or TransactionType.DerivativeLoss)
                             || ImportedTransaction.LeafIds(stored.ExternalId!).All(leaves.Contains)))
                {
                    Update(stored);
                    stored.LotKey = lotKey;
                    filledLotKeys++;
                }

                // Ta sama operacja zapisana dwa razy - pod obecnym identyfikatorem i pod dawnym: dawny zapis dublował papiery albo gotówkę.
                toDelete.AddRange(replacedLegacy);
                removedLegacyTwins += replacedLegacy.Count;
                skipped++;
                continue;
            }

            if (parsed.ExternalIdsScopedToAccount && request.SkipDuplicates && !string.IsNullOrWhiteSpace(it.ExternalId) && existingIds.Contains(it.ExternalId))
            {
                inOtherAccounts++;
            }

            // Wykup wpisany wcześniej ręcznie (np. przedterminowy z okna wykupu, zanim przyszedł plik z rejestru): ten sam rachunek, walor, dzień
            // i liczba - zapisany wykup zostaje (może wskazywać partię), dostaje identyfikator z pliku, a z pliku nie dochodzi drugi.
            if (it.Type == TransactionType.Redemption && request.SkipDuplicates && !string.IsNullOrWhiteSpace(it.ExternalId)
                && it.InstrumentKey is { } redeemedKey && instrumentMap.TryGetValue(redeemedKey, out var redeemed)
                && ownedTransactions.FirstOrDefault(t => t.BrokerAccountId == owner.Id && t.Type == TransactionType.Redemption && string.IsNullOrWhiteSpace(t.ExternalId)
                    && t.InstrumentId == redeemed.Id && t.Date.Date == it.Date.Date && t.Quantity == it.Quantity && !toDelete.Contains(t)
                    && !matchedManualRedemptions.Contains(t)) is { } manual)
            {
                matchedManualRedemptions.Add(manual);
                manual.ExternalId = it.ExternalId;
                aliased.Add(manual);
                if (manual.GrossAmount != it.GrossAmount || manual.Tax != it.Tax)
                {
                    manualRedemptionDifferences.Add($"{it.Date:yyyy-MM-dd} {redeemed.Symbol} (w pliku kwota {it.GrossAmount:0.##} i podatek {it.Tax:0.##}, "
                                                    + $"zapisane {manual.GrossAmount:0.##} i {manual.Tax:0.##})");
                }

                skipped++;
                continue;
            }

            // Ta sama operacja zapisana wcześniej z innego formatu tego brokera pod innym identyfikatorem (IBKR: raport CSV i plik Flex Query):
            // ten sam rodzaj, dzień, walor, waluta, liczba i kwota na tym koncie. Jedna zapisana operacja pokrywa jedną z pliku.
            if (parsed.MatchExistingByContent && request.SkipDuplicates && !it.IsOpeningBalance)
            {
                var contentInstrument = it.InstrumentKey is { } contentKey && instrumentMap.TryGetValue(contentKey, out var mapped) ? mapped : null;
                if (ownedTransactions.FirstOrDefault(t => t.BrokerAccountId == owner.Id && t.Type == it.Type && t.Date.Date == it.Date.Date
                        && t.Currency == it.Currency && t.GrossAmount == it.GrossAmount && t.Quantity == it.Quantity && t.InstrumentId == contentInstrument?.Id
                        && !toDelete.Contains(t) && !matchedByContent.Contains(t)
                        && (string.IsNullOrWhiteSpace(t.ExternalId) || !ImportedTransaction.LeafIds(t.ExternalId).Any(fileIds.Contains))) is { } twin)
                {
                    matchedByContent.Add(twin);
                    // Identyfikator z tego raportu dopisany do zapisanej operacji: kolejne raporty tego formatu (np. korekta dywidendy z Flex Query
                    // po imporcie raportu CSV) rozpoznają ją po identyfikatorze, a nie tylko po treści, która po korekcie już się nie zgadza.
                    // Sam dopisany identyfikator nie tworzy paczki importu (nic nie przybyło) i zostaje po jej wycofaniu - to tylko druga nazwa tej operacji.
                    if (it.ExternalId is { Length: > 0 } fileId
                        && (string.IsNullOrWhiteSpace(twin.ExternalId) || !ImportedTransaction.LeafIds(twin.ExternalId).Contains(fileId, StringComparer.Ordinal)))
                    {
                        twin.ExternalId = ImportedTransaction.CombineIds(twin.ExternalId, fileId);
                        aliased.Add(twin);
                    }

                    // Raport bez części danych (np. Flex Query bez podatku u źródła) nie zmienia zapisanej operacji - różnica idzie do ostrzeżeń.
                    if (twin.Tax != it.Tax || twin.Fee != it.Fee)
                    {
                        contentDifferences.Add($"{it.Date:yyyy-MM-dd} {it.Type.DisplayName()} {contentInstrument?.Symbol}".TrimEnd()
                                               + $" (w pliku podatek {it.Tax:0.##} i prowizja {it.Fee:0.##}, zapisane {twin.Tax:0.##} i {twin.Fee:0.##})");
                    }

                    skipped++;
                    continue;
                }
            }

            // Ta sama transakcja zapisana z osobnego importu innego pliku brokera pod innym identyfikatorem (BOSSA: historia transakcji
            // i rozliczenie z historii finansowej) - dokładniejsza wersja zastępuje zapisaną (po swoim zapisie), mniej dokładna jest duplikatem.
            var instrument = it.InstrumentKey is { } ik && instrumentMap.TryGetValue(ik, out var im) ? im : null;
            if (instrument is null && it.InstrumentFromLot)
            {
                // Walor z otwarcia tej pozycji zapisanego wcześniej (albo dodawanego tym importem) na tym rachunku - po oznaczeniu partii.
                var opening = it.LotKey is { } lotKey
                    ? ownedTransactions.Where(t => !toDelete.Contains(t)).Concat(toAdd)
                        .FirstOrDefault(t => t.BrokerAccountId == owner.Id && t.LotKey == lotKey && t.InstrumentId is not null
                                             && t.Type is TransactionType.Buy or TransactionType.Sell or TransactionType.DeliveryIn or TransactionType.DeliveryOut
                                             && !t.PositionEffect.IsClosing())
                    : null;
                if (opening?.InstrumentId is { } lotInstrumentId)
                {
                    if (!lotInstruments.TryGetValue(lotInstrumentId, out instrument))
                    {
                        lotInstruments[lotInstrumentId] = instrument = await instruments.GetByIdAsync(lotInstrumentId, ct);
                    }
                }

                if (instrument is null)
                {
                    missingLots.Add($"{it.Date:yyyy-MM-dd} {it.Note ?? it.Type.DisplayName()}");
                    continue;
                }

                // Cena z pliku jest w walucie waloru; przy rachunku w innej walucie kurs wiąże ją z kwotą operacji.
                var sameCurrency = Currencies.Normalize(instrument.Currency) == (cash?.Currency ?? Currencies.Normalize(it.Currency));
                it = it with
                {
                    PriceCurrency = instrument.Currency,
                    FxRate = sameCurrency || it.Price <= 0 || it.Quantity <= 0 ? 1m : Math.Round(it.GrossAmount / (it.Quantity * it.Price), 6),
                };
            }

            Transaction? sameDeal = null;
            if (it.Counterpart is { } cp && request.SkipDuplicates && it.Type is TransactionType.Buy or TransactionType.Sell)
            {
                var day = DateOnly.FromDateTime(it.Date).DayNumber;
                var currency = cash?.Currency ?? Currencies.Normalize(it.Currency);
                // Liczba i kwota w walucie rachunku, nie cena: zapisana cena jest w walucie waloru (akcje z USA, które BOSSA wycenia w złotych, mają ją
                // przeliczoną kursem NBP z dnia operacji), a kwotę obie postacie podają tak samo - z dokładnością do grosza zaokrąglenia.
                var candidates = ownedTransactions.Where(t => !toDelete.Contains(t) && !matchedCounterparts.Contains(t) && t.BrokerAccountId == owner.Id
                        && t.SecuritiesAccountId == sec?.Id && t.Type == it.Type && t.Quantity == it.Quantity
                        && Currencies.Normalize(t.Currency) == currency && Math.Abs(t.GrossAmount - it.GrossAmount) <= 0.01m
                        && t.ExternalId is { } e && ImportedTransaction.LeafIds(e).All(id => id.StartsWith(cp.IdPrefix, StringComparison.Ordinal))
                        && t.TradeDate.DayNumber - day >= cp.FromDays && t.TradeDate.DayNumber - day <= cp.ToDays)
                    .OrderBy(t => t.InstrumentId == instrument?.Id ? 0 : 1) // najpierw ten sam walor - nie decyduje kolejność w bazie
                    .ToList();
                foreach (var candidate in candidates)
                {
                    if (await SameSecurityAsync(candidate, instrument))
                    {
                        sameDeal = candidate;
                        break;
                    }
                }

                if (sameDeal is not null)
                {
                    matchedCounterparts.Add(sameDeal);
                    if (!cp.Replaces)
                    {
                        duplicateCounterparts++;
                        skipped++;
                        continue;
                    }
                }
            }

            // Operacje wcześniejszych importów zastępowane przez tę - usuwane dopiero razem z jej zapisem (niepoprawna niczego nie kasuje).
            List<Transaction> lots = it.Type == TransactionType.Buy && it.ExternalId is { } buyId
                ? ImportedTransaction.IdParts(buyId).Skip(1).Select(side => recreatedLots.GetValueOrDefault((owner.Id, side))).OfType<Transaction>().ToList()
                : [];
            Transaction? replacedSide = null;

            var counterCash = it.CounterCashKey is { } cck && cashMap.TryGetValue(cck, out var ccm) ? ccm : default;
            var counterSec = it.CounterSecuritiesKey is { } csk && secMap.TryGetValue(csk, out var csm) ? csm : default;
            var (price, priceCurrency, fxRate) = await PriceInInstrumentCurrencyAsync(it, instrument, cash?.Currency ?? Currencies.Normalize(it.Currency),
                crossRates, ct);
            var tx = new Transaction
            {
                OwnerUserId = request.OwnerUserId,
                BrokerAccountId = owner.Id,
                Type = it.Type,
                Date = it.Date,
                SettlementDate = it.SettlementDate,
                CashAccountId = cash?.Id,
                SecuritiesAccountId = sec?.Id,
                InstrumentId = instrument?.Id,
                Quantity = it.Quantity,
                Price = price,
                PriceCurrency = priceCurrency,
                FxRate = fxRate,
                GrossAmount = it.GrossAmount,
                Fee = it.Fee,
                Tax = it.Tax,
                Currency = cash?.Currency ?? Currencies.Normalize(it.Currency),
                CounterCashAccountId = counterCash.Cash?.Id,
                CounterSecuritiesAccountId = counterSec.Securities?.Id,
                CounterBrokerAccountId = (counterCash.Account ?? counterSec.Account) is { } ca && ca.Id != owner.Id ? ca.Id : null,
                CounterAmount = it.CounterAmount,
                CounterCurrency = counterCash.Cash?.Currency ?? it.CounterCurrency,
                SplitRatio = it.SplitRatio,
                CostShare = it.Type == TransactionType.CashInLieu ? it.CostShare : null,
                RelatedInstrumentId = it.RelatedInstrumentKey is { } rk && instrumentMap.TryGetValue(rk, out var related) ? related?.Id : null,
                Note = it.Note,
                ExternalId = it.ExternalId,
                LotKey = it.LotKey,
                PositionEffect = instrument?.Type == InstrumentType.Option
                                 || it.Type is TransactionType.DerivativeGain or TransactionType.DerivativeLoss && it.PositionEffect == PositionEffect.Close
                    ? it.PositionEffect
                    : PositionEffect.None,
                Source = parsed.Source,
                ImportBatchId = batch.Id,
                CreatedAtUtc = clock.UtcNow.AddTicks(order++),
            };

            if (ImportTransfers.ParseLeg(tx.ExternalId) is { } leg && (ImportTransfers.IsOutgoing(tx.Type) || ImportTransfers.IsIncoming(tx.Type)))
            {
                var counterpart = openLegs.FirstOrDefault(e => ImportTransfers.ParseLeg(e.ExternalId) is { } el && el.Key == leg.Key && el.Account != leg.Account
                    && (ImportTransfers.AreCounterparts(e.Type, tx.Type) || ImportTransfers.AreCounterparts(tx.Type, e.Type)));
                if (counterpart is not null)
                {
                    openLegs.Remove(counterpart);
                    joined++;
                    if (ImportTransfers.IsIncoming(tx.Type))
                    {
                        // Zapisane wcześniej wydanie / wypłata staje się przeniesieniem na rachunek z tego importu - partie z kosztem i datami.
                        var before = ImportBatchSnapshot.Copy(counterpart);
                        ImportTransfers.Join(counterpart, tx);
                        try
                        {
                            counterpart.Validate();
                            toUpdate.Add(counterpart);
                            joinedTransfers.Add(counterpart);
                            updatedBefore.Add(before);
                            known.UnionWith(ImportedTransaction.IdParts(counterpart.ExternalId!));
                        }
                        catch (DomainException ex)
                        {
                            warnings.Add($"{it.Date:yyyy-MM-dd} {counterpart.Type.DisplayName()} {instrument?.Symbol}: {ex.Message} - pominięto.");
                        }

                        continue;
                    }

                    // Zapisane wcześniej przyjęcie / wpłata znika - przeniesienie z tego importu trafia na jego rachunek.
                    ImportTransfers.Join(tx, counterpart);
                    joinedTransfers.Add(tx);
                    replacedSide = counterpart;
                }
                else if (tx.Type == TransactionType.DeliveryIn)
                {
                    unpairedIn++;
                }
                else if (tx.Type == TransactionType.DeliveryOut)
                {
                    unpairedOut++;
                }
            }

            if (tx.Type is TransactionType.SecurityTransfer && tx.CounterSecuritiesAccountId == tx.SecuritiesAccountId
                || tx.Type is TransactionType.CashTransfer && tx.CounterCashAccountId == tx.CashAccountId && !it.IsCancellation)
            {
                withinAccount++;
            }

            // Partia poza portfelem (np. obligacje dziecka) zostaje nią, gdy odtworzoną partię zastępuje zakup ze starszego eksportu, większa partia
            // albo operacja zapisana pod obecnym identyfikatorem (zastępująca dawny zapis z LegacyIds).
            if ((lots.FirstOrDefault(l => l.OutsidePortfolio)
                 ?? (smallerLot is { OutsidePortfolio: true } ? smallerLot : null)
                 ?? replacedLegacy.FirstOrDefault(l => l.OutsidePortfolio)) is { } outsideLot)
            {
                (tx.OutsidePortfolio, tx.HolderLabel) = (true, outsideLot.HolderLabel);
            }

            try
            {
                tx.Validate();
                toAdd.Add(tx);
                if (sameDeal is not null)
                {
                    toDelete.Add(sameDeal);
                    replacedCounterparts++;
                }

                foreach (var lot in lots)
                {
                    recreatedLots.Remove((lot.BrokerAccountId, lot.ExternalId!));
                    toDelete.Add(lot);
                    replacedLots++;
                }

                if (replacedSide is not null)
                {
                    toDelete.Add(replacedSide);
                }

                if (smallerLot is not null)
                {
                    recreatedLots.Remove((smallerLot.BrokerAccountId, smallerLot.ExternalId!));
                    toDelete.Add(smallerLot);
                    enlargedLots++;
                }

                foreach (var side in replacedSides)
                {
                    toDelete.Add(side);
                    openLegs.Remove(side);
                    replacedLegs++;
                }

                toDelete.AddRange(replacedOverlap);
                toDelete.AddRange(replacedLegacy);
                readDifferently += replacedLegacy.Count;
                removedFromImport.ForEach(t => toAdd.Remove(t));
                if (it.IsCancellation)
                {
                    cancelled += replacedOverlap.Count + removedFromImport.Count;
                }
                else
                {
                    replacedMerged += replacedOverlap.Count + removedFromImport.Count;
                }

                if (!string.IsNullOrWhiteSpace(it.ExternalId))
                {
                    known.UnionWith(ImportedTransaction.IdParts(it.ExternalId)); // ta sama operacja w kilku wczytanych raportach
                }
            }
            catch (DomainException ex)
            {
                warnings.Add($"{it.Date:yyyy-MM-dd} {it.Type.DisplayName()} {instrument?.Symbol}: {ex.Message} - pominięto.");
            }
        }

        // Przeniesienia połączone ze stroną z wcześniejszego importu: godzina z operacji obu rachunków z tego dnia (zapisanych i nowych).
        var dayOperations = ownedTransactions.Where(t => !toDelete.Contains(t)).Concat(toAdd).ToList();
        foreach (var transfer in joinedTransfers.Where(t => t.Type == TransactionType.SecurityTransfer && t.CounterSecuritiesAccountId != t.SecuritiesAccountId
                                                           && (toAdd.Contains(t) || toUpdate.Contains(t))))
        {
            var others = dayOperations.Where(t => t != transfer && t.InstrumentId == transfer.InstrumentId).ToList();
            var (time, ambiguous) = ImportTransfers.TransferTime(transfer.Date,
                others.Where(t => t.SecuritiesAccountId == transfer.SecuritiesAccountId).Select(t => t.Date),
                others.Where(t => t.SecuritiesAccountId == transfer.CounterSecuritiesAccountId).Select(t => t.Date));
            transfer.Date = time;
            if (ambiguous)
            {
                warnings.Add(ImportTransfers.AmbiguousTimeWarning(instrumentMap.Values.FirstOrDefault(i => i.Id == transfer.InstrumentId)?.Symbol, time));
            }
        }

        // Także przy ponownym imporcie bez nowych operacji - uzupełnia zamianę akcji brakującą na koncie.
        toAdd.AddRange(await corporateActions.KnownConversionsAsync(request.OwnerUserId, cashMap.Values.Select(v => v.Account.Id).Distinct().ToList(), toAdd,
            batch.Id, warnings, ct));

        if (inOtherAccounts > 0)
        {
            warnings.Add($"{inOtherAccounts} operacji ma identyfikatory występujące już w innym koncie - zaimportowano je, bo w tym formacie " +
                         "identyfikator jest unikalny tylko w obrębie konta. Jeśli to ponowny import tego samego pliku do nowego konta, wycofaj go.");
        }

        var recalculatedOpenings = RecalculateOpenings(ownedTransactions.Where(t => !toDelete.Contains(t)).ToList(), toAdd, toDelete, toUpdate, updatedBefore);
        if (recalculatedOpenings > 0)
        {
            warnings.Add($"Import starszej historii przeliczył {recalculatedOpenings} operacji stanu początkowego zapisanych wcześniej " +
                         "(stan z raportu minus historia sprzed jego daty) - pozycje i gotówka się nie dublują.");
        }

        if (filledLotKeys > 0)
        {
            warnings.Add($"Uzupełniono oznaczenia partii (numery pozycji, dni zakupu obligacji) w {filledLotKeys} operacjach zapisanych wcześniej - " +
                         "sprzedaż albo wykup wskazanej partii (zamiast najstarszej) rozlicza się teraz według nich.");
        }

        if (convertedToCashInLieu.Count > 0)
        {
            warnings.Add($"Zmieniono na wypłatę za akcje operacje zapisane wcześniej jako dywidenda ({string.Join(", ", convertedToCashInLieu)}) - to wydzielenie "
                         + "rozliczone gotówką: przychód z odpłatnego zbycia w PIT-38 z częścią kosztu nabycia akcji spółki, jak w PIT-8C.");
        }

        if (cancelled > 0)
        {
            warnings.Add($"Usunięto {cancelled} operacji zapisanych z wcześniejszego raportu, które broker anulował korektą - zostaje po nich ślad bez wpływu na saldo.");
        }

        if (replacedLegs > 0)
        {
            warnings.Add($"{replacedLegs} stron przeniesień zapisanych wcześniej z pojedynczego wyciągu zastąpiono przeniesieniem połączonym z obu wyciągów.");
        }

        if (replacedCounterparts > 0)
        {
            warnings.Add($"{replacedCounterparts} transakcji zapisanych wcześniej z innego pliku brokera (odtworzonych z rozliczeń) zastąpiono dokładniejszymi " +
                         "z tego pliku (dzień zlecenia, prowizja).");
        }

        if (duplicateCounterparts > 0)
        {
            warnings.Add($"Pominięto {duplicateCounterparts} transakcji odtworzonych z rozliczeń - są już zapisane z historii transakcji brokera.");
        }

        if (matchedByContent.Count > 0)
        {
            warnings.Add($"Pominięto {matchedByContent.Count} operacji zapisanych już wcześniej z innego raportu tego konta " +
                         "(ten sam dzień, rodzaj, walor i kwota).");
        }

        if (matchedManualRedemptions.Count > 0)
        {
            warnings.Add($"Pominięto {matchedManualRedemptions.Count} wykupów obligacji wpisanych wcześniej ręcznie (ten sam rachunek, seria, dzień i liczba) - "
                         + "zostają zapisane wykupy, z identyfikatorem z pliku."
                         + (manualRedemptionDifferences.Count == 0 ? string.Empty
                             : $" Inna kwota albo podatek w pliku - sprawdź zapisane: {string.Join("; ", manualRedemptionDifferences.Take(5))}"
                               + $"{(manualRedemptionDifferences.Count > 5 ? "…" : string.Empty)}."));
        }

        if (contentDifferences.Count > 0)
        {
            warnings.Add($"{contentDifferences.Count} z nich ma w tym pliku inny podatek albo prowizję niż zapisana operacja - zostały zapisane wartości: " +
                         $"{string.Join("; ", contentDifferences.Take(5))}{(contentDifferences.Count > 5 ? "…" : string.Empty)}.");
        }

        if (removedLegacyTwins > 0)
        {
            warnings.Add($"Usunięto {removedLegacyTwins} operacji zapisanych drugi raz pod dawnym identyfikatorem (starsza wersja programu czytała numer " +
                         "pozycji z pliku inaczej) - papiery i gotówka z tych operacji nie liczą się już podwójnie. Wycofanie tego importu je przywróci.");
        }

        if (missingLots.Count > 0)
        {
            warnings.Add($"Pominięto {missingLots.Count} zamknięć pozycji, których otwarcia nie ma w programie: {string.Join("; ", missingLots.Take(5))}" +
                         $"{(missingLots.Count > 5 ? "…" : string.Empty)}. Zaimportuj najpierw raport z okresu otwarcia pozycji, potem ten jeszcze raz.");
        }

        if (readDifferently > 0)
        {
            warnings.Add($"Nowsza wersja programu czyta {readDifferently} operacji z pliku inaczej niż przy poprzednim imporcie (np. ujemne odsetki jako opłata, " +
                "przecinek tysięcy, daty w zapisie amerykańskim) - zastąpiono nimi operacje zapisane wcześniej.");
        }

        if (replacedMerged > 0)
        {
            warnings.Add($"Nowszy raport uzupełnił {replacedMerged} operacji zapisanych wcześniej (korekty dywidend i podatku, swapy i zamknięcia CFD) - zastąpiono je pełniejszą wersją.");
        }

        if (enlargedLots > 0)
        {
            warnings.Add($"{enlargedLots} partii kupionych przed okresem raportu (odtworzonych z arkusza pozycji) zastąpiono pełniejszymi - z raportu o wcześniejszym początku okresu.");
        }

        if (replacedLots > 0)
        {
            warnings.Add($"Zakupy ze starszego raportu zastąpiły {replacedLots} partii odtworzonych wcześniej bez historii zakupu (arkusz pozycji, wykup obligacji) - bez zmiany liczby papierów.");
        }

        if (joined > 0)
        {
            warnings.Add($"Połączono {joined} przeniesień z operacjami z wcześniejszego importu - papiery przeszły z kosztem i datami nabycia (FIFO).");
        }

        if (withinAccount > 0)
        {
            warnings.Add($"{withinAccount} przeniesień w obrębie jednego konta (np. zmiana numeru konta u brokera) - papiery i gotówka zostają na miejscu, FIFO bez zmian.");
        }

        if (unpairedIn > 0)
        {
            warnings.Add($"{unpairedIn} pozycji przyjętych przeniesieniem z innego konta nie ma jeszcze drugiej strony - do czasu importu wyciągu konta źródłowego " +
                         "koszt nabycia to wartość z dnia przeniesienia. Po tym imporcie przeniesienie połączy się z historią (FIFO).");
        }

        if (unpairedOut > 0)
        {
            warnings.Add($"{unpairedOut} pozycji wydano przeniesieniem na inne konto - po imporcie wyciągu konta docelowego połączy się to w przeniesienie z partiami.");
        }

        var replaced = new ImportBatchSnapshot(toDelete, updatedBefore);
        if (toAdd.Count == 0 && replaced.Count == 0)
        {
            if (aliased.Count > 0)
            {
                await transactions.ApplyChangesAsync([], aliased, [], ct);
            }

            await CheckCashBalancesAsync(request.OwnerUserId, parsed, cashMap, warnings, ct);
            return new ImportCommitResult(null, 0, skipped, createdAccounts, createdInstruments, warnings) { Summary = summary };
        }

        toUpdate.AddRange(aliased.Where(t => !toUpdate.Contains(t)));

        // Paczka powstaje także wtedy, gdy import tylko połączył przeniesienia z operacjami zapisanymi wcześniej - jej wycofanie je rozłączy.
        batch.BrokerAccountId = toAdd.Count > 0 ? toAdd[0].BrokerAccountId
            : toUpdate.Count > 0 ? toUpdate[0].CounterBrokerAccountId ?? toUpdate[0].BrokerAccountId
            : toDelete[0].BrokerAccountId;
        batch.TransactionCount = toAdd.Count;
        batch.ReplacedTransactions = replaced.Write();
        await batches.AddAsync(batch, ct);
        try
        {
            await transactions.ApplyChangesAsync(toDelete.Select(t => t.Id).ToList(), toUpdate, toAdd, ct);
        }
        catch
        {
            // Operacje nie zostały zapisane (wszystko albo nic) - paczka bez nich byłaby w historii importów myląca.
            await batches.DeleteAsync(batch.Id, CancellationToken.None);
            throw;
        }

        events.RaisePortfolioChanged(request.OwnerUserId);
        if (toAdd.Count > 0)
        {
            events.RaiseMarketDataUpdated();
            signals.RequestQuoteRefresh();
        }

        await CheckCashBalancesAsync(request.OwnerUserId, parsed, cashMap, warnings, ct);
        return new ImportCommitResult(batch.Id, toAdd.Count, skipped, createdAccounts, createdInstruments, warnings) { Summary = summary };
    }

    /// <summary>
    /// Saldo rachunku po imporcie wobec salda z raportu brokera na koniec okresu (IB: „Ending Cash”). Różnica oznacza brak operacji - z wcześniejszych
    /// raportów, stanu początkowego albo pominiętych w imporcie (np. nieobsługiwanej kategorii) - i trafia do ostrzeżeń.
    /// </summary>
    private async Task CheckCashBalancesAsync(Guid ownerId, ImportParseResult parsed, Dictionary<string, (BrokerAccount Account, CashAccount Cash)> cashMap,
        List<string> warnings, CancellationToken ct)
    {
        var expected = parsed.CashBalances.Where(b => cashMap.ContainsKey(b.CashKey)).ToList();
        if (expected.Count == 0)
        {
            return;
        }

        // Przelewy z innych kont właściciela też zmieniają saldo - wszystkie jego operacje.
        var all = await transactions.GetByBrokerAccountsAsync((await accounts.GetByOwnerAsync(ownerId, ct)).Select(a => a.Id).ToList(), ct);
        foreach (var balance in expected)
        {
            var cash = cashMap[balance.CashKey].Cash;
            var computed = all.Where(t => t.TradeDate <= balance.Date)
                .Sum(t => (t.CashAccountId == cash.Id ? t.CashEffect : 0m) + (t.CounterCashAccountId == cash.Id ? t.CounterCashEffect : 0m));
            var difference = computed - balance.Amount;
            if (Math.Abs(difference) >= 0.01m)
            {
                var pl = System.Globalization.CultureInfo.GetCultureInfo("pl-PL");
                warnings.Add($"Saldo {cash.Currency} na {balance.Date:dd.MM.yyyy} w programie to {computed.ToString("N2", pl)}, a w raporcie brokera - " +
                             $"{balance.Amount.ToString("N2", pl)} (różnica {difference.ToString("+#,0.00;-#,0.00", pl)}). Brakuje operacji: z wcześniejszych raportów, " +
                             "stanu początkowego albo pominiętych w imporcie (patrz ostrzeżenia).");
            }
        }
    }

    /// <summary>
    /// Wycena starsza niż operacje konta jest odrzucana - przed zmianą funduszy i ich cen. Kolejne importy stanu rejestrów liczą zmiany
    /// od poprzedniej wyceny, więc pliki trzeba wczytywać od najstarszego.
    /// </summary>
    private async Task EnsureNewestValuationAsync(ImportParseResult parsed, Dictionary<string, (BrokerAccount Account, SecuritiesAccount Securities)> secMap,
        CancellationToken ct)
    {
        var date = parsed.HoldingsDate ?? throw new DomainException("Plik nie podaje dnia wyceny rejestrów.");
        foreach (var account in parsed.Holdings.Select(h => secMap[h.SecuritiesKey].Account).DistinctBy(a => a.Id))
        {
            if ((await transactions.GetByBrokerAccountsAsync([account.Id], ct)).Where(t => t.BrokerAccountId == account.Id || t.CounterBrokerAccountId == account.Id)
                .MaxBy(t => t.TradeDate) is { } latest && latest.TradeDate > date)
            {
                throw new DomainException($"Konto „{account.Name}” ma operacje z {latest.TradeDate:dd.MM.yyyy}, a plik - wycenę z {date:dd.MM.yyyy}. Wyceny trzeba wczytywać " +
                                          "od najstarszej: kolejny import liczy zmiany od poprzedniej. Aby dodać starszą, wycofaj nowsze importy i wczytaj pliki po kolei.");
            }
        }
    }

    /// <summary>
    /// Operacje ze stanu rejestrów (<see cref="ImportHoldings"/>): stan konta w aplikacji na dzień wyceny z księgi - tylko fundusze bez notowań z tej
    /// samej „giełdy” co plik (pozostałe walory konta zostają nietknięte).
    /// </summary>
    private async Task<List<ImportedTransaction>> HoldingTransactionsAsync(ImportCommitRequest request,
        Dictionary<string, (BrokerAccount Account, CashAccount Cash)> cashMap, Dictionary<string, (BrokerAccount Account, SecuritiesAccount Securities)> secMap,
        Dictionary<string, Instrument> instrumentMap, List<string> summary, CancellationToken ct)
    {
        var parsed = request.Parsed;
        var date = parsed.HoldingsDate ?? throw new DomainException("Plik nie podaje dnia wyceny rejestrów.");
        var owned = await accounts.GetByOwnerAsync(request.OwnerUserId, ct);
        var all = await transactions.GetByBrokerAccountsAsync(owned.Select(a => a.Id).ToList(), ct);
        var exchanges = parsed.Instruments.Where(i => i.WithoutQuotes && i.Exchange is not null).Select(i => i.Exchange!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fileFunds = parsed.Holdings.Select(h => instrumentMap[h.InstrumentKey].Id).ToHashSet();
        var used = all.Where(t => t.InstrumentId is not null).Select(t => t.InstrumentId!.Value).Concat(fileFunds).Distinct().ToList();
        var instrumentById = (await instruments.GetByIdsAsync(used, ct)).ToDictionary(i => i.Id);
        bool IsFund(Guid id) => fileFunds.Contains(id) || instrumentById.TryGetValue(id, out var i) && i.Exchange is { } e && exchanges.Contains(e);

        var groups = new List<ImportHoldings.Group>();
        var targets = new Dictionary<Guid, string>();
        foreach (var key in parsed.Holdings.Select(h => h.SecuritiesKey).Distinct())
        {
            var (_, securities) = secMap[key];
            var history = all.Where(t => t.SecuritiesAccountId == securities.Id && t.InstrumentId is { } i && IsFund(i)).ToList();
            var imported = parsed.Accounts.First(a => a.SecuritiesAccounts.Any(s => s.Key == key));
            var cashKey = imported.CashAccounts.Select(c => c.Key).FirstOrDefault(cashMap.ContainsKey)
                          ?? throw new DomainException($"Rachunek „{imported.Name}” z pliku nie ma rachunku pieniężnego.");
            var label = imported.SecuritiesAccounts.Count > 1 ? $"{imported.Name} · {imported.SecuritiesAccounts.First(s => s.Key == key).Name}" : imported.Name;
            groups.Add(new ImportHoldings.Group(key, cashKey, label, history.Count > 0, history.Count > 0 ? history.Max(t => t.TradeDate) : null));
            targets[securities.Id] = key;
        }

        // Stan na dzień wyceny: fundusze z pliku pod kluczami z pliku, pozostałe fundusze rachunku (umorzone do zera) pod kluczami „app:”.
        var engine = new FifoEngine(new AccountCatalog(owned), instrumentById, FxRateTable.Empty, ConversionMode.Valuation);
        var keyOf = parsed.Holdings.GroupBy(h => instrumentMap[h.InstrumentKey].Id).ToDictionary(g => g.Key, g => g.First().InstrumentKey);
        var current = new Dictionary<(string SecuritiesKey, string InstrumentKey), ImportHoldings.Position>();
        foreach (var lots in engine.Process(all.Where(t => t.TradeDate <= date)).OpenLots
                     .Where(l => targets.ContainsKey(l.SecuritiesAccountId) && IsFund(l.InstrumentId))
                     .GroupBy(l => (l.SecuritiesAccountId, l.InstrumentId)))
        {
            var (securitiesId, instrumentId) = lots.Key;
            if (!keyOf.TryGetValue(instrumentId, out var instrumentKey))
            {
                instrumentKey = $"app:{instrumentId}";
                instrumentMap[instrumentKey] = instrumentById[instrumentId];
            }

            current[(targets[securitiesId], instrumentKey)] = new ImportHoldings.Position(lots.Sum(l => l.Quantity), lots.Sum(l => l.RemainingCost),
                instrumentById[instrumentId].LastPrice);
        }

        return ImportHoldings.ToTransactions(parsed, groups, current, summary);
    }

    /// <summary>
    /// Rozpoznanie instrumentu w wyszukiwarce notowań: najpierw symbol notowań z pliku, potem ISIN, nazwa i symbol.
    /// Wybierany jest wynik z giełdy zgodnej z podpowiedzią importera (np. WSE, NASDAQ, LSE).
    /// </summary>
    private async Task<Instrument?> ResolveOnlineAsync(ImportedInstrument ii, Dictionary<string, Instrument?> cache, CancellationToken ct)
    {
        var cacheKey = ii.Isin ?? ii.QuoteSymbol ?? $"{ii.Symbol}|{ii.Exchange}|{ii.Name}";
        if (cache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        Instrument? result = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(ii.QuoteSymbol))
            {
                result = await TryCreateAsync(ii.QuoteSymbol, ct);
            }

            // Słaby wynik (np. notowanie funduszu na giełdzie regionalnej dla ISIN-u ETF-u) bierzemy tylko, gdy nie ma lepszego.
            InstrumentSearchItem? weak = null;
            foreach (var query in new[] { ii.Isin, ii.Name, ii.Symbol }.Where(q => !string.IsNullOrWhiteSpace(q)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (result is not null)
                {
                    break;
                }

                var hits = await instrumentService.SearchOnlineAsync(query!, ct);
                var best = PickBest(hits, ii);
                if (best is null)
                {
                    continue;
                }

                // Sam symbol bywa niejednoznaczny - wynik musi pasować do nazwy z pliku.
                if (query == ii.Symbol && query != ii.Isin && !NameMatches(best.Name, ii))
                {
                    continue;
                }

                if (IsWeak(best) && ii.Type is InstrumentType.Stock or InstrumentType.Etf)
                {
                    weak ??= best;
                    continue;
                }

                result = await FromHitAsync(best, ct);
            }

            if (result is null && weak is not null)
            {
                result = await FromHitAsync(weak, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Nie rozpoznano instrumentu {Symbol}", ii.Symbol);
        }

        cache[cacheKey] = result;
        return result;
    }

    /// <summary>
    /// Uzupełnia ISIN (i kraj emitenta) instrumentu, jeśli plik brokera go podaje. Instrumentu wspólnego (z katalogu sprzed importu
    /// zwykłego użytkownika) import nie zmienia - ISIN decyduje o dopasowaniu w importach i zdarzeniach korporacyjnych innych
    /// użytkowników, a kraj emitenta o ich PIT-38; zmienia je administrator.
    /// </summary>
    /// <returns><c>false</c>, gdy ISIN z pliku pominięto, bo instrument jest wspólny.</returns>
    private async Task<bool> AddIsinAsync(Instrument instrument, ImportedInstrument ii, bool shared, CancellationToken ct)
    {
        if (instrument.Isin is not null || Isin.FromFile(ii.Isin) is not { } isin)
        {
            return true;
        }

        if (shared)
        {
            return false;
        }

        // Kraj z prefiksu ISIN tylko w miejsce kraju z giełdy - nie wpisanego ręcznie i nie u kwitu z Londynu (prefiks to kraj depozytariusza).
        var derived = IsinService.IsDerivedCountry(instrument);
        instrument.Isin = isin;
        if (derived && !DepositaryReceipts.IsLikelyLondonReceipt(instrument))
        {
            instrument.Country = Domain.Common.Countries.Normalize(isin[..2]) ?? instrument.Country;
        }

        await instruments.UpdateAsync(instrument, ct);
        return true;
    }

    private async Task<Instrument?> TryCreateAsync(string quoteSymbol, CancellationToken ct)
    {
        try
        {
            return await instrumentService.GetOrCreateFromQuoteSymbolAsync(quoteSymbol, ct);
        }
        catch (DomainException)
        {
            return null;
        }
    }

    /// <summary>
    /// Cena w walucie instrumentu, kurs przelicza ją na walutę rachunku (jak przy ręcznym wpisie). Gdy broker podaje cenę
    /// w walucie rachunku (Trade Republic, BOSSA: akcje USA w PLN), cena jest przeliczana kursem średnim NBP z dnia transakcji -
    /// kwota w walucie rachunku (koszt, przychód) pozostaje dokładna.
    /// </summary>
    private async Task<(decimal Price, string? Currency, decimal FxRate)> PriceInInstrumentCurrencyAsync(ImportedTransaction it, Instrument? instrument,
        string cashCurrency, Dictionary<(string, string, DateOnly), decimal?> cache, CancellationToken ct)
    {
        var fxRate = it.FxRate <= 0 ? 1m : it.FxRate;
        if (instrument is null)
        {
            return (it.Price, it.PriceCurrency, fxRate);
        }

        var instrumentCurrency = Currencies.Normalize(instrument.Currency);
        var given = it.PriceCurrency is null ? null : Currencies.Normalize(it.PriceCurrency);
        if (given is null || given == instrumentCurrency || it.Price <= 0)
        {
            return (it.Price, instrumentCurrency, fxRate);
        }

        if (given == Currencies.Normalize(cashCurrency) && fxRate == 1m)
        {
            var key = (instrumentCurrency, given, DateOnly.FromDateTime(it.Date));
            if (!cache.TryGetValue(key, out var rate))
            {
                try
                {
                    rate = await fx.GetCrossRateAsync(key.Item1, key.Item2, key.Item3, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogDebug(ex, "Kurs {From}/{To}", key.Item1, key.Item2);
                    rate = null;
                }

                cache[key] = rate;
            }

            // Bez kursu cena zostaje w walucie rachunku - wartość i koszt i tak liczone są z kwoty.
            return rate is > 0 ? (Math.Round(it.Price / rate.Value, 6), instrumentCurrency, rate.Value) : (it.Price, given, 1m);
        }

        // Domysł importera (np. z sufiksu rynku) inny niż waluta z katalogu - kurs z pliku i tak wiąże cenę z kwotą, ufamy katalogowi.
        return (it.Price, instrumentCurrency, fxRate);
    }

    private async Task<Instrument?> FromHitAsync(InstrumentSearchItem hit, CancellationToken ct) =>
        hit.ExistingId is { } id ? await instruments.GetByIdAsync(id, ct) : await TryCreateAsync(hit.QuoteSymbol, ct);

    private static bool IsWeak(InstrumentSearchItem hit) => string.Equals(hit.Type, "MUTUALFUND", StringComparison.OrdinalIgnoreCase);

    /// <summary>Czy nazwa z wyszukiwarki ma wspólne słowo (min. 4 litery) z nazwą z pliku; brak nazwy w pliku = brak sprzeciwu.</summary>
    private static bool NameMatches(string? found, ImportedInstrument ii)
    {
        if (string.IsNullOrWhiteSpace(ii.Name) || ii.Name.Equals(ii.Symbol, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        static HashSet<string> Words(string text) => text.Split([' ', '.', ',', '-', '(', ')', '/', '&'], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 4 && w.All(char.IsLetter)).Select(w => w.ToUpperInvariant()).ToHashSet();

        return found is not null && Words(found).Overlaps(Words(ii.Name));
    }

    private static readonly Dictionary<string, string[]> ExchangeGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WSE"] = ["WSE"],
        ["US"] = ["NMS", "NYQ", "NGM", "NCM", "ASE", "PCX", "BTS", "NAS", "NYS"],
        ["LSE"] = ["LSE", "IOB"],
        ["GER"] = ["GER", "FRA", "ETR"],
        ["AMS"] = ["AMS"],
        ["PAR"] = ["PAR"],
        ["MIL"] = ["MIL"],
        ["MCE"] = ["MCE"],
        ["BRU"] = ["BRU"],
        ["LIS"] = ["LIS"],
        ["VIE"] = ["VIE"],
        ["EBS"] = ["EBS"],
        ["CPH"] = ["CPH"],
        ["STO"] = ["STO"],
        ["OSL"] = ["OSL"],
        ["HEL"] = ["HEL"],
        ["TOR"] = ["TOR"],
        ["PRA"] = ["PRA"],
    };

    /// <summary>
    /// Kilka notowań z tym samym ISIN-em (fundusz w Londynie w USD i na Xetrze w EUR): to z giełdy z pliku, potem w walucie z pliku,
    /// a bez wskazówek - najstarsze.
    /// </summary>
    private static Instrument? PickListing(IReadOnlyList<Instrument> listings, ImportedInstrument ii)
    {
        if (listings.Count <= 1)
        {
            return listings.Count == 0 ? null : listings[0];
        }

        var hint = (ii.Exchange ?? string.Empty).ToUpperInvariant();
        var group = ExchangeGroups.FirstOrDefault(g => g.Key == hint || g.Value.Contains(hint)).Value;
        var currency = Currencies.Normalize(ii.Currency);
        return listings.OrderByDescending(i => group is not null && i.Exchange is not null && group.Contains(i.Exchange, StringComparer.OrdinalIgnoreCase))
            .ThenByDescending(i => Currencies.Normalize(i.Currency) == currency)
            .First();
    }

    private static InstrumentSearchItem? PickBest(IReadOnlyList<InstrumentSearchItem> hits, ImportedInstrument ii)
    {
        var candidates = hits.Where(h => h.Type is null || h.Type.ToUpperInvariant() is "EQUITY" or "ETF" or "MUTUALFUND").ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        var hint = (ii.Exchange ?? string.Empty).ToUpperInvariant();
        var group = ExchangeGroups.FirstOrDefault(g => g.Key == hint || g.Value.Contains(hint)).Value;
        if (group is not null)
        {
            var onExchange = candidates.FirstOrDefault(h => h.ExchangeCode is not null && group.Contains(h.ExchangeCode, StringComparer.OrdinalIgnoreCase));
            return onExchange; // giełda znana - nie zgadujemy z innych rynków
        }

        // Giełda nieznana (np. ETF kupiony w PLN z przewalutowaniem u brokera): główne rynki przed regionalnymi.
        return candidates.OrderBy(h => ExchangeRank(h.ExchangeCode)).First();
    }

    /// <summary>Kolejność preferencji notowań, gdy importer nie zna giełdy - płynne rynki główne przed parkietami regionalnymi.</summary>
    private static readonly string[] PreferredExchanges = ["GER", "AMS", "LSE", "PAR", "MIL", "MCE", "EBS", "WSE", "NMS", "NYQ", "PCX", "BTS", "NGM", "ASE"];

    private static int ExchangeRank(string? code)
    {
        var index = Array.FindIndex(PreferredExchanges, e => e.Equals(code, StringComparison.OrdinalIgnoreCase));
        return index >= 0 ? index : PreferredExchanges.Length;
    }

    /// <summary>
    /// Operacja scalona z wierszy raportu, która częściowo pokrywa się z zapisanymi (np. raporty z przesuniętymi okresami): bez składowych
    /// już zapisanych - wynik i koszty z pozostałych. Null - nie zostaje nic do zapisania (CFD: zamknięcia są już w bazie razem z kosztami;
    /// dywidenda: korekta zmniejszająca przychód).
    /// </summary>
    private static ImportedTransaction? WithoutKnownParts(ImportedTransaction it, ISet<string> known)
    {
        var parts = it.Parts!;
        var remaining = parts.Where(p => !known.Contains(p.ExternalId)).ToList();
        if (remaining.Count == parts.Count)
        {
            return it;
        }

        if (it.Type is not (TransactionType.Dividend or TransactionType.DerivativeGain or TransactionType.DerivativeLoss))
        {
            return null; // np. kupno z historii transakcji i rozliczenia - częściowo zapisane składowe to ta sama operacja
        }

        var result = remaining.Where(p => !p.IsCost).Sum(p => p.Amount);
        var costs = remaining.Where(p => p.IsCost).Sum(p => p.Amount);
        var id = ImportedTransaction.CombineIds(remaining.Select(p => p.ExternalId));
        if (it.Type == TransactionType.Dividend)
        {
            // Brakujące wiersze dywidendy (z podatkiem) albo same korekty podatku u źródła - PIT-38 przypisze je do wypłaty.
            return result > 0 ? it with { ExternalId = id, GrossAmount = result, Tax = Math.Max(0, -costs), Parts = remaining, LegacyIds = null }
                : remaining.All(p => p.IsCost) && costs != 0
                    ? it with { ExternalId = id, Type = costs < 0 ? TransactionType.Tax : TransactionType.TaxRefund, GrossAmount = Math.Abs(costs), Tax = 0, Parts = remaining, LegacyIds = null }
                    : null;
        }

        if (remaining.All(p => p.IsCost) && parts.Any(p => !p.IsCost))
        {
            return null;
        }

        var fee = -costs;
        return it with
        {
            ExternalId = id,
            Type = result > 0 ? TransactionType.DerivativeGain : TransactionType.DerivativeLoss,
            GrossAmount = result == 0 ? fee : Math.Abs(result),
            Fee = result == 0 ? 0 : fee,
            Parts = remaining,
        };
    }

    /// <summary>Stan początkowy z raportu: pozycje i saldo z początku okresu IBKR albo uzgodnienie luki między raportami.</summary>
    private static bool IsStoredOpening(Transaction t) => t.ExternalId is { } id
        && (id.Contains(":open-pos:", StringComparison.Ordinal) || id.Contains(":open-cash:", StringComparison.Ordinal) || id.StartsWith("reconcile:", StringComparison.Ordinal));

    /// <summary>
    /// Stan początkowy zapisany wcześniej (operacja na dzień D) po imporcie starszej historii tego konta: nowa wartość = dotychczasowa
    /// minus zmiana z importowanych operacji sprzed D (ze splitami). Zero - operacja usuwana; inny znak - korekta w drugą stronę
    /// (historia pokazuje więcej, niż podał raport - uzgodnienie luki). Zmiany trafiają do paczki, więc wycofanie importu je cofa.
    /// </summary>
    private static int RecalculateOpenings(IReadOnlyList<Transaction> stored, IReadOnlyList<Transaction> added, List<Transaction> toDelete,
        List<Transaction> toUpdate, List<Transaction> updatedBefore)
    {
        var changed = 0;
        foreach (var opening in stored.Where(IsStoredOpening))
        {
            var earlier = added.Where(t => t.Date < opening.Date).OrderBy(t => t.Date).ThenBy(t => t.CreatedAtUtc).ToList();
            if (earlier.Count == 0)
            {
                continue;
            }

            decimal value, history = 0;
            var isPosition = opening.Type is TransactionType.DeliveryIn or TransactionType.DeliveryOut;
            if (isPosition && opening.SecuritiesAccountId is { } sec && opening.InstrumentId is { } instrument)
            {
                value = opening.QuantityEffect;
                foreach (var t in earlier.Where(t => t.InstrumentId == instrument))
                {
                    if (t.Type == TransactionType.Split && t.SecuritiesAccountId == sec && t.SplitRatio is { } ratio)
                    {
                        history *= ratio;
                    }
                    else if (t.SecuritiesAccountId == sec)
                    {
                        history += t.QuantityEffect;
                    }
                    else if (t.Type == TransactionType.SecurityTransfer && t.CounterSecuritiesAccountId == sec)
                    {
                        history += t.Quantity;
                    }
                }
            }
            else if (opening.Type is TransactionType.Deposit or TransactionType.Withdrawal && opening.CashAccountId is { } cash)
            {
                value = opening.CashEffect;
                history = earlier.Where(t => t.CashAccountId == cash).Sum(t => t.CashEffect)
                          + earlier.Where(t => t.CounterCashAccountId == cash).Sum(t => t.CounterCashEffect);
            }
            else
            {
                continue;
            }

            if (history == 0)
            {
                continue;
            }

            changed++;
            var remaining = value - history;
            if (Math.Abs(remaining) < (isPosition ? 0.0001m : 0.005m))
            {
                toDelete.Add(opening);
                continue;
            }

            updatedBefore.Add(ImportBatchSnapshot.Copy(opening));
            if (isPosition)
            {
                opening.Type = remaining > 0 ? TransactionType.DeliveryIn : TransactionType.DeliveryOut;
                opening.Quantity = Math.Abs(remaining);
                opening.GrossAmount = MoneyMath.Round2(opening.Quantity * opening.Price);
            }
            else
            {
                opening.Type = remaining > 0 ? TransactionType.Deposit : TransactionType.Withdrawal;
                opening.GrossAmount = MoneyMath.Round2(Math.Abs(remaining));
            }

            opening.Note = "Uzgodnienie stanu do raportu po imporcie wcześniejszej historii";
            toUpdate.Add(opening);
        }

        return changed;
    }

    public Task<IReadOnlyList<ImportBatch>> GetBatchesAsync(Guid userId, CancellationToken ct = default) => batches.GetByOwnerAsync(userId, ct);

    public sealed record ImportBatchSummary(ImportBatch Batch, IReadOnlyList<Guid> AccountIds);

    /// <summary>Historia paczek importu użytkownika ze wszystkimi kontami, na których paczka zapisała lub zmieniła operacje.</summary>
    public async Task<IReadOnlyList<ImportBatchSummary>> GetBatchHistoryAsync(Guid userId, CancellationToken ct = default)
    {
        var list = await batches.GetByOwnerAsync(userId, ct);
        if (list.Count == 0)
        {
            return [];
        }

        var ownAccounts = await accounts.GetByOwnerAsync(userId, ct);
        var accountOrder = ownAccounts.Select((a, i) => (a.Id, Index: i)).ToDictionary(x => x.Id, x => x.Index);
        var txs = ownAccounts.Count == 0
            ? []
            : await transactions.GetByBrokerAccountsAsync(ownAccounts.Select(a => a.Id).ToList(), ct);
        var byBatch = txs.Where(t => t.ImportBatchId is not null)
            .GroupBy(t => t.ImportBatchId!.Value)
            .ToDictionary(g => g.Key, g => g.Select(t => t.BrokerAccountId)
                .Concat(g.Where(t => t.CounterBrokerAccountId is not null).Select(t => t.CounterBrokerAccountId!.Value))
                .ToHashSet());

        var result = new List<ImportBatchSummary>(list.Count);
        foreach (var batch in list)
        {
            var ids = byBatch.TryGetValue(batch.Id, out var fromTx) ? new HashSet<Guid>(fromTx) : [];
            var snapshot = ImportBatchSnapshot.Read(batch);
            foreach (var t in snapshot.Deleted.Concat(snapshot.Updated))
            {
                ids.Add(t.BrokerAccountId);
                if (t.CounterBrokerAccountId is { } counter)
                {
                    ids.Add(counter);
                }
            }

            if (ids.Count == 0 && batch.BrokerAccountId != Guid.Empty)
            {
                ids.Add(batch.BrokerAccountId);
            }

            var ordered = ids.OrderBy(id => accountOrder.GetValueOrDefault(id, int.MaxValue)).ToList();
            result.Add(new ImportBatchSummary(batch, ordered));
        }

        return result;
    }

    public async Task<int> UndoAsync(Guid userId, Guid batchId, CancellationToken ct = default)
    {
        await access.EnsureCanModifyAsync(userId, ct);
        var batch = await batches.GetByIdAsync(batchId, ct);
        if (batch is null || batch.OwnerUserId != userId)
        {
            throw new AccessDeniedException();
        }

        // Późniejszy import, który usunął albo zmienił operacje z tej paczki, przechowuje ich stan: po wycofaniu tej paczki jego
        // wycofanie przywróciłoby operacje, których już nie ma, a przeniesienie połączone z jego stroną zniknęłoby razem z tą paczką.
        var ownBatches = await batches.GetByOwnerAsync(userId, ct);
        if (ownBatches.FirstOrDefault(b => b.Id != batchId && ImportBatchSnapshot.Read(b).Touches(batchId)) is { } later)
        {
            throw new DomainException($"Najpierw wycofaj późniejszy import „{later.FileName}” z {later.ImportedAtUtc.ToLocalTime():dd.MM.yyyy HH:mm} - " +
                                      "połączył się z operacjami z tego importu albo je zastąpił.");
        }

        if (await NewerValuationAsync(userId, batch, ownBatches, ct) is { } newer)
        {
            throw new DomainException($"Najpierw wycofaj nowsze wyceny rejestrów tego konta (ostatnia: „{newer.FileName}” z " +
                                      $"{newer.ImportedAtUtc.ToLocalTime():dd.MM.yyyy HH:mm}) - każda kolejna wycena liczy zmiany od poprzedniej.");
        }

        var removed = await transactions.DeleteByImportBatchAsync(batchId, ct);
        var replaced = ImportBatchSnapshot.Read(batch);
        if (replaced.Count > 0)
        {
            // Walory scalone po imporcie: kopie operacji wskazują jeszcze walor usunięty - wracają na docelowy.
            var aliases = await transactions.GetInstrumentAliasesAsync(ct);
            foreach (var restored in replaced.Deleted.Concat(replaced.Updated))
            {
                restored.InstrumentId = restored.InstrumentId is { } instrumentId && aliases.TryGetValue(instrumentId, out var target) ? target : restored.InstrumentId;
                restored.RelatedInstrumentId = restored.RelatedInstrumentId is { } relatedId && aliases.TryGetValue(relatedId, out var relatedTarget)
                    ? relatedTarget
                    : restored.RelatedInstrumentId;
            }

            // Operacje wcześniejszych importów wracają do stanu sprzed tego importu. Pomijane są operacje usunięte później
            // (ręcznie albo z kontem) i już przywrócone (ponowne wycofanie po przerwanym zapisie - paczka znika dopiero na końcu).
            var accountIds = (await accounts.GetByOwnerAsync(userId, ct)).Select(a => a.Id).ToHashSet();
            var current = (await transactions.GetByBrokerAccountsAsync(accountIds, ct)).Select(t => t.Id).ToHashSet();
            // Odwołania, których już nie ma (klucze obce zatrzymałyby zapis i wycofanie nie udałoby się nigdy): paczka wycofana wcześniej -
            // operacja bez paczki; walor usunięty od tamtej pory (bez scalenia) - operacja nie wraca.
            var restoredBatches = replaced.Deleted.Concat(replaced.Updated).Select(t => t.ImportBatchId).OfType<Guid>().Distinct().ToList();
            var liveBatches = ownBatches.Select(b => b.Id).Where(restoredBatches.Contains).ToHashSet();
            var referenced = replaced.Deleted.Concat(replaced.Updated).SelectMany(t => new[] { t.InstrumentId, t.RelatedInstrumentId }).OfType<Guid>().Distinct().ToList();
            var liveInstruments = referenced.Count == 0 ? [] : (await instruments.GetByIdsAsync(referenced, ct)).Select(i => i.Id).ToHashSet();
            foreach (var restored in replaced.Deleted.Concat(replaced.Updated).Where(t => t.ImportBatchId is { } id && !liveBatches.Contains(id)))
            {
                restored.ImportBatchId = null;
            }

            bool InstrumentsExist(Transaction t) =>
                (t.InstrumentId is not { } i || liveInstruments.Contains(i)) && (t.RelatedInstrumentId is not { } r || liveInstruments.Contains(r));
            await transactions.ApplyChangesAsync([],
                replaced.Updated.Where(t => current.Contains(t.Id) && InstrumentsExist(t)).ToList(),
                replaced.Deleted.Where(t => !current.Contains(t.Id) && accountIds.Contains(t.BrokerAccountId) && InstrumentsExist(t)
                                            && (t.CounterBrokerAccountId is not { } counter || accountIds.Contains(counter))).ToList(), ct);
        }

        await batches.DeleteAsync(batchId, ct);
        events.RaisePortfolioChanged(userId);
        return removed;
    }

    /// <summary>
    /// Nowszy import wyceny rejestrów (PPE) konta, którego wycenę zawiera paczka: jego operacje to zmiany od stanu z tej wyceny, więc po jej
    /// wycofaniu jednostki i wpłaty konta by się rozjechały. Null - paczka nie ma wyceny albo jest ostatnią.
    /// </summary>
    private async Task<ImportBatch?> NewerValuationAsync(Guid userId, ImportBatch batch, IReadOnlyList<ImportBatch> ownBatches, CancellationToken ct)
    {
        var owned = (await accounts.GetByOwnerAsync(userId, ct)).Select(a => a.Id).ToList();
        var valuations = (await transactions.GetByBrokerAccountsAsync(owned, ct)).Where(t => t.ImportBatchId is not null && ImportHoldings.IsValuation(t.ExternalId)).ToList();
        var own = valuations.Where(t => t.ImportBatchId == batch.Id).ToList();
        if (own.Count == 0)
        {
            return null;
        }

        var (accountIds, date) = (own.Select(t => t.BrokerAccountId).ToHashSet(), own.Max(t => t.TradeDate));
        var byId = ownBatches.ToDictionary(b => b.Id);
        return valuations
            .Where(t => t.ImportBatchId != batch.Id && accountIds.Contains(t.BrokerAccountId) && byId.ContainsKey(t.ImportBatchId!.Value)
                        && (t.TradeDate > date || t.TradeDate == date && byId[t.ImportBatchId.Value].ImportedAtUtc > batch.ImportedAtUtc))
            .Select(t => byId[t.ImportBatchId!.Value])
            .MaxBy(b => b.ImportedAtUtc);
    }

    private static IEnumerable<string> CurrencyTokens(string name)
    {
        var start = -1;
        for (var i = 0; i <= name.Length; i++)
        {
            var letter = i < name.Length && char.IsLetter(name[i]);
            if (letter && start < 0)
            {
                start = i;
            }
            else if (!letter && start >= 0)
            {
                if (i - start == 3)
                {
                    yield return name[start..i];
                }

                start = -1;
            }
        }
    }

    private static bool ContainsCurrencyToken(string name, string currency) =>
        CurrencyTokens(name).Any(t => t.Equals(currency, StringComparison.OrdinalIgnoreCase));

    private static bool MentionsOtherCurrency(string name, string? currency) =>
        currency is not null && CurrencyTokens(name).Any(t => Currencies.Common.Contains(t.ToUpperInvariant()) && !t.Equals(currency, StringComparison.OrdinalIgnoreCase));
}
