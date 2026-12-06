using System.Collections.Concurrent;
using System.Security.Cryptography;
using FinTeczka.Application.Services;

namespace FinTeczka.Web.Services;

/// <summary>
/// Układ tabeli przestawnej w drodze do pliku: strona zostawia bieżący układ (także niezapisany) pod jednorazowym biletem, a przeglądarka
/// pobiera arkusz zwykłym żądaniem <c>/export/pivot/{bilet}</c> - plik nie idzie przez połączenie strony. Bilet działa krótko i tylko
/// dla użytkownika, który go wystawił; niesie własną kopię układu z chwili kliknięcia, niezależną od dalszych zmian na stronie.
/// </summary>
public sealed class PivotExportTickets(TimeProvider time)
{
    private static readonly TimeSpan TicketLifetime = TimeSpan.FromMinutes(2);
    private readonly ConcurrentDictionary<string, Ticket> _tickets = new(StringComparer.Ordinal);

    public string Register(Guid userId, Guid ownerId, PivotProfile profile)
    {
        var now = time.GetUtcNow();
        foreach (var (key, _) in _tickets.Where(t => t.Value.ExpiresAt < now).ToList())
        {
            _tickets.TryRemove(key, out _);
        }

        var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _tickets[ticket] = new Ticket(userId, ownerId, profile.Duplicate(), now + TicketLifetime);
        return ticket;
    }

    public Ticket? Take(string ticket, Guid userId) =>
        _tickets.TryGetValue(ticket, out var entry) && entry.UserId == userId && entry.ExpiresAt >= time.GetUtcNow() && _tickets.TryRemove(ticket, out _)
            ? entry
            : null;

    public sealed record Ticket(Guid UserId, Guid OwnerId, PivotProfile Profile, DateTimeOffset ExpiresAt);
}
