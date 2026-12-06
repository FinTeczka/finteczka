using System.Text.RegularExpressions;
using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.Instruments;

/// <summary>
/// Kwity depozytowe (GDR, ADR): giełda wskazuje rynek notowań, a ISIN - depozytariusza (np. US7960508882 - GDR Samsunga), tymczasem podatek
/// od dywidend pobiera kraj spółki (Korea Płd.). Kraju emitenta nie wolno brać z giełdy ani z prefiksu ISIN takiego papieru.
/// </summary>
public static partial class DepositaryReceipts
{
    /// <summary>
    /// Kwit z Londynu: segment IOB (papiery spółek spoza Wielkiej Brytanii) albo akcja z LSE notowana w innej walucie niż funt
    /// (np. Samsung Electronics w USD).
    /// </summary>
    public static bool IsLikelyLondonReceipt(InstrumentType type, string? exchange, string? currency) =>
        type == InstrumentType.Stock
        && (string.Equals(exchange, "IOB", StringComparison.OrdinalIgnoreCase)
            || string.Equals(exchange, "LSE", StringComparison.OrdinalIgnoreCase) && Currencies.Normalize(currency ?? string.Empty) is not ("GBP" or "GBX"));

    public static bool IsLikelyLondonReceipt(Instrument instrument) => IsLikelyLondonReceipt(instrument.Type, instrument.Exchange, instrument.Currency);

    /// <summary>
    /// Akcja z giełdy w USA z krajem US, której nazwa ma formę prawną spółki spoza USA - kwit depozytowy (ADR) albo spółka zagraniczna
    /// notowana wprost w USA. Podatek od dywidend pobiera wtedy kraj spółki (np. Tajwan, Dania), a nie USA.
    /// </summary>
    public static bool IsLikelyUsReceipt(Instrument instrument) =>
        instrument.Type == InstrumentType.Stock && string.Equals(instrument.Country?.Trim(), "US", StringComparison.OrdinalIgnoreCase)
        && HasForeignLegalForm(instrument.Name);

    /// <summary>Forma prawna spółki spoza USA w nazwie (spółki z USA: Inc., Corp., Company, LLC) albo oznaczenie kwitu (ADR, ADS).</summary>
    public static bool HasForeignLegalForm(string? name) => ForeignLegalForm().IsMatch(name ?? string.Empty);

    [GeneratedRegex(@"(?<![\w.])(plc|p\.l\.c\.|N\.V\.|NV|AG|SE|S\.A\.|SA|Ltd\.?|Limited|ADR|ADS|A/S|AB|ASA|Oyj|S\.p\.A\.|SpA|KGaA)(?![\w])",
        RegexOptions.IgnoreCase)]
    private static partial Regex ForeignLegalForm();
}
