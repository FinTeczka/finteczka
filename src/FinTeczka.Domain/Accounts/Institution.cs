using System.Globalization;
using System.Text;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Domain.Accounts;

/// <summary>Rodzaj instytucji finansowej.</summary>
public enum InstitutionKind
{
    Bank = 0,
    Broker = 1,
    CryptoExchange = 2,
    /// <summary>Towarzystwo funduszy inwestycyjnych.</summary>
    Fund = 3,
    Insurer = 4,
    Other = 9,
}

/// <summary>
/// Instytucja z listy użytkownika (B6 w Opis.txt): bank, dom maklerski, giełda kryptowalut, TFI. Wspólny rodzic jego kont bankowych,
/// rachunków inwestycyjnych i kredytów - kontakt i informacje dla bliskich wpisuje się raz. Rodzaj konta i format importu (<see cref="BrokerKind"/>,
/// <see cref="BankKind"/>) zostają przy koncie: instytucja mówi, kto prowadzi konto, a rodzaj - jak czytać jego pliki.
/// Nazwa, kontakt, strona i informacje dla bliskich są zaszyfrowane kluczem portfela właściciela (<see cref="ISealedEntity"/>).
/// </summary>
public sealed class Institution : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public InstitutionKind Kind { get; set; }
    /// <summary>Infolinia, opiekun, oddział - trafia do czerwonej teczki.</summary>
    public string? Contact { get; set; }
    /// <summary>Strona www - z niej pobiera się ikona instytucji (jak przy instrumentach).</summary>
    public string? Website { get; set; }
    /// <summary>Informacje dla bliskich (dyspozycja na wypadek śmierci, gdzie są dokumenty).</summary>
    public string? Note { get; set; }
    public string? Sealed { get; set; }
}

public static class InstitutionNames
{
    public static string DisplayName(this InstitutionKind kind) => kind switch
    {
        InstitutionKind.Bank => "bank",
        InstitutionKind.Broker => "dom maklerski",
        InstitutionKind.CryptoExchange => "giełda kryptowalut",
        InstitutionKind.Fund => "TFI",
        InstitutionKind.Insurer => "ubezpieczyciel",
        _ => "inna instytucja",
    };

    /// <summary>
    /// Klucz porównania nazw: bez wielkości liter, znaków diakrytycznych, kropek, dopisków w nawiasach i form prawnych - „mBank (eMakler)”,
    /// „mBank S.A.” i „MBANK” to ta sama instytucja.
    /// </summary>
    public static string Key(string name)
    {
        var text = name.Trim();
        var bracket = text.IndexOf('(', StringComparison.Ordinal);
        if (bracket > 0)
        {
            text = text[..bracket];
        }

        var plain = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark && c != '.')
            {
                plain.Append(c == 'ł' || c == 'Ł' ? 'l' : char.ToLowerInvariant(c));
            }
        }

        var words = plain.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w is not ("sa" or "s" or "spolka" or "akcyjna"))
            .ToArray();
        return string.Join(' ', words);
    }

    /// <summary>Instytucja rachunku inwestycyjnego z jego rodzaju; null - rodzaj bez stałej instytucji (bank, inna, giełda kryptowalut).</summary>
    public static (string Name, InstitutionKind Kind)? Of(BrokerKind kind) => kind switch
    {
        BrokerKind.Xtb => ("XTB", InstitutionKind.Broker),
        BrokerKind.InteractiveBrokers => ("Interactive Brokers", InstitutionKind.Broker),
        BrokerKind.TradeRepublic => ("Trade Republic", InstitutionKind.Broker),
        BrokerKind.MBank => (BankKind.MBank.DisplayName(), InstitutionKind.Bank),
        BrokerKind.Bossa => ("BOSSA (DM BOŚ)", InstitutionKind.Broker),
        // Rejestr obligacji skarbowych prowadzi PKO BP - ten sam bank co konto i dom maklerski PKO.
        BrokerKind.PkoBp or BrokerKind.TreasuryBonds => ("PKO BP", InstitutionKind.Bank),
        BrokerKind.Revolut => ("Revolut", InstitutionKind.Bank),
        BrokerKind.Degiro => ("DEGIRO", InstitutionKind.Broker),
        BrokerKind.Exante => ("Exante", InstitutionKind.Broker),
        BrokerKind.Pekao => (BankKind.Pekao.DisplayName(), InstitutionKind.Bank),
        BrokerKind.Trading212 => ("Trading 212", InstitutionKind.Broker),
        BrokerKind.Schwab => ("Charles Schwab", InstitutionKind.Broker),
        BrokerKind.Freetrade => ("Freetrade", InstitutionKind.Broker),
        BrokerKind.Lightyear => ("Lightyear", InstitutionKind.Broker),
        BrokerKind.ScalableCapital => ("Scalable Capital", InstitutionKind.Broker),
        BrokerKind.Generali => ("Generali Investments TFI", InstitutionKind.Fund),
        _ => null,
    };

    /// <summary>Instytucja konta bankowego z banku z listy; null - inny bank (nazwa wpisana) albo gotówka.</summary>
    public static (string Name, InstitutionKind Kind)? Of(BankKind kind) => kind is BankKind.Other or BankKind.Cash ? null : (kind.DisplayName(), InstitutionKind.Bank);

    /// <summary>Domena z adresu albo nazwy strony (bez „https://”, „www.” i ścieżki); null - to nie jest nazwa domeny.</summary>
    public static string? HostOf(string address)
    {
        var host = address.Trim();
        host = host.Contains("://", StringComparison.Ordinal) ? host[(host.IndexOf("://", StringComparison.Ordinal) + 3)..] : host;
        host = host.Split('/', '?', '#')[0].ToLowerInvariant();
        host = host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
        return IsDomain(host) ? host : null;
    }

    /// <summary>
    /// Domena strony instytucji - do jej ikony: ze strony wpisanej przy instytucji, a bez niej - strona banku albo brokera o tej nazwie
    /// ze znanych (mBank → mbank.pl, XTB → xtb.com); null - nieznana.
    /// </summary>
    public static string? Domain(Institution institution)
    {
        if (institution.Website is { Length: > 0 } site && HostOf(site) is { } host)
        {
            return host;
        }

        var key = Key(institution.Name);
        return Enum.GetValues<BrokerKind>().Where(b => Of(b) is { } known && Key(known.Name) == key).Select(b => b.Website()).FirstOrDefault(w => w is not null)
               ?? Enum.GetValues<BankKind>().Where(b => Of(b) is { } known && Key(known.Name) == key).Select(b => b.Website()).FirstOrDefault(w => w is not null);
    }

    /// <summary>Nazwa domeny (litery, cyfry, myślniki, kropki; z kropką, do 100 znaków) - nic innego nie idzie do serwisu ikon.</summary>
    public static bool IsDomain(string host) =>
        host.Length is > 3 and <= 100 && host.Contains('.', StringComparison.Ordinal) && !host.StartsWith('.') && !host.EndsWith('.')
        && host.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '.');

    /// <summary>Rodzaj instytucji dla rachunku inwestycyjnego bez stałej instytucji.</summary>
    public static InstitutionKind KindOf(BrokerKind kind) => kind switch
    {
        BrokerKind.CryptoExchange => InstitutionKind.CryptoExchange,
        BrokerKind.Bank => InstitutionKind.Bank,
        _ => Of(kind)?.Kind ?? InstitutionKind.Other,
    };
}
