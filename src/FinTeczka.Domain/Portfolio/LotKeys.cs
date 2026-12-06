using System.Globalization;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Domain.Portfolio;

/// <summary>
/// Oznaczenia partii w <see cref="Transaction.LotKey"/>: nadane przez brokera przy imporcie (np. „xtb:123” - numer pozycji XTB,
/// „osp:partia:EDO0335:20250303” - obligacje skarbowe: seria i dzień zakupu) albo „tx:{id}” - partia z operacji nabycia o tym identyfikatorze
/// (partia wskazana ręcznie w formularzu sprzedaży).
/// </summary>
public static class LotKeys
{
    private const string AcquisitionPrefix = "tx:";
    private const string XtbPrefix = "xtb:";
    private const string TreasuryBondPrefix = "osp:partia:";

    /// <summary>Oznaczenie partii z operacji nabycia.</summary>
    public static string ForAcquisition(Guid transactionId) => AcquisitionPrefix + transactionId.ToString("D");

    /// <summary>Oznaczenie, którym sprzedaż wskazuje partię: nadane przez brokera, a bez niego - z operacji nabycia.</summary>
    public static string Of(Lot lot) => lot.LotKey ?? ForAcquisition(lot.OpenTransactionId);

    /// <summary>Partia nosi to oznaczenie albo pochodzi z operacji nabycia wskazanej przez „tx:{id}”.</summary>
    public static bool Matches(Lot lot, string key) =>
        lot.LotKey == key
        || key.StartsWith(AcquisitionPrefix, StringComparison.Ordinal) && Guid.TryParse(key.AsSpan(AcquisitionPrefix.Length), out var id) && id == lot.OpenTransactionId;

    /// <summary>Oznaczenie brokera do opisu („pozycja XTB 123”, „zakup z 2025-03-03” - obligacje skarbowe); null dla partii wskazanej z operacji nabycia.</summary>
    public static string? BrokerName(string key) =>
        key.StartsWith(XtbPrefix, StringComparison.Ordinal) ? $"pozycja XTB {key[XtbPrefix.Length..]}"
        : key.StartsWith(TreasuryBondPrefix, StringComparison.Ordinal)
          && DateOnly.TryParseExact(key[(key.LastIndexOf(':') + 1)..], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var purchase)
            ? $"zakup z {purchase:yyyy-MM-dd}"
            : null;
}
