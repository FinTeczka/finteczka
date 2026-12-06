namespace FinTeczka.Application.Security;

/// <summary>
/// Kod odzyskiwania danych użytkownika: 32 znaki w 8 grupach po 4 (alfabet Crockforda - bez I, L, O i U, więc bez pomyłek przy przepisywaniu
/// z kartki), 160 bitów losowości. Pokazywany raz - do wydrukowania i schowania, np. w papierowej czerwonej teczce. Alfabet, postać i normalizacja
/// wpisu - wspólne z kodami zapasowymi logowania dwuskładnikowego (<see cref="CrockfordCode"/>).
/// </summary>
public static class RecoveryCode
{
    public const int Groups = 8;
    public const int GroupLength = 4;
    public const int Length = Groups * GroupLength;

    public static string Generate() => CrockfordCode.Generate(Length);

    /// <summary>Postać do pokazania: grupy rozdzielone myślnikami.</summary>
    public static string Format(string code) => CrockfordCode.Format(code, GroupLength);

    /// <summary>
    /// Kod wpisany przez użytkownika w postaci do wyprowadzenia klucza: wielkie litery, bez spacji, tabulatorów, końców wierszy i myślników,
    /// O jako 0, I i L jako 1. Null - niedozwolony znak albo zła długość.
    /// </summary>
    public static string? Normalize(string? input) => CrockfordCode.Normalize(input, Length);
}
