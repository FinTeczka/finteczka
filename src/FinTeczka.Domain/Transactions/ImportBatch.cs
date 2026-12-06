using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Domain.Transactions;

/// <summary>Paczka zaimportowanych operacji - pozwala wycofać cały import.</summary>
public class ImportBatch : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public Guid BrokerAccountId { get; set; }
    public string Source { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public int TransactionCount { get; set; }
    public DateTime ImportedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Operacje wcześniejszych importów, które ten import usunął (np. partie zastąpione zakupami, strony połączonych przeniesień)
    /// albo zmienił - ich stan sprzed importu (JSON). Wycofanie paczki je przywraca.
    /// </summary>
    public string? ReplacedTransactions { get; set; }

    /// <summary>Nazwa pliku i kopie operacji do wycofania importu - kluczem portfela właściciela (<see cref="ISealedEntity"/>).</summary>
    public string? Sealed { get; set; }
}
