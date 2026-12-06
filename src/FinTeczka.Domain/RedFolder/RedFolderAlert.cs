using System.Globalization;
using System.Text;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Domain.RedFolder;

/// <summary>Jak bliscy dostają czerwoną teczkę po zadziałaniu powiadomienia.</summary>
public enum RedFolderDelivery
{
    /// <summary>Osobisty link do strony z pytaniami - PDF z danych właściciela (przygotowany zawczasu, gdy szyfruje dane), aplikacja dostępna z internetu.</summary>
    Link = 0,
    /// <summary>PDF zaszyfrowany odpowiedziami w załączniku (aplikacja tylko w sieci domowej) - dane z dnia wysyłki.</summary>
    Attachment = 1,
}

/// <summary>
/// Powiadomienie bliskich o czerwonej teczce („wyłącznik bezpieczeństwa”): gdy właściciel przez <see cref="InactivityDays"/> dni nie korzysta
/// z aplikacji, najpierw dostaje ostrzeżenia, a potem zaufane osoby dostają teczkę.
/// </summary>
public class RedFolderAlert : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public bool Enabled { get; set; }
    public int InactivityDays { get; set; } = RedFolderAlertRules.DefaultInactivityDays;
    public RedFolderDelivery Delivery { get; set; }

    /// <summary>Karencja po poprawnych odpowiedziach (tylko link): 0 - od razu; w tym czasie właściciel może zablokować dostęp.</summary>
    public int GraceHours { get; set; }

    /// <summary>Osobista wiadomość dołączana do maila dla bliskich.</summary>
    public string? Message { get; set; }

    /// <summary>Włączenie powiadomienia albo potwierdzenie „wszystko w porządku” - liczy się jak aktywność w aplikacji.</summary>
    public DateTime? CheckInAtUtc { get; set; }

    /// <summary>Początek okresu nieaktywności, którego dotyczą wysłane ostrzeżenia (inny początek - ostrzeżenia od nowa).</summary>
    public DateTime? WarnedForSinceUtc { get; set; }

    /// <summary>Najbliższy terminowi próg wysłanego ostrzeżenia (14, 7 albo 1 dzień przed).</summary>
    public int? LastWarningDays { get; set; }
    public DateTime? LastWarningAtUtc { get; set; }

    /// <summary>Skrót tokenu linku „wszystko w porządku” z ostatniego ostrzeżenia.</summary>
    public string? CheckInTokenHash { get; set; }

    /// <summary>Wysłanie teczki do bliskich (null - jeszcze nie).</summary>
    public DateTime? TriggeredAtUtc { get; set; }

    public DateTime? LastCheckAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Wiadomość osobista zaszyfrowana kluczem serwera - wysyłana bez właściciela (<see cref="ISealedEntity"/>).</summary>
    public string? Sealed { get; set; }

    /// <summary>Ostrzeżenia od nowa - dla nowego okresu nieaktywności (potwierdzenie, ponowne włączenie, przywrócona kopia).</summary>
    public void ResetWarnings() => (WarnedForSinceUtc, LastWarningDays, LastWarningAtUtc, CheckInTokenHash) = (null, null, null, null);

    /// <summary>Odliczanie od teraz, jak po potwierdzeniu „wszystko w porządku”.</summary>
    public void RestartCountdown(DateTime nowUtc)
    {
        CheckInAtUtc = nowUtc;
        ResetWarnings();
    }

    /// <summary>Unieważnienie wysłanej teczki („Unieważnij linki”, blokada w karencji, przywrócona kopia): znów niewysłana, odliczanie od teraz.</summary>
    public void Revoke(DateTime nowUtc)
    {
        TriggeredAtUtc = null;
        RestartCountdown(nowUtc);
        UpdatedAtUtc = nowUtc;
    }
}

