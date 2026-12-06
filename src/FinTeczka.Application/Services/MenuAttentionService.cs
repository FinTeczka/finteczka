using System.Collections.Concurrent;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Tax;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Services;

/// <summary>Strona z czymś do sprawdzenia: adres pozycji menu i powód (dymek znacznika).</summary>
public sealed record MenuAttention(string Href, string Reason);

/// <summary>
/// Delikatne znaczniki w menu przy stronach z ostrzeżeniem wartym obejrzenia:
/// <list type="bullet">
/// <item>Podatki - aktywa w USA ponad próg podatku od spadków (zakładka „Spadek w USA”);</item>
/// <item>Wydatki - operacje w zakładce „Do sprawdzenia” (przelewy własne i powiązania niepewne) oraz stałe obciążenia widoczne w operacjach,
/// których nie ma na prowadzonej liście (zakładka „Stałe obciążenia” - z listy bierze czerwona teczka);</item>
/// <item>Ustawienia - u administratora awaria źródła danych dłuższa niż próg powiadomień.</item>
/// </list>
/// Menu odświeża się przy każdym przejściu, a sprawdzenia czytają portfel i operacje - wynik jest pamiętany kilka minut na użytkownika
/// (zmiana portfela albo wydatków liczy go od nowa). Błąd jednego sprawdzenia (np. zamknięte klucze) pomija tylko jego znacznik.
/// Nowe ostrzeżenie strony, które ma być widać w menu, dopisuje się tutaj.
/// </summary>
public sealed class MenuAttentionService(
    UsEstateTaxService usEstate,
    BankService bank,
    RecurringChargeService recurringCharges,
    DataSourceMonitor sources,
    IUserRepository users,
    IAppClock clock,
    ILogger<MenuAttentionService> logger)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<(Guid User, Guid Owner), (DateTime AtUtc, IReadOnlyList<MenuAttention> Items)> Cache = new();

    /// <param name="refresh">Liczyć od nowa (po zmianie portfela albo wydatków), a nie z pamięci.</param>
    public async Task<IReadOnlyList<MenuAttention>> GetAsync(Guid userId, Guid ownerId, bool refresh = false, CancellationToken ct = default)
    {
        var key = (userId, ownerId);
        if (!refresh && Cache.TryGetValue(key, out var cached) && clock.UtcNow - cached.AtUtc < Lifetime)
        {
            return cached.Items;
        }

        var items = new List<MenuAttention>();
        await CheckAsync(items, "podatek od spadków USA", async () =>
        {
            var estimate = await usEstate.GetAsync(userId, ownerId, ct);
            if (estimate.OverThreshold)
            {
                items.Add(new MenuAttention("taxes",
                    $"Aktywa w USA ({estimate.SitusUsd:N0} USD) ponad próg {UsEstateTax.ExemptionUsd:N0} USD podatku od spadków - zakładka „Spadek w USA”"));
            }
        });

        // Wydatki są prywatne - tylko własne, także przy oglądaniu cudzego portfela.
        await CheckAsync(items, "wydatki do sprawdzenia", async () =>
        {
            if ((await bank.GetSuggestionsAsync(userId, ct)).Count is > 0 and var count)
            {
                items.Add(new MenuAttention("expenses", $"Operacje do sprawdzenia: {count} - zakładka „Do sprawdzenia”"));
            }
        });

        await CheckAsync(items, "stałe obciążenia spoza listy", async () =>
        {
            if (await recurringCharges.CountNewDetectedAsync(userId, ct) is > 0 and var count)
            {
                items.Add(new MenuAttention("expenses", $"Stałe obciążenia spoza listy: {count} - zakładka „Stałe obciążenia”"));
            }
        });

        await CheckAsync(items, "źródła danych", async () =>
        {
            if (await users.GetByIdAsync(userId, ct) is not { IsAdmin: true })
            {
                return;
            }

            var report = await sources.GetAsync(ct);
            var failing = report.Sources
                .Where(s => s.State.FailingSinceUtc is { } since && clock.UtcNow - since > TimeSpan.FromHours(report.AlertHours))
                .Select(s => s.State.Provider is { Length: > 0 } provider ? provider : s.Source.ToString())
                .ToList();
            if (failing.Count > 0)
            {
                items.Add(new MenuAttention("settings", $"Awaria źródła danych: {string.Join(", ", failing)} - Ustawienia → Źródła danych"));
            }
        });

        Cache[key] = (clock.UtcNow, items);
        return items;
    }

    private async Task CheckAsync(List<MenuAttention> items, string what, Func<Task> check)
    {
        try
        {
            await check();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Znacznik menu ({What}) pominięty", what);
        }
    }
}
