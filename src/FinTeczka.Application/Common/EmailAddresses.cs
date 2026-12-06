using System.Net.Mail;
using FinTeczka.Domain.Common;

namespace FinTeczka.Application.Common;

/// <summary>
/// Adres e-mail wpisany przez użytkownika - jedno sprawdzenie dla profilu, osób czerwonej teczki, nadawcy poczty i wysyłki: sam adres (bez nazwy
/// wyświetlanej i nawiasów), który przyjmie wysyłka poczty, z kropką w domenie. Adresy w sieci lokalnej z domeną bez kropki (np. jan@localhost)
/// nie są obsługiwane - ostrzeżenia i czerwona teczka muszą dojść przez zwykły serwer poczty.
/// </summary>
public static class EmailAddresses
{
    public static bool IsValid(string? address) => Check(address) == Problem.None;

    /// <summary>Adres do zapisu: null dla pustego, inaczej poprawny adres bez spacji na brzegach.</summary>
    public static string? Normalize(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return null;
        }

        var trimmed = address.Trim();
        return Check(trimmed) switch
        {
            Problem.None => trimmed,
            Problem.LocalDomain => throw new DomainException(
                $"Adres e-mail „{trimmed}” ma domenę bez kropki - adresy w sieci lokalnej (np. jan@localhost) nie są obsługiwane. Wpisz pełny adres, np. jan.kowalski@example.com."),
            _ => throw new DomainException($"Adres e-mail „{trimmed}” jest niepoprawny - wpisz np. jan.kowalski@example.com."),
        };
    }

    private enum Problem
    {
        None,
        Invalid,

        /// <summary>Domena bez kropki - np. localhost albo nazwa komputera w sieci domowej.</summary>
        LocalDomain,
    }

    private static Problem Check(string? address)
    {
        if (address?.Trim() is not { Length: > 0 } trimmed || !MailAddress.TryCreate(trimmed, out var parsed) || parsed.Address != trimmed)
        {
            return Problem.Invalid;
        }

        // Kropka wewnątrz domeny, nie tylko na końcu („jan@pl.”) - MailAddress przyjmuje też domeny z jednego członu.
        var host = parsed.Host;
        return !host.Contains('.') ? Problem.LocalDomain : host.EndsWith('.') ? Problem.Invalid : Problem.None;
    }
}
