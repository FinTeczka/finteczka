using System.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;

namespace FinTeczka.Web.Endpoints;

public static class FinTeczkaEndpoints
{
    public static void MapFinTeczkaEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/account/logout", async (HttpContext http, FinTeczka.Application.Security.UserKeyService keys, RedFolderAlertService alerts) =>
        {
            // Sesja kluczy danych przestaje istnieć - skopiowane ciasteczko nie otworzy już danych, a klucze w pamięci się zamykają. Wcześniej,
            // póki są otwarte, PDF czerwonej teczki dla bliskich z ostatnimi zmianami (błąd nie blokuje wylogowania).
            if (http.User.GetUserId() is { } userId && http.User.GetKeySession() is { } session)
            {
                await alerts.PrepareBeforeSignOutAsync(userId);
                await keys.EndSessionAsync(userId, session.SessionId);
            }

            await http.SignOutAsync(AuthConstants.Scheme);
            return Results.LocalRedirect("/login");
        }).RequireAuthorization();

        // Aktywność w otwartym oknie (kliknięcie, dotknięcie, klawisz - finteczka.activity w app.js) liczy się do czerwonej teczki; samo otwarte okno nie.
        app.MapPost("/api/activity", async (HttpContext http, UserService users) =>
        {
            if (http.Request.Headers["Sec-Fetch-Site"] is { Count: > 0 } site && site != "same-origin")
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (http.User.GetUserId() is { } userId && await users.GetAsync(userId) is { } user)
            {
                await users.MarkSeenAsync(user);
            }

            return Results.NoContent();
        }).RequireAuthorization();

        // Ikony tickerów - pobrane automatycznie i zapisane w bazie.
        app.MapGet("/logo/{instrumentId:guid}", async (Guid instrumentId, LogoService logos, HttpContext http, CancellationToken ct) =>
        {
            var logo = await logos.GetAsync(instrumentId, ct);
            if (logo is null || http.User.GetUserId() is null)
            {
                return Results.NotFound();
            }

            http.Response.Headers.CacheControl = "private, max-age=86400";
            return Results.File(logo.Data, logo.ContentType, lastModified: logo.FetchedAtUtc, entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{logo.FetchedAtUtc.Ticks:x}\""));
        }).RequireAuthorization();

        // Ikony brokerów przy nazwach kont (favicona strony brokera).
        app.MapGet("/broker-icon/{broker:int}", async (int broker, IBrokerIconSource icons, HttpContext http, CancellationToken ct) =>
        {
            if (!Enum.IsDefined((BrokerKind)broker) || await icons.GetAsync((BrokerKind)broker, ct) is not { } icon)
            {
                return Results.NotFound();
            }

            http.Response.Headers.CacheControl = "private, max-age=604800";
            return Results.File(icon.Data, icon.ContentType);
        }).RequireAuthorization();

        // Ikony instytucji z listy użytkownika (Konta i instytucje) - favicona strony o podanej domenie.
        app.MapGet("/institution-icon/{domain}", async (string domain, IBrokerIconSource icons, HttpContext http, CancellationToken ct) =>
        {
            if (await icons.GetByDomainAsync(domain, ct) is not { } icon)
            {
                return Results.NotFound();
            }

            http.Response.Headers.CacheControl = "private, max-age=604800";
            return Results.File(icon.Data, icon.ContentType);
        }).RequireAuthorization();

        // Czerwona teczka z powiadomienia: bilet wydany po poprawnych odpowiedziach na pytania, PDF zaszyfrowany tymi odpowiedziami.
        app.MapGet("/teczka/{token}/pdf", async (string token, [FromQuery(Name = "t")] string? ticket, HttpContext http, RedFolderAlertService alerts, CancellationToken ct) =>
        {
            RedFolderClient.ProtectTokenPage(http);
            RedFolderPdfFile? file;
            try
            {
                file = string.IsNullOrEmpty(ticket) ? null : await alerts.GetPdfAsync(token, ticket, RedFolderClient.Describe(http), ct);
            }
            catch (DomainException)
            {
                // Odpowiedzi poprawne, ale pliku nie ma skąd wziąć - strona to wyjaśnia, zamiast znów pokazywać pytania (wcześniej w kółko).
                return Results.Redirect($"/teczka/{Uri.EscapeDataString(token)}?niedostepna=1");
            }

            if (file is null)
            {
                return Results.Redirect($"/teczka/{Uri.EscapeDataString(token)}?wygaslo=1");
            }

            http.Response.Headers.ContentDisposition = $"inline; filename=\"{file.FileName}\"";
            return Results.Bytes(file.Content, "application/pdf");
        }).AllowAnonymous();

        app.MapGet("/export/red-folder.pdf", async ([FromQuery] Guid? owner, HttpContext http, RedFolderService redFolder, IAppClock clock, CancellationToken ct) =>
        {
            var userId = http.User.GetUserId();
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            try
            {
                var bytes = await redFolder.RenderPdfAsync(userId.Value, owner ?? userId.Value, ct);
                return Results.File(bytes, "application/pdf", $"czerwona-teczka-{clock.Today:yyyy-MM-dd}.pdf");
            }
            catch (AccessDeniedException)
            {
                return AccessDenied();
            }
        }).RequireAuthorization();

        // Zużycie mediów: liczniki, odczyty, zużycie roczne i miesięczne (dane własne użytkownika).
        // Kopia zapasowa całej instalacji albo kopia zabezpieczająca - plik przygotowany przez Ustawienia, bilet jednorazowy.
        app.MapGet("/export/kopia/{ticket}", (string ticket, HttpContext http, BackupTransfers transfers) =>
        {
            var userId = http.User.GetUserId();
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            if (transfers.Take(ticket, userId.Value) is not { } file || !File.Exists(file.Path))
            {
                return Results.Text("Link do pobrania kopii wygasł albo został już użyty - przygotuj kopię ponownie w Ustawieniach.",
                    "text/plain; charset=utf-8", statusCode: StatusCodes.Status404NotFound);
            }

            http.Response.Headers.CacheControl = "no-store";
            var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920,
                file.DeleteAfterDownload ? FileOptions.DeleteOnClose | FileOptions.Asynchronous : FileOptions.Asynchronous);
            return Results.File(stream, "application/octet-stream", file.FileName);
        }).RequireAuthorization();

        app.MapGet("/export/media.xlsx", async ([FromQuery] Guid? estate, HttpContext http, UtilityService utilities, IAppClock clock, CancellationToken ct) =>
        {
            var userId = http.User.GetUserId();
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            // Nieruchomość z adresu filtruje liczniki właściciela - cudzej nie da się podać, bo liczniki zawsze są zalogowanego użytkownika.
            var bytes = await utilities.ExportXlsxAsync(userId.Value, estate, ct);
            return Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"media-zuzycie-{clock.Today:yyyy-MM-dd}.xlsx");
        }).RequireAuthorization();

        // Eksport i raporty portfela (Opis.txt pkt 62): operacje i pozycje do CSV / Excela, roczny raport PDF, zestawienie dla księgowego.
        app.MapGet("/export/transactions.{format}", (string format, [FromQuery] int? year, [FromQuery] Guid? owner, HttpContext http, ReportService reports,
            CancellationToken ct) => Table(format) is { } table
            ? ExportAsync(http, userId => reports.ExportTransactionsAsync(userId, owner ?? userId, year, table, ct))
            : Task.FromResult(Results.NotFound())).RequireAuthorization();

        app.MapGet("/export/holdings.{format}", (string format, [FromQuery] Guid? owner, HttpContext http, ReportService reports, CancellationToken ct) =>
            Table(format) is { } table
                ? ExportAsync(http, userId => reports.ExportHoldingsAsync(userId, owner ?? userId, table, ct))
                : Task.FromResult(Results.NotFound())).RequireAuthorization();

        // Tabela przestawna: układ (także niezapisany) zostawia strona pod jednorazowym biletem.
        app.MapGet("/export/pivot/{ticket}", (string ticket, HttpContext http, PivotExportTickets tickets, ReportService reports, CancellationToken ct) =>
            http.User.GetUserId() is { } actor && tickets.Take(ticket, actor) is { } request
                ? ExportAsync(http, userId => reports.ExportPivotAsync(userId, request.OwnerId, request.Profile, ct))
                : Task.FromResult(Results.Text("Link do pobrania wygasł albo został już użyty - kliknij „Excel” w tabeli przestawnej ponownie.",
                    "text/plain; charset=utf-8", statusCode: StatusCodes.Status404NotFound))).RequireAuthorization();

        app.MapGet("/export/annual-report.pdf", ([FromQuery] int? year, [FromQuery] Guid? owner, HttpContext http, ReportService reports, IAppClock clock,
            CancellationToken ct) => ExportAsync(http, userId => reports.ExportAnnualReportAsync(userId, owner ?? userId, ReportYear(year, clock), ct))).RequireAuthorization();

        app.MapGet("/export/accountant.xlsx", ([FromQuery] int? year, [FromQuery] Guid? owner, HttpContext http, ReportService reports, IAppClock clock,
            CancellationToken ct) => ExportAsync(http, userId => reports.ExportAccountantAsync(userId, owner ?? userId, ReportYear(year, clock), ct))).RequireAuthorization();
    }

    private static TableFormat? Table(string format) => format switch
    {
        "csv" => TableFormat.Csv,
        "xlsx" => TableFormat.Xlsx,
        _ => null,
    };

    /// <summary>Rok raportu z adresu: od 1990 r. do bieżącego, bez podanego - bieżący.</summary>
    private static int ReportYear(int? year, IAppClock clock) => year is { } y && y >= 1990 && y <= clock.Today.Year ? y : clock.Today.Year;

    private static async Task<IResult> ExportAsync(HttpContext http, Func<Guid, Task<ExportedFile>> export)
    {
        if (http.User.GetUserId() is not { } userId)
        {
            return Results.Unauthorized();
        }

        try
        {
            var file = await export(userId);
            return Results.File(file.Content, file.ContentType, file.FileName);
        }
        catch (AccessDeniedException)
        {
            return AccessDenied();
        }
        catch (ProRequiredException ex)
        {
            return ProRequired(ex);
        }
    }

    // Nie Results.Forbid(): handler cookie przekierowałby zalogowanego na /login, a ten z powrotem na eksport - pętla przekierowań.
    private static IResult AccessDenied() =>
        Results.Text("Brak dostępu do tych danych - właściciel nie udostępnił ich albo cofnął udostępnienie.", "text/plain; charset=utf-8",
            statusCode: StatusCodes.Status403Forbidden);

    private static IResult ProRequired(ProRequiredException ex) =>
        Results.Text(ex.Message, "text/plain; charset=utf-8", statusCode: StatusCodes.Status402PaymentRequired);
}
