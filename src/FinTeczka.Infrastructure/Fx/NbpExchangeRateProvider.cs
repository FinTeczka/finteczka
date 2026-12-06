using System.Globalization;
using System.Net;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Market;

namespace FinTeczka.Infrastructure.Fx;

/// <summary>Kursy średnie NBP z API api.nbp.pl (tabela A).</summary>
public sealed class NbpExchangeRateProvider(HttpClient http) : IExchangeRateProvider
{
    public const string HttpClientName = "nbp";

    public async Task<IReadOnlyList<FxRate>> GetRatesAsync(string currency, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        var code = currency.Trim().ToLowerInvariant();
        var url = $"https://api.nbp.pl/api/exchangerates/rates/a/{code}/{from:yyyy-MM-dd}/{to:yyyy-MM-dd}/?format=json";
        using var response = await http.GetAsync(url, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return []; // brak notowań w zakresie (weekend/święta) albo waluta spoza tabeli A
        }

        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            // Odrzucone zapytanie (np. limit 367 dni, zakres sprzed 2002 r.) to nie „brak tabel” - pusta lista zostałaby zapamiętana
            // jako dni bez kursów i luka nie zostałaby już nigdy uzupełniona. Błąd: zakres zostanie pobrany przy następnej próbie.
            var detail = (await response.Content.ReadAsStringAsync(ct)).Trim();
            throw new HttpRequestException($"NBP odrzucił zapytanie o kursy {currency} {from:dd.MM.yyyy}-{to:dd.MM.yyyy} (HTTP 400)"
                                           + (detail.Length > 0 ? $": {detail[..Math.Min(detail.Length, 200)]}" : "."), null, response.StatusCode);
        }

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return ParseSeries(doc.RootElement);
    }

    public async Task<IReadOnlyList<FxRate>> GetCurrentTableAsync(CancellationToken ct = default)
    {
        using var response = await http.GetAsync("https://api.nbp.pl/api/exchangerates/tables/a/?format=json", ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return ParseTable(doc.RootElement);
    }

    internal static IReadOnlyList<FxRate> ParseSeries(JsonElement root)
    {
        var code = root.GetProperty("code").GetString()!.ToUpperInvariant();
        return root.GetProperty("rates").EnumerateArray().Select(r => new FxRate
        {
            Currency = code,
            Date = DateOnly.ParseExact(r.GetProperty("effectiveDate").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture),
            Rate = r.GetProperty("mid").GetDecimal(),
            TableNumber = r.TryGetProperty("no", out var no) ? no.GetString() : null,
        }).ToList();
    }

    internal static IReadOnlyList<FxRate> ParseTable(JsonElement root)
    {
        var list = new List<FxRate>();
        foreach (var table in root.EnumerateArray())
        {
            var date = DateOnly.ParseExact(table.GetProperty("effectiveDate").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var no = table.TryGetProperty("no", out var n) ? n.GetString() : null;
            list.AddRange(table.GetProperty("rates").EnumerateArray().Select(r => new FxRate
            {
                Currency = r.GetProperty("code").GetString()!.ToUpperInvariant(),
                Date = date,
                Rate = r.GetProperty("mid").GetDecimal(),
                TableNumber = no,
            }));
        }

        return list;
    }
}
