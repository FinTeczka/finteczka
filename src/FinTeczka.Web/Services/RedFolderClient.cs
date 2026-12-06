namespace FinTeczka.Web.Services;

/// <summary>Opis odwiedzającego strony pod linkami czerwonej teczki do dziennika: adres IP i skrócona przeglądarka.</summary>
public static class RedFolderClient
{
    public static string Describe(HttpContext http)
    {
        var ip = http.Connection.RemoteIpAddress?.ToString() ?? "?";
        var agent = http.Request.Headers.UserAgent.ToString();
        return agent.Length == 0 ? ip : $"{ip} · {(agent.Length > 120 ? agent[..120] : agent)}";
    }

    /// <summary>
    /// Token w adresie strony: bez wysyłania go dalej w nagłówku Referer, bez indeksowania i bez zapisu w pamięci podręcznej. Nagłówki pamięci
    /// podręcznej takie, jakich wymaga ochrona formularzy (antiforgery) - inaczej nadpisuje je sama i zapisuje ostrzeżenie w logu.
    /// </summary>
    public static void ProtectTokenPage(HttpContext http)
    {
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        http.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        http.Response.Headers.CacheControl = "no-cache, no-store";
        http.Response.Headers.Pragma = "no-cache";
    }
}
