using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Licensing;

namespace FinTeczka.Application.Common;

/// <summary>Wynik operacji z ostrzeżeniami dla użytkownika (np. ujemne saldo po transakcji).</summary>
public sealed record OperationResult<T>(T Value, IReadOnlyList<string> Warnings)
{
    public static OperationResult<T> Ok(T value) => new(value, []);
}

/// <summary>Brak dostępu do zasobu innego użytkownika.</summary>
public sealed class AccessDeniedException : Exception
{
    public AccessDeniedException() : base("Brak dostępu do wskazanych danych.") { }
    public AccessDeniedException(string message) : base(message) { }
    public AccessDeniedException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>Funkcja wymaga aktywnego planu FinTeczka Plus (od 1.01.2027).</summary>
public sealed class ProRequiredException(ProFeature feature, string? message = null)
    : Exception(message ?? "Ta funkcja jest dostępna w planie FinTeczka Plus.")
{
    public ProFeature Feature { get; } = feature;
}

/// <summary>Operacje na danych wspólnych dla wszystkich (np. katalog instrumentów) - tylko dla administratora.</summary>
public static class AdminGuard
{
    public static async Task<bool> IsAdminAsync(IUserRepository users, Guid userId, CancellationToken ct = default) =>
        await users.GetByIdAsync(userId, ct) is { IsAdmin: true, IsActive: true, IsDemo: false };

    public static async Task EnsureAsync(IUserRepository users, Guid userId, CancellationToken ct = default)
    {
        if (!await IsAdminAsync(users, userId, ct))
        {
            throw new AccessDeniedException("Operacja wymaga uprawnień administratora.");
        }
    }
}

/// <summary>Konto demonstracyjne służy tylko do podglądu - usługi zapisujące dane użytkownika odmawiają same (interfejs ukrywa przyciski).</summary>
public static class DemoGuard
{
    public const string Message = "Konto demonstracyjne służy tylko do podglądu - zmiany są wyłączone.";

    public static async Task EnsureNotDemoAsync(IUserRepository users, Guid userId, CancellationToken ct = default)
    {
        if (await users.GetByIdAsync(userId, ct) is { IsDemo: true })
        {
            throw new AccessDeniedException(Message);
        }
    }
}
