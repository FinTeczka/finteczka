using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Import;

public enum ImportRuleMatch
{
    Contains = 0,
    StartsWith = 1,
    Equals = 2,
    Regex = 3,
    /// <summary>Każdy opis (reguła „w pozostałych przypadkach”, zwykle z warunkiem znaku kwoty).</summary>
    Any = 4,
}

public enum ImportRuleSign
{
    Any = 0,
    Positive = 1,
    Negative = 2,
}

public enum ImportRuleAction
{
    /// <summary>Wpłata, gdy kwota dodatnia, wypłata - gdy ujemna.</summary>
    DepositOrWithdrawal = 0,
    Deposit = 1,
    Withdrawal = 2,
    Fee = 3,
    FeeRefund = 4,
    Tax = 5,
    TaxRefund = 6,
    Interest = 7,
    Skip = 8,
    /// <summary>Opłata, gdy kwota ujemna, zwrot opłaty - gdy dodatnia.</summary>
    FeeBySign = 9,
    /// <summary>Podatek, gdy kwota ujemna, zwrot podatku - gdy dodatnia.</summary>
    TaxBySign = 10,
    /// <summary>Odsetki, gdy kwota dodatnia, opłata - gdy ujemna (odsetki od debetu).</summary>
    InterestBySign = 11,
    /// <summary>Dywidenda ze spółki rozpoznanej w opisie; kwota ujemna - podatek / korekta dywidendy.</summary>
    Dividend = 12,
    /// <summary>Koszt zakupu za granicą (np. stamp duty) - doliczany do prowizji jedynego zakupu zagranicznego z tego dnia.</summary>
    PurchaseCost = 13,
    /// <summary>
    /// Wypłata gotówki za akcje spółki rozpoznanej w opisie (wydzielenie rozliczone pieniędzmi, ułamek akcji) - przychód ze zbycia papierów
    /// w PIT-38, jak w PIT-8C; kwota ujemna (korekta) - wypłata środków.
    /// </summary>
    CashInLieu = 14,
}

/// <summary>
/// Reguła rozpoznawania operacji gotówkowej z pliku: opis (np. tytuł przelewu w mBanku, typ operacji w XTB) spełnia warunek
/// → operacja danego rodzaju. Reguły sprawdzane są po kolei - wygrywa pierwsza pasująca. Każdy importer ma zestaw domyślny,
/// który użytkownik może zmieniać (edycja, usuwanie, kolejność) bez zmian w programie.
/// </summary>
public sealed class ImportRule
{
    public string Pattern { get; set; } = string.Empty;

    /// <summary>Wyrażenie regularne przekroczyło limit czasu przy dopasowaniu - reguła uznana za niepasującą (ostrzeżenie w podglądzie).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool TimedOut { get; private set; }
    public ImportRuleMatch Match { get; set; }
    public ImportRuleSign Sign { get; set; }
    public ImportRuleAction Action { get; set; }
    public bool Enabled { get; set; } = true;

    /// <summary>Warianty tekstu oddzielone „|” (np. „wpłata|przelew”) - dla warunków innych niż wyrażenie regularne.</summary>
    public IReadOnlyList<string> Alternatives => Pattern.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public bool Matches(string label, decimal signedAmount)
    {
        if (!Enabled || Sign == ImportRuleSign.Positive && signedAmount <= 0 || Sign == ImportRuleSign.Negative && signedAmount >= 0)
        {
            return false;
        }

        if (Match == ImportRuleMatch.Any)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(Pattern))
        {
            return false;
        }

