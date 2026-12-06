using System.Text.RegularExpressions;

namespace FinTeczka.Application.Common;

/// <summary>
/// Nazwa wyświetlana użytkownika trafia do wiadomości wysyłanych bliskim (czerwona teczka) i innym użytkownikom (udostępnienia) - bez adresów
/// stron: konto nie może posłużyć do rozsyłania cudzych linków pod szyldem FinTeczka (programy pocztowe robią z adresu link).
/// </summary>
public static partial class DisplayNames
{
    /// <summary>Tekst z adresem strony (schemat, „www.” albo nazwa z popularną domeną najwyższego poziomu).</summary>
    public static bool LooksLikeAddress(string text) =>
        text.Contains("://", StringComparison.Ordinal) || text.Contains("www.", StringComparison.OrdinalIgnoreCase) || DomainName().IsMatch(text);

    /// <summary>
    /// Nazwa do wiadomości z nazwy zapisanej przez starsze wersje (bez sprawdzenia, np. wzięta z loginu): adres strony bez kropek, żeby nie
    /// stał się linkiem.
    /// </summary>
    public static string ForMessages(string name) =>
        LooksLikeAddress(name) ? name.Replace("://", " ", StringComparison.Ordinal).Replace('.', ' ') : name;

    [GeneratedRegex(@"\b[\w-]+\.(pl|com|net|org|eu|io|xyz|info|biz|ru|cn|top|link|click)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DomainName();
}
