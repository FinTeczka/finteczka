using FinTeczka.Application.Import;

namespace FinTeczka.Infrastructure.Tests.Import;

public static class ImportTestExtensions
{
    /// <summary>Jak <see cref="ImportService"/>: rodzaje operacji gotówkowych z reguł domyślnych importera.</summary>
    public static ImportParseResult WithDefaultRules(this ImportParseResult result, ITransactionImporter importer)
    {
        ImportRules.Apply(result, importer.DefaultRules);
        importer.AfterRules(result);
        return result;
    }
}
