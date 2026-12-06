using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Domain.Accounts;

/// <summary>
/// Konto maklerskie. Składa się z rachunków papierów wartościowych (<see cref="SecuritiesAccounts"/>)
/// oraz rachunków pieniężnych (<see cref="CashAccounts"/>), np. osobno PLN/USD/EUR.
/// </summary>
public class BrokerAccount : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public BrokerKind Broker { get; set; }
    public AccountWrapper Wrapper { get; set; }
    public string BaseCurrency { get; set; } = Currencies.Pln;
    public string? AccountNumber { get; set; }
    public string? Description { get; set; }
    /// <summary>Kolor akcentu w UI, np. "#4f46e5".</summary>
    public string? Color { get; set; }
    public DateOnly? OpenedOn { get; set; }
    public bool IsArchived { get; set; }
    public int SortOrder { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Dane kontaktowe instytucji (do "czerwonej teczki").</summary>
    public string? InstitutionContact { get; set; }

    /// <summary>
    /// Osoby wskazane w instytucji na wypadek śmierci (np. przy IKE, IKZE, PPK, PPE) - imiona, nazwiska, udziały; do czerwonej teczki, przy rachunku.
    /// </summary>
    public string? Beneficiaries { get; set; }

    /// <summary>Instytucja z listy użytkownika (<see cref="Institution"/>), która prowadzi rachunek; null - jeszcze nie przypisana.</summary>
    public Guid? InstitutionId { get; set; }

    /// <summary>Nazwa instytucji - kopia nazwy z listy instytucji (przy rodzajach bez stałej nazwy także wpisana ręcznie), np. „Binance”.</summary>
    public string? InstitutionName { get; set; }

    /// <summary>Nazwa instytucji do wyświetlania: z listy instytucji, jeśli jest, inaczej z rodzaju.</summary>
    public string InstitutionDisplayName => InstitutionName is { Length: > 0 } own ? own : Broker.DisplayName();

    public List<CashAccount> CashAccounts { get; set; } = [];
    public List<SecuritiesAccount> SecuritiesAccounts { get; set; } = [];

    /// <summary>
    /// Czy broker jest płatnikiem: sam pobiera podatek Belki (19%) od odsetek od gotówki (i dywidend spółek polskich), więc te
    /// przychody nie trafiają do PIT-38. null - według instytucji (<see cref="BrokerKindExtensions.IsPolish"/>: polscy brokerzy i banki);
    /// wartość jawna np. dla Trade Republic, który pobiera podatek od odsetek polskim klientom.
    /// </summary>
    public bool? WithholdsTax { get; set; }

    /// <summary>
    /// Kraj siedziby brokera (ISO 3166 alfa-2) wpisany przez użytkownika; null - według rodzaju (<see cref="BrokerCountryCode"/>).
    /// Potrzebny do PIT/ZG: wynik instrumentów pochodnych (CFD) u zagranicznego brokera należy do kraju jego siedziby.
    /// </summary>
    public string? BrokerCountry { get; set; }

    /// <summary>Kraj brokera do rozliczeń: wpisany, a bez niego Polska dla polskich brokerów i banków; null - nieznany.</summary>
    public string? BrokerCountryCode => Countries.ToIso(BrokerCountry) ?? (Broker.IsPolish() ? "PL" : null);

    /// <summary>Nazwa, numer rachunku, opis, kontakt do instytucji i osoby uprawnione - kluczem portfela właściciela (<see cref="ISealedEntity"/>).</summary>
    public string? Sealed { get; set; }

    /// <summary>Czy zyski z rachunku są opodatkowane na bieżąco (PIT-38).</summary>
    public bool IsTaxable => Wrapper.IsTaxable();

    /// <summary>Broker pobiera podatek od odsetek jako płatnik - ustawienie konta albo domyślnie dla polskich instytucji.</summary>
    public bool IsTaxPayer => WithholdsTax ?? Broker.IsPolish();

    public CashAccount AddCashAccount(string currency, string? name = null)
    {
        currency = Currencies.Normalize(currency);
        if (CashAccounts.Any(c => c.Currency == currency && !c.IsArchived))
        {
            throw new DomainException($"Konto „{Name}” ma już rachunek pieniężny w walucie {currency}.");
        }

        var cash = new CashAccount { BrokerAccountId = Id, OwnerUserId = OwnerUserId, Currency = currency, Name = name ?? $"Środki {currency}" };
        CashAccounts.Add(cash);
        return cash;
    }

    public SecuritiesAccount AddSecuritiesAccount(string? name = null, Guid? defaultCashAccountId = null)
    {
        var sec = new SecuritiesAccount
        {
            BrokerAccountId = Id,
            OwnerUserId = OwnerUserId,
            Name = name ?? "Papiery wartościowe",
            DefaultCashAccountId = defaultCashAccountId ?? CashAccounts.FirstOrDefault(c => c.Currency == BaseCurrency)?.Id,
        };
        SecuritiesAccounts.Add(sec);
        return sec;
    }

    /// <summary>Tworzy nowe konto z domyślnym rachunkiem pieniężnym w walucie bazowej i rachunkiem papierów.</summary>
    public static BrokerAccount Create(Guid ownerUserId, string name, BrokerKind broker, AccountWrapper wrapper,
        string baseCurrency, IEnumerable<string>? additionalCurrencies = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new DomainException("Nazwa konta jest wymagana.");
        }

        var account = new BrokerAccount
        {
            OwnerUserId = ownerUserId,
            Name = name.Trim(),
            Broker = broker,
            Wrapper = wrapper,
            BaseCurrency = Currencies.Normalize(baseCurrency),
        };
        account.AddCashAccount(account.BaseCurrency);
        foreach (var currency in (additionalCurrencies ?? []).Select(Currencies.Normalize).Distinct())
        {
            if (currency != account.BaseCurrency)
            {
                account.AddCashAccount(currency);
            }
        }

        account.AddSecuritiesAccount();
        return account;
    }
}
