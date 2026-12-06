using System.Text.Json;
using System.Text.Json.Serialization;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Import;

/// <summary>
/// Stan sprzed importu operacji wcześniejszych paczek, które import usunął (partie zastąpione zakupami, strony połączonych
/// przeniesień) albo zmienił (wydanie zamienione w przeniesienie). Zapisywany przy paczce (<see cref="ImportBatch.ReplacedTransactions"/>),
/// żeby wycofanie importu przywróciło stan sprzed niego.
/// </summary>
public sealed record ImportBatchSnapshot(IReadOnlyList<Transaction> Deleted, IReadOnlyList<Transaction> Updated)
{
    private static readonly ImportBatchSnapshot Empty = new([], []);

    [JsonIgnore]
    public int Count => Deleted.Count + Updated.Count;

    /// <summary>Czy import usunął albo zmienił operacje podanej paczki - tamtej nie można wtedy wycofać przed nim.</summary>
    public bool Touches(Guid importBatchId) => Deleted.Concat(Updated).Any(t => t.ImportBatchId == importBatchId);

    public static ImportBatchSnapshot Read(ImportBatch batch) => string.IsNullOrWhiteSpace(batch.ReplacedTransactions)
        ? Empty
        : JsonSerializer.Deserialize<ImportBatchSnapshot>(batch.ReplacedTransactions) ?? Empty;

    public string? Write() => Count == 0 ? null : JsonSerializer.Serialize(this);

    /// <summary>Kopia operacji przed zmianą wprowadzaną przez import.</summary>
    public static Transaction Copy(Transaction transaction) => JsonSerializer.Deserialize<Transaction>(JsonSerializer.SerializeToUtf8Bytes(transaction))!;
}