/// <summary>Zaufana osoba: dostaje teczkę po odpowiedzi na trzy pytania ustalone przez właściciela (odpowiedź - jedno słowo).</summary>
public class RedFolderRecipient : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Question1 { get; set; } = string.Empty;
    public string Question2 { get; set; } = string.Empty;
    public string Question3 { get; set; } = string.Empty;

    /// <summary>
    /// Znormalizowane odpowiedzi (wiersz na odpowiedź) zaszyfrowane kluczem serwera - tylko u właścicieli, którzy jeszcze nie szyfrują danych
    /// (po włączeniu szyfrowania przechodzą do <see cref="AnswersSealed"/> i <see cref="AnswersVerifier"/>).
    /// </summary>
    public string AnswersProtected { get; set; } = string.Empty;

    /// <summary>Znormalizowane odpowiedzi zaszyfrowane kluczem teczki właściciela - do przygotowania PDF z hasłem z odpowiedzi.</summary>
    public string? AnswersSealed { get; set; }

    /// <summary>
    /// Weryfikator odpowiedzi (PBKDF2 z sekretem serwera z sejfu) - strona pod linkiem sprawdza nim odpowiedzi bez właściciela,
    /// a sama baza nie wystarcza do ich zgadywania.
    /// </summary>
    public string? AnswersVerifier { get; set; }
    public int SortOrder { get; set; }
    public DateTime? WelcomeSentAtUtc { get; set; }

    /// <summary>Wysłanie teczki do tej osoby (null - jeszcze nie albo wysyłka się nie udała - kolejna próba co godzinę).</summary>
    public DateTime? NotifiedAtUtc { get; set; }
    public DateTime? SendFailedAtUtc { get; set; }

    /// <summary>Skrót osobistego linku (po zadziałaniu powiadomienia albo w wiadomości próbnej do właściciela).</summary>
    public string? AccessTokenHash { get; set; }
    public DateTime? AccessExpiresAtUtc { get; set; }
    public bool AccessIsTest { get; set; }
    public int FailedAttempts { get; set; }
    public DateTime? LockedUntilUtc { get; set; }

    /// <summary>Poprawne odpowiedzi w czasie karencji - dostęp od <see cref="AccessRequestedAtUtc"/> + karencja, jeśli właściciel nie zablokuje.</summary>
    public DateTime? AccessRequestedAtUtc { get; set; }
    public string? BlockTokenHash { get; set; }
    public DateTime? AccessGrantedAtUtc { get; set; }

    /// <summary>Krótko ważny bilet pobrania PDF wydany po poprawnych odpowiedziach.</summary>
    public string? DownloadTicketHash { get; set; }
    public DateTime? DownloadTicketExpiresAtUtc { get; set; }
    public DateTime? LastOpenedAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Zaplanowana pusta teczka próbna (null - brak): wychodzi o tej chwili, oznaczona jako próba, z PDF bez danych.</summary>
    public DateTime? TestScheduledAtUtc { get; set; }

    /// <summary>Wysłanie ostatniej teczki próbnej.</summary>
    public DateTime? TestSentAtUtc { get; set; }

    /// <summary>
    /// Ostatnia nieudana wysyłka zaplanowanej teczki próbnej (null - brak): kolejna próba najwcześniej po godzinie, wpis w dzienniku tylko
    /// przy pierwszym błędzie - jak <see cref="SendFailedAtUtc"/> dla prawdziwej teczki, ale osobno, żeby próba nie opóźniała jej wysyłki.
    /// </summary>
    public DateTime? TestFailedAtUtc { get; set; }

    /// <summary>Link z teczki próbnej - prowadzi do pustego PDF (<see cref="RedFolderTestPdf"/>), nigdy do prawdziwej teczki.</summary>
    public bool AccessIsEmptyTest { get; set; }

    /// <summary>Imię, adres i pytania zaszyfrowane kluczem serwera - potrzebne do wysyłki bez właściciela (<see cref="ISealedEntity"/>).</summary>
    public string? Sealed { get; set; }

    /// <summary>
    /// Unieważnienie linków (<see cref="RedFolderAlert.Revoke"/>): bez linku (także próbnego), prośby o dostęp, biletu pobrania i błędnych prób,
    /// a teczka do tej osoby znów niewysłana.
    /// </summary>
    public void RevokeAccess()
    {
        (AccessTokenHash, AccessExpiresAtUtc, AccessIsTest, AccessIsEmptyTest, BlockTokenHash) = (null, null, false, false, null);
        (AccessRequestedAtUtc, AccessGrantedAtUtc, DownloadTicketHash, DownloadTicketExpiresAtUtc) = (null, null, null, null);
        (NotifiedAtUtc, SendFailedAtUtc, FailedAttempts, LockedUntilUtc) = (null, null, 0, null);
    }
}

/// <summary>
/// Pusta teczka próbna dla osoby (te same sekcje, bez danych) przygotowana przy planowaniu próby, gdy właściciel jest zalogowany: zaszyfrowana
/// odpowiedziami osoby jak prawdziwa, a w bazie dodatkowo kluczem serwera - wychodzi w zaplanowanej chwili także bez kluczy właściciela.
/// Identyfikator - identyfikator osoby.
/// </summary>
public class RedFolderTestPdf : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public DateTime PreparedAtUtc { get; set; }

    /// <summary>PDF (Base64) - w pakiecie zaszyfrowanym kluczem serwera.</summary>
    public string Pdf { get; set; } = string.Empty;

    public string? Sealed { get; set; }
}

/// <summary>
/// PDF teczki dla jednej osoby przygotowany zawczasu, gdy właściciel szyfruje dane i jest aktywny (jego klucze są otwarte): po zmianach teczki
/// i raz na dobę. Wysyłka w załączniku i pobranie z linku działają dzięki temu bez kluczy właściciela - właśnie wtedy, gdy go nie ma.
/// PDF jest zaszyfrowany odpowiedziami osoby (hasło pliku), a w bazie dodatkowo kluczem serwera. Identyfikator - identyfikator osoby.
/// </summary>
public class RedFolderPreparedPdf : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public DateTime PreparedAtUtc { get; set; }

    /// <summary>Skrót danych, z których powstał PDF (dzień, wpisy teczki, odpowiedzi) - inny oznacza, że trzeba go przygotować od nowa.</summary>
    public string SourceStamp { get; set; } = string.Empty;

    /// <summary>PDF (Base64) - w pakiecie zaszyfrowanym kluczem serwera.</summary>
    public string Pdf { get; set; } = string.Empty;

    public string? Sealed { get; set; }
}

