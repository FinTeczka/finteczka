using System.Linq.Expressions;
using System.Reflection;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Users;
using FinTeczka.Infrastructure.Persistence.EfCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace FinTeczka.Infrastructure.Demo;

/// <summary>
/// Usuwanie konta demonstracyjnego z danymi: wiersze z identyfikatorem użytkownika we wszystkich tabelach (lista z modelu bazy, więc nowa
/// tabela z kolumną właściciela jest objęta od razu), a na końcu sam użytkownik. Tabele wspólne (katalog walorów, notowania, kursy, ustawienia
/// globalne) zostają - pilnuje tego test <c>Every_table_is_either_owned_by_a_user_or_shared</c>.
/// </summary>
public sealed class DemoDataRemover(IDbContextFactory<FinTeczkaDbContext> factory) : IDemoDataRemover
{
    /// <summary>Kolumny z identyfikatorem użytkownika: właściciel danych, użytkownik (klucze, obserwowane) i odbiorca udostępnienia.</summary>
    public static readonly IReadOnlyList<string> UserColumns = ["OwnerUserId", "UserId", "GranteeUserId"];

    private static readonly MethodInfo DeleteMethod = typeof(DemoDataRemover).GetMethod(nameof(DeleteAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    public async Task RemoveAsync(Guid userId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct) is not { } user)
        {
            return;
        }

        if (!DemoAccountService.IsDemoOwned(user))
        {
            throw new InvalidOperationException("Usuwanie danych dotyczy tylko konta demonstracyjnego.");
        }

        // Tabele po kolei według modelu, nie rodzice po dzieciach - klucze obce sprawdzane przy zatwierdzeniu (jak przy odtwarzaniu kopii).
        await db.Database.ExecuteSqlRawAsync("PRAGMA defer_foreign_keys = ON;", ct);
        foreach (var (entity, column) in UserTables(db.Model))
        {
            await (Task<int>)DeleteMethod.MakeGenericMethod(entity.ClrType).Invoke(null, [db, column, userId, ct])!;
        }

        await db.Users.Where(u => u.Id == userId).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>Tabele danych użytkowników z kolumną, po której rozpoznaje się użytkownika (tabela z dwiema kolumnami - dwa razy).</summary>
    public static IEnumerable<(IEntityType Entity, string Column)> UserTables(IModel model) =>
        model.GetEntityTypes().Where(e => e.ClrType != typeof(User))
            .SelectMany(e => UserColumns.Where(c => e.FindProperty(c)?.ClrType is { } type && (type == typeof(Guid) || type == typeof(Guid?))).Select(c => (e, c)));

    private static Task<int> DeleteAsync<T>(FinTeczkaDbContext db, string column, Guid userId, CancellationToken ct) where T : class
    {
        var row = Expression.Parameter(typeof(T), "row");
        var value = Expression.Property(row, column);
        var matches = Expression.Lambda<Func<T, bool>>(Expression.Equal(value, Expression.Constant(userId, value.Type)), row);
        return db.Set<T>().IgnoreQueryFilters().Where(matches).ExecuteDeleteAsync(ct);
    }
}
