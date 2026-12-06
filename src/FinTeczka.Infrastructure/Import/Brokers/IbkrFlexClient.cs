using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using FinTeczka.Application.Abstractions;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// Flex Web Service w wersji 3: <c>SendRequest</c> zleca raport i zwraca kod odbioru, <c>GetStatement</c> wydaje plik, gdy jest gotowy.
/// Usługa przyjmuje jedno żądanie na sekundę i dziesięć na minutę na token - stąd rosnące odstępy między próbami odbioru. Token idzie
/// w adresie żądania (tak wymaga usługa), dlatego klient HTTP nie zapisuje adresów w logach.
/// </summary>
public sealed class IbkrFlexClient(HttpClient http) : IIbkrFlexClient
{
    public const string HttpClientName = "ibkr-flex";
    public static readonly Uri BaseAddress = new("https://ndcdyn.interactivebrokers.com/AccountManagement/FlexWebService/");

    /// <summary>Odstępy przed kolejnymi próbami odbioru raportu - razem około półtorej minuty, poniżej limitu żądań usługi.</summary>
    private static readonly int[] WaitSeconds = [3, 5, 8, 10, 15, 15, 15, 20];

    /// <summary>Kod „za dużo żądań z tego tokenu” i przerwy przed ponowieniem zlecenia raportu (zero - ostatnia próba).</summary>
    private const int TooManyRequests = 1018;
    private static readonly int[] BusyWaitSeconds = [30, 45, 0];

    /// <summary>Raport w przygotowaniu albo usługa chwilowo zajęta - odbiór ponawia się po przerwie.</summary>
    private static readonly HashSet<int> NotReadyCodes = [1001, 1004, 1005, 1006, 1007, 1008, 1009, 1018, 1019, 1021];

    /// <summary>Błędy, których ponowienie nie naprawi - trzeba zmienić token, zapytanie albo ustawienia usługi.</summary>
    private static readonly Dictionary<int, string> PermanentCodes = new()
    {
        [1010] = "IBKR nie obsługuje już starych zapytań (Legacy) - utwórz Activity Flex Query.",
        [1011] = "Usługa Flex Web Service jest wyłączona na koncie - włącz ją w Client Portal (Performance & Reports → Flex Queries → Flex Web Service Configuration).",
        [1012] = "Token Flex Web Service wygasł - utwórz nowy w Client Portal i wpisz go tutaj.",
        [1013] = "Token ma ograniczenie adresów IP, a serwer łączy się z innego adresu - zmień ograniczenie przy tokenie w Client Portal.",
        [1014] = "Numer zapytania (Query ID) jest nieprawidłowy - sprawdź go na liście Flex Queries.",
        [1015] = "Token Flex Web Service jest nieprawidłowy - sprawdź, czy został wpisany w całości.",
        [1016] = "IBKR nie rozpoznaje konta tego zapytania.",
        [1020] = "IBKR odrzucił żądanie - sprawdź token i numer zapytania.",
    };

    private static readonly Dictionary<int, string> OtherCodes = new()
    {
        [1003] = "Raport nie jest teraz dostępny w IBKR - spróbuj później.",
        [1018] = "Za dużo żądań z tego tokenu - spróbuj za kilka minut.",
        [1025] = "Za dużo nieudanych prób - IBKR chwilowo nie przyjmuje żądań z tym tokenem; spróbuj później.",
    };