public enum RedFolderAlertEventKind
{
    Enabled = 0,
    Disabled = 1,
    Warning = 2,
    CheckIn = 3,
    Triggered = 4,
    SendFailed = 5,
    WrongAnswers = 6,
    Locked = 7,
    AccessRequested = 8,
    AccessGranted = 9,
    AccessBlocked = 10,
    Opened = 11,
    Revoked = 12,
    Welcome = 13,
    Test = 14,
    Unlocked = 15,
    TestScheduled = 16,
    TestSent = 17,
    TestSkipped = 18,
}

/// <summary>Wpis dziennika powiadomienia (ostrzeżenia, wysyłki, próby dostępu, otwarcia).</summary>
public class RedFolderAlertEvent : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public Guid? RecipientId { get; set; }
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
    public RedFolderAlertEventKind Kind { get; set; }
    public string? Detail { get; set; }

    /// <summary>Szczegóły (adresy e-mail, adres IP i przeglądarka odwiedzającego) zaszyfrowane kluczem serwera (<see cref="ISealedEntity"/>).</summary>
    public string? Sealed { get; set; }
}

public static class RedFolderAlertRules
{
    public const int DefaultInactivityDays = 60;
    public const int MinInactivityDays = 7;
    public const int MaxInactivityDays = 730;

    /// <summary>Ostrzeżenia dla właściciela - tyle dni przed terminem.</summary>
    public static readonly int[] WarningDays = [14, 7, 1];

    /// <summary>Dozwolona karencja (godziny).</summary>
    public static readonly int[] GraceHoursOptions = [0, 24, 48, 168];

    /// <summary>Co tyle błędnych prób link blokuje się na dobę; po <see cref="MaxFailedAttempts"/> - do odblokowania przez właściciela.</summary>
    public const int AttemptsPerLock = 5;
    public const int MaxFailedAttempts = 15;

    public static string DisplayName(this RedFolderAlertEventKind kind) => kind switch
    {
        RedFolderAlertEventKind.Enabled => "Włączono powiadomienie",
        RedFolderAlertEventKind.Disabled => "Wyłączono powiadomienie",
        RedFolderAlertEventKind.Warning => "Ostrzeżenie do właściciela",
        RedFolderAlertEventKind.CheckIn => "Potwierdzenie „wszystko w porządku”",
        RedFolderAlertEventKind.Triggered => "Wysłano teczkę do bliskich",
        RedFolderAlertEventKind.SendFailed => "Błąd wysyłki",
        RedFolderAlertEventKind.WrongAnswers => "Błędne odpowiedzi",
        RedFolderAlertEventKind.Locked => "Link zablokowany po błędnych odpowiedziach",
        RedFolderAlertEventKind.AccessRequested => "Prośba o dostęp (karencja)",
        RedFolderAlertEventKind.AccessGranted => "Dostęp otwarty po karencji",
        RedFolderAlertEventKind.AccessBlocked => "Właściciel zablokował dostęp",
        RedFolderAlertEventKind.Opened => "Otwarto teczkę",
        RedFolderAlertEventKind.Revoked => "Unieważniono linki",
        RedFolderAlertEventKind.Welcome => "Wiadomość powitalna",
        RedFolderAlertEventKind.Test => "Wiadomość próbna",
        RedFolderAlertEventKind.Unlocked => "Odblokowano link",
        RedFolderAlertEventKind.TestScheduled => "Zaplanowano teczkę próbną",
        RedFolderAlertEventKind.TestSent => "Wysłano teczkę próbną",
        RedFolderAlertEventKind.TestSkipped => "Pominięto teczkę próbną",
        _ => kind.ToString(),
    };
}

/// <summary>Odpowiedzi na pytania: porównanie bez względu na wielkość liter, polskie znaki i interpunkcję; hasło PDF to odpowiedzi jedna po drugiej.</summary>
public static class RedFolderAnswers
{
    /// <summary>Małe litery i cyfry bez znaków diakrytycznych („Kraków” → „krakow”, „Łódź” → „lodz”).</summary>
    public static string Normalize(string? answer)
    {
        var decomposed = (answer ?? string.Empty).Trim().ToLowerInvariant().Replace('ł', 'l').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark && char.IsLetterOrDigit(c)))
        {
            sb.Append(c);
        }

        return sb.ToString();
    }

    /// <summary>Jedno słowo (bez spacji), po normalizacji co najmniej 2 znaki.</summary>
    public static bool IsSingleWord(string? answer) =>
        !string.IsNullOrWhiteSpace(answer) && !answer.Trim().Any(char.IsWhiteSpace) && Normalize(answer).Length >= 2;

    /// <summary>Hasło do PDF: znormalizowane odpowiedzi jedna po drugiej, bez spacji.</summary>
    public static string Password(IEnumerable<string> answers) => string.Concat(answers.Select(Normalize));
}
