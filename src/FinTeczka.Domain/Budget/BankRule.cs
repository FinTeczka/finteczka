using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Domain.Budget;

/// <summary>Po czym reguła rozpoznaje operację.</summary>
public enum BankRuleMatch
{
    /// <summary>Numer rachunku kontrahenta (cały albo co najmniej 8 ostatnich cyfr).</summary>
    CounterpartyAccount = 0,
    /// <summary>Fragment opisu albo nazwy kontrahenta (bez względu na wielkość liter i polskie znaki).</summary>
    Text = 1,
}

/// <summary>Co reguła robi z operacją.</summary>
public enum BankRuleAction
{
    /// <summary>Zwykła operacja - wydatek albo wpływ według znaku kwoty (np. „to nie moje konto”, choć wygląda na przelew własny).</summary>
    Regular = 0,
    /// <summary>Przelew własny - np. rachunek w innym banku, którego wyciągów nie importujesz.</summary>
    Transfer = 1,
    /// <summary>Pominięta - nie liczy się do wydatków ani wpływów.</summary>
    Excluded = 2,
}

public static class BankRuleExtensions
{
    public static string DisplayName(this BankRuleAction action) => action switch
    {
        BankRuleAction.Transfer => "Przelew własny",
        BankRuleAction.Excluded => "Pominięta",
        _ => "Wydatek albo wpływ",
    };

    public static string DisplayName(this BankRuleMatch match) => match == BankRuleMatch.Text ? "Opis lub kontrahent zawiera" : "Rachunek kontrahenta";
}

/// <summary>
/// Zapamiętana decyzja użytkownika (z analizatora albo dodana ręcznie) - stosowana przy każdym rozpoznawaniu operacji, także z kolejnych
/// importów. Ma pierwszeństwo przed rozpoznawaniem automatycznym, ale nie przed rodzajem ustawionym ręcznie przy samej operacji.
/// </summary>
public class BankRule : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public BankRuleMatch Match { get; set; }
    public string Pattern { get; set; } = string.Empty;
    public BankRuleAction Action { get; set; }
    /// <summary>Opis dla użytkownika, np. „Konto w Revolut” albo „Rachunek żony”.</summary>
    public string? Label { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Wzorzec i etykieta - kluczem wydatków właściciela (<see cref="ISealedEntity"/>).</summary>
    public string? Sealed { get; set; }

    public bool Matches(BankTransaction transaction) => MatchesPattern(Match, Pattern, transaction);

    /// <summary>Rachunek kontrahenta (cały numer albo końcówka) albo fragment opisu lub nazwy kontrahenta (% - dowolny ciąg znaków).</summary>
    public static bool MatchesPattern(BankRuleMatch match, string pattern, BankTransaction transaction) => match switch
    {
        BankRuleMatch.CounterpartyAccount => BankTransactionClassifier.Digits(pattern) is { Length: >= 8 } own
                                              && BankTransactionClassifier.Digits(transaction.CounterpartyAccount) is { Length: >= 8 } other
                                              && BankTransactionClassifier.SameAccount(own, other),
        _ => BankTransactionClassifier.MatchesText($"{transaction.Description} {transaction.Counterparty}", pattern, wholeWord: false),
    };

    /// <summary>Rodzaj operacji według reguły.</summary>
    public BankTransactionKind KindFor(BankTransaction transaction) => Action switch
    {
        BankRuleAction.Transfer => BankTransactionKind.Transfer,
        BankRuleAction.Excluded => BankTransactionKind.Excluded,
        _ => transaction.Amount < 0 ? BankTransactionKind.Expense : BankTransactionKind.Income,
    };

    /// <summary>Kolejność stosowania: reguły rachunków przed regułami opisu, nowsza decyzja przed starszą.</summary>
    public static IReadOnlyList<BankRule> InOrder(IEnumerable<BankRule> rules) =>
        rules.OrderBy(r => r.Match == BankRuleMatch.CounterpartyAccount ? 0 : 1).ThenByDescending(r => r.CreatedAtUtc).ToList();
}

/// <summary>Zaimportowany plik (albo kilka plików naraz) - do historii importów i wycofania dowolnego z nich.</summary>
public class BankImportBatch : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public string FileName { get; set; } = string.Empty;
    /// <summary>Bank i format, np. „mBank - lista operacji” albo „MT940”.</summary>
    public string Format { get; set; } = string.Empty;
    public int Added { get; set; }
    public int Duplicates { get; set; }
    public DateTime ImportedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Nazwa pliku - kluczem wydatków właściciela (<see cref="ISealedEntity"/>).</summary>
    public string? Sealed { get; set; }
}