        var text = label.Trim();
        return Match switch
        {
            ImportRuleMatch.Regex => SafeRegex(text, Pattern.Trim(), () => TimedOut = true),
            ImportRuleMatch.StartsWith => Alternatives.Any(p => text.StartsWith(p, StringComparison.CurrentCultureIgnoreCase)),
            ImportRuleMatch.Equals => Alternatives.Any(p => text.Equals(p, StringComparison.CurrentCultureIgnoreCase)),
            _ => Alternatives.Any(p => text.Contains(p, StringComparison.CurrentCultureIgnoreCase)),
        };
    }

    public string Describe()
    {
        var condition = Match switch
        {
            ImportRuleMatch.Any => "każdy opis",
            ImportRuleMatch.Regex => $"opis pasuje do wyrażenia „{Pattern.Trim()}”",
            _ => $"opis {ImportRules.MatchName(Match)} {string.Join(" lub ", Alternatives.Select(p => $"„{p}”"))}",
        };
        return Sign == ImportRuleSign.Any ? condition : $"{condition}, kwota {(Sign == ImportRuleSign.Positive ? "dodatnia" : "ujemna")}";
    }

    public ImportRule Clone() => new() { Pattern = Pattern, Match = Match, Sign = Sign, Action = Action, Enabled = Enabled };

    public bool SameAs(ImportRule other) =>
        Pattern.Trim() == other.Pattern.Trim() && Match == other.Match && Sign == other.Sign && Action == other.Action && Enabled == other.Enabled;

    private static bool SafeRegex(string text, string pattern, Action onTimeout)
    {
        try
        {
            return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        }
        catch (RegexMatchTimeoutException)
        {
            // Kosztowne wyrażenie (np. „(a+)+$”) nie może przerwać całego importu komunikatem o „błędnym pliku”.
            onTimeout();
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>Stała zasada importera (bez edycji) - opis „co na co się importuje” (warunek → wynik), np. kupno i sprzedaż.</summary>
public sealed record ImportRuleInfo(string Condition, string Result);

public static class ImportRules
{
    public static string MatchName(ImportRuleMatch match) => match switch
    {
        ImportRuleMatch.StartsWith => "zaczyna się od",
        ImportRuleMatch.Equals => "jest równy",
        ImportRuleMatch.Regex => "pasuje do wyrażenia",
        ImportRuleMatch.Any => "dowolny opis",
        _ => "zawiera",
    };

    public static string ActionName(ImportRuleAction action) => action switch
    {
        ImportRuleAction.Deposit => "Wpłata",
        ImportRuleAction.Withdrawal => "Wypłata",
        ImportRuleAction.Fee => "Opłata",
        ImportRuleAction.FeeRefund => "Zwrot opłaty",
        ImportRuleAction.Tax => "Podatek",
        ImportRuleAction.TaxRefund => "Zwrot podatku",
        ImportRuleAction.Interest => "Odsetki",
        ImportRuleAction.Skip => "Pomiń",
        ImportRuleAction.FeeBySign => "Opłata / zwrot opłaty (wg znaku kwoty)",
        ImportRuleAction.TaxBySign => "Podatek / zwrot podatku (wg znaku kwoty)",
        ImportRuleAction.InterestBySign => "Odsetki / opłata (wg znaku kwoty)",
        ImportRuleAction.Dividend => "Dywidenda (spółka z opisu; ujemna - podatek)",
        ImportRuleAction.PurchaseCost => "Koszt zakupu zagranicznego (do prowizji)",
        ImportRuleAction.CashInLieu => "Wypłata za akcje - wydzielenie, ułamki (spółka z opisu; przychód jak w PIT-8C)",
        _ => "Wpłata / wypłata (wg znaku kwoty)",
    };

    /// <summary>Operacje, o których rodzaju decydują reguły (gotówkowe z opisem).</summary>
    public static bool IsRuleTarget(ImportedTransaction t) => t.RuleDriven && t.SourceLabel is not null;

    /// <summary>Kwota ze znakiem (wpływ na saldo) - do warunku „kwota dodatnia / ujemna”.</summary>
    public static decimal SignedAmount(ImportedTransaction t) => t.Type is TransactionType.Withdrawal or TransactionType.Fee or TransactionType.Tax
        ? -t.GrossAmount
        : t.GrossAmount;

    /// <summary>
    /// Ustala rodzaj operacji z pliku według listy reguł (pierwsza pasująca). Operacje bez pasującej reguły zostają nierozpoznane
    /// (bez zapisu), pominięte trafiają do <see cref="ImportParseResult.Skipped"/> - podgląd pokazuje jedne i drugie.
    /// </summary>
    public static void Apply(ImportParseResult result, IReadOnlyList<ImportRule> rules)
    {
        var instruments = result.Instruments.Select(i => i.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = result.Transactions.Count - 1; i >= 0; i--)
        {
            var t = result.Transactions[i];
            if (!IsRuleTarget(t))
            {
                continue;
            }

            var signed = SignedAmount(t);
            var index = IndexOf(rules, t.SourceLabel!, signed);
            if (index < 0)
            {
                result.Transactions[i] = t with { IsUnclassified = true, RuleApplied = null, InstrumentKey = null };
                continue;
            }

            var rule = rules[index];
            var applied = $"Reguła {index + 1}: {rule.Describe()} → {ActionName(rule.Action)}";
            if (rule.Action == ImportRuleAction.Skip)
            {
                result.Transactions.RemoveAt(i);
                result.Skipped.Add(t with { IsUnclassified = false, RuleApplied = applied });
                continue;
            }

            if (rule.Action is ImportRuleAction.Dividend or ImportRuleAction.CashInLieu && t.RuleInstrument is null)
            {
                result.Transactions[i] = t with { IsUnclassified = true, RuleApplied = $"{applied} - brak spółki w opisie", InstrumentKey = null };
                continue;
            }

            var type = rule.Action switch
            {
                ImportRuleAction.Deposit => TransactionType.Deposit,
                ImportRuleAction.Withdrawal => TransactionType.Withdrawal,
                ImportRuleAction.Fee => TransactionType.Fee,
                ImportRuleAction.FeeRefund => TransactionType.FeeRefund,
                ImportRuleAction.Tax => TransactionType.Tax,
                ImportRuleAction.TaxRefund => TransactionType.TaxRefund,
                ImportRuleAction.Interest => TransactionType.Interest,
                ImportRuleAction.FeeBySign or ImportRuleAction.PurchaseCost => signed < 0 ? TransactionType.Fee : TransactionType.FeeRefund,
                ImportRuleAction.TaxBySign => signed < 0 ? TransactionType.Tax : TransactionType.TaxRefund,
                ImportRuleAction.InterestBySign => signed > 0 ? TransactionType.Interest : TransactionType.Fee,
                ImportRuleAction.Dividend => signed > 0 ? TransactionType.Dividend : TransactionType.Tax,
                ImportRuleAction.CashInLieu => signed > 0 ? TransactionType.CashInLieu : TransactionType.Withdrawal,
                _ => signed >= 0 ? TransactionType.Deposit : TransactionType.Withdrawal,
            };
            // Operacja ze spółką z opisu: dywidenda (i jej podatek) albo wypłata za akcje.
            var dividend = rule.Action == ImportRuleAction.Dividend || type == TransactionType.CashInLieu;
            if (dividend && instruments.Add(t.RuleInstrument!.Key))
            {
                result.Instruments.Add(t.RuleInstrument);
            }

            // Dywidenda wypłacona po potrąceniu podatku u źródła: brutto z opisu, różnica jako podatek.
            var gross = type == TransactionType.Dividend && t.RuleDividendGross is { } g && g > t.GrossAmount ? g : t.GrossAmount;
            result.Transactions[i] = t with
            {
                Type = type,
                IsUnclassified = false,
                RuleApplied = applied,
                InstrumentKey = dividend ? t.RuleInstrument!.Key : null,
                GrossAmount = gross,
                // Kwota operacji podatkowej to sam podatek - pole podatku (np. potrącenie od odsetek) dotyczy innych rodzajów.
                Tax = type is TransactionType.Tax or TransactionType.TaxRefund ? 0 : t.Tax + (gross - t.GrossAmount),
                Note = dividend && type == TransactionType.Tax ? $"Podatek / korekta dywidendy: {t.SourceLabel}" : t.Note,
                AttachToForeignBuy = rule.Action == ImportRuleAction.PurchaseCost && type == TransactionType.Fee,
            };
        }

        AttachPurchaseCosts(result);
        foreach (var rule in rules.Where(r => r.TimedOut))
        {
            result.Warnings.Add($"Reguła „{rule.Pattern}” (wyrażenie regularne) działała zbyt długo i została pominięta - uprość wyrażenie.");
        }
    }

    private static int IndexOf(IReadOnlyList<ImportRule> rules, string label, decimal signed)
    {
        for (var n = 0; n < rules.Count; n++)
        {
            if (rules[n].Matches(label, signed))
            {
                return n;
            }
        }

        return -1;
    }

    /// <summary>
    /// Podatek od zakupu za granicą (np. brytyjski stamp duty) to koszt nabycia akcji: doliczany do prowizji jedynego zakupu
    /// z tego dnia (albo z dnia podanego przez brokera w opisie kosztu) na tym rachunku - tej spółki, jeśli opis ją wskazuje, inaczej
    /// zagranicznego; bez takiego zakupu zostaje opłatą.
    /// </summary>
    private static void AttachPurchaseCosts(ImportParseResult result)
    {
        foreach (var cost in result.Transactions.Where(t => t.AttachToForeignBuy).ToList())
        {
            var day = cost.CostDate ?? DateOnly.FromDateTime(cost.Date);
            var sameDay = result.Transactions.Where(t => t.Type == TransactionType.Buy && DateOnly.FromDateTime(t.Date) == day && t.CashKey == cost.CashKey).ToList();
            var buys = cost.RuleInstrument is { } company
                ? sameDay.Where(t => t.InstrumentKey == company.Key).ToList()
                : sameDay.Where(t => t.PriceCurrency is { } c && c != cost.Currency).ToList();
            // Koszt z nazwą spółki, której zakupów było tego dnia kilka (broker pobrał podatek od zakupu jedną kwotą), dzieli się
            // między nie według wartości; bez nazwy spółki koszt trafia do zakupu tylko wtedy, gdy zakup za granicą był jeden.
            var value = buys.Sum(b => b.GrossAmount);
            if (buys.Count == 0 || (buys.Count > 1 && (cost.RuleInstrument is null || value <= 0)))
            {
                continue;
            }

            var left = cost.GrossAmount;
            for (var i = 0; i < buys.Count; i++)
            {
                var buy = buys[i];
                var part = i == buys.Count - 1 ? left : MoneyMath.Round2(cost.GrossAmount * buy.GrossAmount / value);
                left -= part;
                result.Transactions[result.Transactions.IndexOf(buy)] = buy with
                {
                    Fee = buy.Fee + part,
                    Note = $"Prowizja z podatkiem od zakupu za granicą ({part.ToString("0.00", CultureInfo.InvariantCulture)} {cost.Currency})",
                    RuleApplied = cost.RuleApplied,
                };
            }

            result.Transactions.Remove(cost);
        }
    }
}

/// <summary>Reguły importu w użyciu: własny zestaw użytkownika albo domyślny importera.</summary>
public sealed record ImportRuleSet(IReadOnlyList<ImportRule> Rules, bool IsCustom);

/// <summary>
/// Reguły importu użytkownika - osobno dla każdego formatu (importera), zapisywane w ustawieniach użytkownika (<see cref="SettingKeys.ImportRules"/>,
/// zaszyfrowane kluczem portfela). Bez zapisanego zestawu działają reguły domyślne importera; zapis zastępuje je w całości (można je zmieniać,
/// usuwać i przestawiać).
/// </summary>
public sealed class ImportRulesService(ISettingsRepository settings, IUserRepository users)
{
    private const int Version = 2;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private sealed record Stored(int Version, List<ImportRule> Rules);

    public async Task<ImportRuleSet> GetAsync(Guid userId, ITransactionImporter importer, CancellationToken ct = default)
    {
        var raw = await settings.GetForUserAsync(userId, SettingKeys.ImportRules(importer.RulesKey), ct);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new ImportRuleSet(importer.DefaultRules, false);
        }

        try
        {
            // Pierwsza wersja zapisywała same dodatkowe reguły użytkownika (działały przed wbudowanymi).
            if (raw.TrimStart().StartsWith('['))
            {
                var extra = JsonSerializer.Deserialize<List<ImportRule>>(raw, Json) ?? [];
                return new ImportRuleSet([.. extra, .. importer.DefaultRules], extra.Count > 0);
            }

            var stored = JsonSerializer.Deserialize<Stored>(raw, Json);
            return stored is null ? new ImportRuleSet(importer.DefaultRules, false) : new ImportRuleSet(Upgrade(stored.Rules, importer.DefaultRules), true);
        }
        catch (JsonException)
        {
            return new ImportRuleSet(importer.DefaultRules, false);
        }
    }

    /// <summary>
    /// Zapisana kopia reguł domyślnych sprzed zmiany rodzaju operacji: reguła nietknięta przez użytkownika (ten sam warunek co domyślna),
    /// która dawała dywidendę, a domyślna daje dziś wypłatę za akcje (wydzielenie rozliczone gotówką - przychód jak w PIT-8C), przechodzi
    /// na nowy rodzaj. Reguły zmienione przez użytkownika zostają.
    /// </summary>
    private static List<ImportRule> Upgrade(List<ImportRule> stored, IReadOnlyList<ImportRule> defaults)
    {
        foreach (var rule in stored.Where(r => r.Action == ImportRuleAction.Dividend))
        {
            if (defaults.Any(d => d.Action == ImportRuleAction.CashInLieu && d.Pattern.Trim() == rule.Pattern.Trim() && d.Match == rule.Match && d.Sign == rule.Sign))
            {
                rule.Action = ImportRuleAction.CashInLieu;
            }
        }

        return stored;
    }

    public async Task SaveAsync(Guid userId, string importerKey, IReadOnlyList<ImportRule> rules, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        foreach (var rule in rules)
        {
            if (rule.Match != ImportRuleMatch.Any && string.IsNullOrWhiteSpace(rule.Pattern))
            {
                throw new DomainException("Każda reguła musi mieć tekst warunku (albo warunek „dowolny opis”).");
            }

            if (rule.Match == ImportRuleMatch.Regex)
            {
                try
                {
                    _ = new Regex(rule.Pattern);
                }
                catch (ArgumentException)
                {
                    throw new DomainException($"Niepoprawne wyrażenie regularne: „{rule.Pattern}”.");
                }
            }
        }

        await settings.SetForUserAsync(userId, SettingKeys.ImportRules(importerKey), JsonSerializer.Serialize(new Stored(Version, rules.ToList()), Json), ct);
    }

    /// <summary>Usuwa własny zestaw - wracają reguły domyślne importera.</summary>
    public async Task ResetAsync(Guid userId, string importerKey, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await settings.SetForUserAsync(userId, SettingKeys.ImportRules(importerKey), string.Empty, ct);
    }
}
