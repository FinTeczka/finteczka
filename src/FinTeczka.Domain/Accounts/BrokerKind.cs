namespace FinTeczka.Domain.Accounts;

public enum BrokerKind
{
    Other = 0,
    Xtb = 1,
    InteractiveBrokers = 2,
    TradeRepublic = 3,
    MBank = 4,
    Bossa = 5,
    PkoBp = 6,
    Revolut = 7,
    Degiro = 8,
    Exante = 9,
    Bank = 10,
    TreasuryBonds = 11,
    /// <summary>Generali Investments TFI - fundusze (PPE) ze stanu rejestrów, bez historii operacji.</summary>
    Generali = 12,
    /// <summary>Giełda kryptowalut (Binance, Kraken, Zonda…) - nazwa w <see cref="BrokerAccount.InstitutionName"/>.</summary>
    CryptoExchange = 13,
    /// <summary>Biuro Maklerskie Pekao - ta sama instytucja co konto w Banku Pekao.</summary>
    Pekao = 14,
    Trading212 = 15,
    Schwab = 16,
    Freetrade = 17,
    Lightyear = 18,
    ScalableCapital = 19,
}

/// <summary>Rodzaj "opakowania" rachunku - decyduje o opodatkowaniu.</summary>
public enum AccountWrapper
{
    /// <summary>Zwykły rachunek - zyski podlegają PIT-38.</summary>
    Standard = 0,
    Ike = 1,
    Ikze = 2,
    Ppk = 3,
    /// <summary>Osobiste Konto Inwestycyjne (od 1.01.2027): zyski poza PIT, roczny podatek od średniej wartości aktywów ponad zwolnienie
    /// (ustawa o osobistych kontach inwestycyjnych, Dz.U. 2026 poz. 1098) - szacunek w Podatki → OKI (OkiTax, OkiService).</summary>
    Oki = 4,
    /// <summary>Pracowniczy Program Emerytalny - składki pracodawcy (i dodatkowe pracownika) w funduszach, wypłata bez podatku od zysków.</summary>
    Ppe = 5,
}

public static class BrokerKindExtensions
{
    public static string DisplayName(this BrokerKind kind) => kind switch
    {
        BrokerKind.Xtb => "XTB",
        BrokerKind.InteractiveBrokers => "Interactive Brokers",
        BrokerKind.TradeRepublic => "Trade Republic",
        BrokerKind.MBank => "mBank (eMakler)",
        BrokerKind.Bossa => "BOSSA (DM BOŚ)",
        BrokerKind.PkoBp => "PKO BP / DM PKO",
        BrokerKind.Revolut => "Revolut",
        BrokerKind.Degiro => "DEGIRO",
        BrokerKind.Exante => "Exante",
        BrokerKind.Bank => "Bank",
        BrokerKind.TreasuryBonds => "Obligacje skarbowe (PKO BP)",
        BrokerKind.Generali => "Generali Investments TFI",
        BrokerKind.CryptoExchange => "Giełda kryptowalut",
        BrokerKind.Pekao => "BM Pekao",
        BrokerKind.Trading212 => "Trading 212",
        BrokerKind.Schwab => "Charles Schwab",
        BrokerKind.Freetrade => "Freetrade",
        BrokerKind.Lightyear => "Lightyear",
        BrokerKind.ScalableCapital => "Scalable Capital",
        _ => "Inna instytucja",
    };

    /// <summary>Strona brokera - źródło jego ikony (favicony) przy nazwach kont; null, gdy nie ma jednej.</summary>
    public static string? Website(this BrokerKind kind) => kind switch
    {
        BrokerKind.Xtb => "xtb.com",
        BrokerKind.InteractiveBrokers => "interactivebrokers.com",
        BrokerKind.TradeRepublic => "traderepublic.com",
        BrokerKind.MBank => "mbank.pl",
        BrokerKind.Bossa => "bossa.pl",
        BrokerKind.PkoBp => "pkobp.pl",
        BrokerKind.Revolut => "revolut.com",
        BrokerKind.Degiro => "degiro.com",
        BrokerKind.Exante => "exante.eu",
        BrokerKind.Generali => "generali-investments.pl",
        BrokerKind.Pekao => "pekao.com.pl",
        BrokerKind.Trading212 => "trading212.com",
        BrokerKind.Schwab => "schwab.com",
        BrokerKind.Freetrade => "freetrade.io",
        BrokerKind.Lightyear => "lightyear.com",
        BrokerKind.ScalableCapital => "scalable.capital",
        _ => null,
    };

    /// <summary>Polski broker pobiera podatek od dywidend krajowych jako płatnik.</summary>
    /// <summary>Instytucja bez stałej nazwy - użytkownik wpisuje własną (<see cref="BrokerAccount.InstitutionName"/>).</summary>
    public static bool HasOwnName(this BrokerKind kind) => kind is BrokerKind.Other or BrokerKind.CryptoExchange;

    public static bool IsPolish(this BrokerKind kind) => kind is BrokerKind.Xtb or BrokerKind.MBank or BrokerKind.Bossa
        or BrokerKind.PkoBp or BrokerKind.Bank or BrokerKind.TreasuryBonds or BrokerKind.Generali or BrokerKind.Pekao;

    /// <summary>Czy zyski z rachunku tego rodzaju są opodatkowane na bieżąco (PIT-38, podatek od odsetek) - tylko rachunek zwykły.</summary>
    public static bool IsTaxable(this AccountWrapper wrapper) => wrapper == AccountWrapper.Standard;

    public static string DisplayName(this AccountWrapper wrapper) => wrapper switch
    {
        AccountWrapper.Ike => "IKE",
        AccountWrapper.Ikze => "IKZE",
        AccountWrapper.Ppk => "PPK",
        AccountWrapper.Oki => "OKI",
        AccountWrapper.Ppe => "PPE",
        _ => "Zwykły",
    };
}