    /// <summary>Przerwa między żądaniami - podmieniana w testach.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    public async Task<byte[]> DownloadAsync(string token, string queryId, FlexPeriod? period = null, CancellationToken ct = default)
    {
        // Okres w żądaniu (fd i td, zawsze razem) zastępuje okres zapisany w zapytaniu.
        var range = period is null ? string.Empty
            : $"&fd={period.From.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}&td={period.To.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";
        var request = $"SendRequest?t={Uri.EscapeDataString(token)}&q={Uri.EscapeDataString(queryId)}&v=3{range}";
        FlexAnswer? sent = null;
        foreach (var seconds in BusyWaitSeconds)
        {
            sent = ReadResponse(await GetAsync(request, ct)) ?? throw new IbkrFlexException("IBKR nie przyjął zlecenia raportu - odpowiedź w nieznanym formacie.");
            // Limit żądań na minutę wyczerpany (np. kilka raportów pod rząd) - chwila przerwy i ponowienie zlecenia.
            if (sent.Failure?.Code != TooManyRequests || seconds == 0)
            {
                break;
            }

            await Delay(TimeSpan.FromSeconds(seconds), ct);
        }

        if (sent!.Failure is { } refused)
        {
            throw refused;
        }

        IbkrFlexException? last = null;
        foreach (var seconds in WaitSeconds)
        {
            await Delay(TimeSpan.FromSeconds(seconds), ct);
            var body = await GetAsync($"GetStatement?t={Uri.EscapeDataString(token)}&q={Uri.EscapeDataString(sent.ReferenceCode)}&v=3", ct);
            if (ReadResponse(body) is not { } answer)
            {
                // Strona WWW zamiast raportu (przerwa techniczna, strona logowania) - przejściowo; inny plik niż XML - zła konfiguracja zapytania.
                return IsReport(body) ? body
                    : IsWebPage(body) ? throw new IbkrFlexException("IBKR odpowiedział stroną WWW zamiast raportu (np. przerwa techniczna) - spróbuj później.")
                    : throw new IbkrFlexException("IBKR zwrócił raport w innym formacie niż XML - w ustawieniach zapytania Flex wybierz Format: XML.", permanent: true);
            }

            last = answer.Failure ?? new IbkrFlexException("IBKR nie wydał raportu - odpowiedź bez pliku.");
            if (last.Code is not { } code || !NotReadyCodes.Contains(code))
            {
                throw last;
            }
        }

        throw new IbkrFlexException("IBKR nie przygotował raportu na czas - spróbuj ponownie za kilka minut"
                                    + (last is null ? "." : $" (ostatnia odpowiedź: {last.Message})"), last?.Code);
    }

    private async Task<byte[]> GetAsync(string relative, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(relative, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new IbkrFlexException($"IBKR odpowiedział kodem HTTP {(int)response.StatusCode} - spróbuj później.");
            }

            return await response.Content.ReadAsByteArrayAsync(ct);
        }
        catch (HttpRequestException)
        {
            // Bez treści wyjątku - bywa w niej adres żądania z tokenem.
            throw new IbkrFlexException("Nie udało się połączyć z IBKR - spróbuj później.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IbkrFlexException("IBKR nie odpowiedział na czas - spróbuj później.");
        }
    }

    /// <summary>Odpowiedź jest stroną WWW (HTML), a nie plikiem raportu.</summary>
    internal static bool IsWebPage(byte[] body) =>
        Head(body).Contains("<html", StringComparison.OrdinalIgnoreCase) || Head(body).Contains("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase);

    /// <summary>Plik zaczyna się jak raport Flex Query w XML.</summary>
    internal static bool IsReport(byte[] body) => Head(body).Contains("<FlexQueryResponse", StringComparison.Ordinal);

    /// <summary>
    /// Odpowiedź usługi (<c>FlexStatementResponse</c>): kod odbioru albo błąd; null, gdy treść nie jest odpowiedzią usługi (to raport albo coś innego).
    /// </summary>
    internal static FlexAnswer? ReadResponse(byte[] body)
    {
        if (!Head(body).Contains("<FlexStatementResponse", StringComparison.Ordinal))
        {
            return null;
        }

        XElement root;
        try
        {
            using var stream = new MemoryStream(body);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            root = XDocument.Load(reader).Root!;
        }
        catch (XmlException)
        {
            return new FlexAnswer(string.Empty, new IbkrFlexException("IBKR zwrócił nieczytelną odpowiedź - spróbuj później."));
        }

        var status = root.Element("Status")?.Value.Trim() ?? string.Empty;
        var reference = root.Element("ReferenceCode")?.Value.Trim() ?? string.Empty;
        if (status.Equals("Success", StringComparison.OrdinalIgnoreCase) && reference.Length > 0)
        {
            return new FlexAnswer(reference, null);
        }

        var code = int.TryParse(root.Element("ErrorCode")?.Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : (int?)null;
        var message = root.Element("ErrorMessage")?.Value.Trim() is { Length: > 0 } text ? text : "odpowiedź bez opisu błędu";
        return new FlexAnswer(string.Empty, code is { } known && PermanentCodes.TryGetValue(known, out var permanent)
            ? new IbkrFlexException(permanent, code, permanent: true)
            : new IbkrFlexException(code is { } other && OtherCodes.TryGetValue(other, out var translated) ? translated : $"IBKR: {message}" + (code is null ? string.Empty : $" (kod {code})"), code));
    }

    private static string Head(byte[] body) => Encoding.UTF8.GetString(body, 0, Math.Min(body.Length, 600));

    internal sealed record FlexAnswer(string ReferenceCode, IbkrFlexException? Failure);
}
