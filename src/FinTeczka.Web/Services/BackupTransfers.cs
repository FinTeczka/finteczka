using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace FinTeczka.Web.Services;

/// <summary>
/// Pliki kopii w drodze między przeglądarką a serwerem. Pobieranie: komponent zapisuje kopię do pliku tymczasowego i rejestruje jednorazowy
/// bilet, a przeglądarka pobiera plik zwykłym żądaniem (duży plik nie idzie przez połączenie SignalR). Wgrany plik do przywrócenia
/// czeka w pliku tymczasowym do potwierdzenia.
/// </summary>
public sealed class BackupTransfers
{
    private static readonly TimeSpan TicketLifetime = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, Ticket> _tickets = new(StringComparer.Ordinal);
    private readonly string _directory;

    public BackupTransfers(IConfiguration configuration)
    {
        _directory = Path.Combine(configuration["Backup:Directory"] ?? Path.Combine("data", "kopie"), ".tymczasowe");
        // Pozostałości po restarcie w trakcie pobierania lub wgrywania - bilety i tak przepadły razem z pamięcią procesu.
        if (Directory.Exists(_directory))
        {
            foreach (var file in Directory.EnumerateFiles(_directory))
            {
                TryDelete(file);
            }
        }
    }

    public FileStream CreateTemporary(out string path)
    {
        Directory.CreateDirectory(_directory);
        path = Path.Combine(_directory, $"{Guid.NewGuid():N}.tmp");
        return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    }

    /// <param name="deleteAfterDownload">Plik tymczasowy - znika po pobraniu albo po wygaśnięciu biletu.</param>
    public string Register(string path, Guid userId, string fileName, bool deleteAfterDownload)
    {
        foreach (var (key, stale) in _tickets.Where(t => t.Value.ExpiresAtUtc < DateTime.UtcNow).ToList())
        {
            if (_tickets.TryRemove(key, out _) && stale.DeleteAfterDownload)
            {
                TryDelete(stale.Path);
            }
        }

        var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _tickets[ticket] = new Ticket(path, userId, fileName, deleteAfterDownload, DateTime.UtcNow + TicketLifetime);
        return ticket;
    }

    /// <summary>Bilet jest jednorazowy i tylko dla użytkownika, który utworzył plik.</summary>
    public Ticket? Take(string ticket, Guid userId) =>
        _tickets.TryGetValue(ticket, out var entry) && entry.UserId == userId && entry.ExpiresAtUtc >= DateTime.UtcNow && _tickets.TryRemove(ticket, out _)
            ? entry
            : null;

    public static void TryDelete(string? path)
    {
        if (path is null)
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public sealed record Ticket(string Path, Guid UserId, string FileName, bool DeleteAfterDownload, DateTime ExpiresAtUtc);
}
