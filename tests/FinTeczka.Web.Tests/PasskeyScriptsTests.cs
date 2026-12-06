using FinTeczka.Application.Security;
using FinTeczka.Web.Services;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;

namespace FinTeczka.Web.Tests;

/// <summary>
/// Wywołania passkeys.js z Ustawień: dodanie telefonu kodem QR (dwie ceremonie WebAuthn) trwa minutami - wynik dociera długo po domyślnej
/// minucie wywołań JS z Blazora, a dopiero cisza przez cały limit kończy się wynikiem z opisem zamiast wyjątku (wcześniej ekran błędu
/// i kody zapasowe, które przepadały bez śladu).
/// </summary>
public sealed class PasskeyScriptsTests
{
    [Fact]
    public async Task Adding_a_phone_by_qr_code_may_take_minutes_and_only_the_long_timeout_ends_it_with_a_readable_result()
    {
        var time = new FakeTimeProvider();
        var browser = new SlowBrowser();
        var adding = PasskeyScripts.RegisterAsync(browser, time, "Telefon", "Haslo-1234");
        time.Advance(TimeSpan.FromMinutes(3)); // domyślny limit wywołań JS (minuta) dawno minął
        Assert.False(adding.IsCompleted);
        browser.Respond(new PasskeyJsResult(Guid.NewGuid(), true, true, null, ["ABCDE-FGHJK"], null));

        var added = await adding;

        Assert.Equal(["ABCDE-FGHJK"], added.BackupCodes);
        Assert.False(added.TimedOut);
        var (identifier, args) = Assert.Single(browser.Calls);
        Assert.Equal("finteczkaPasskeys.register", identifier);
        Assert.Equal(new object?[] { "Telefon", "Haslo-1234" }, args);

        // Przeglądarka milczy przez cały limit (np. zostawiony kod QR) - wynik z opisem zamiast wyjątku i ekranu błędu.
        var silent = new SlowBrowser();
        var enabling = PasskeyScripts.EnablePrfAsync(silent, time, Guid.NewGuid(), "Haslo-1234");
        time.Advance(PasskeyScripts.Timeout - TimeSpan.FromSeconds(1));
        Assert.False(enabling.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));

        var timedOut = await enabling;

        Assert.True(timedOut.TimedOut);
        Assert.Contains("odśwież stronę", timedOut.Error, StringComparison.Ordinal);
        Assert.Equal("finteczkaPasskeys.enablePrf", Assert.Single(silent.Calls).Identifier);
    }

    [Fact]
    public void Backup_codes_may_be_lost_only_when_the_server_issued_new_ones_and_the_browser_result_did_not_arrive()
    {
        var shown = new PasskeyJsResult(Guid.NewGuid(), false, false, null, ["ABCDE-FGHJK"], null);
        var failed = new PasskeyJsResult(null, false, false, null, null, "Anulowano albo urządzenie nie potwierdziło passkeya.");
        var timedOut = new PasskeyJsResult(null, false, false, null, null, "Przeglądarka nie oddała wyniku.", TimedOut: true);
        var off = Status(totp: false, codes: 0, passkeys: 0);
        var onePasskey = Status(totp: false, codes: 10, passkeys: 1);

        Assert.False(PasskeyScripts.BackupCodesMayBeLost(off, shown, onePasskey)); // pokazane od razu
        Assert.False(PasskeyScripts.BackupCodesMayBeLost(off, failed, off)); // nic nie dodano
        Assert.True(PasskeyScripts.BackupCodesMayBeLost(off, failed, onePasskey)); // błąd po zapisaniu passkeya - kody są już na serwerze
        Assert.True(PasskeyScripts.BackupCodesMayBeLost(off, timedOut, off)); // ceremonia mogła się jeszcze skończyć

        // Ponowne włączenie przy kodach zostawionych sprzed wyłączenia (np. przy zamkniętym sejfie): serwer i tak wydaje nowe, a stare przestają działać.
        var offWithOldCodes = Status(totp: false, codes: 7, passkeys: 0);
        Assert.True(PasskeyScripts.BackupCodesMayBeLost(offWithOldCodes, failed, onePasskey));
        Assert.True(PasskeyScripts.BackupCodesMayBeLost(offWithOldCodes, timedOut, offWithOldCodes));
        Assert.False(PasskeyScripts.BackupCodesMayBeLost(offWithOldCodes, failed, offWithOldCodes)); // nic nie dodano

        // Drugi składnik był już włączony z kodami - serwer nowych nie wydaje, zostają dotychczasowe.
        var totpWithCodes = Status(totp: true, codes: 7, passkeys: 0);
        Assert.False(PasskeyScripts.BackupCodesMayBeLost(totpWithCodes, timedOut, totpWithCodes));
        Assert.False(PasskeyScripts.BackupCodesMayBeLost(onePasskey, failed, Status(totp: false, codes: 10, passkeys: 2)));
    }

    private static TwoFactorStatus Status(bool totp, int codes, int passkeys)
    {
        var added = new DateTime(2026, 11, 8, 12, 0, 0, DateTimeKind.Utc);
        return new TwoFactorStatus(totp, totp ? added : null, codes,
            Enumerable.Range(1, passkeys).Select(i => new PasskeyView(Guid.NewGuid(), $"Passkey {i}", added, null, false, false)).ToList());
    }

    /// <summary>Przeglądarka z passkeys.js odpowiadająca wtedy, kiedy test zechce; wywołanie bez własnego limitu czasu to błąd.</summary>
    private sealed class SlowBrowser : IJSRuntime
    {
        private readonly TaskCompletionSource<object?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<(string Identifier, object?[]? Args)> Calls { get; } = [];

        public void Respond(object? result) => _result.TrySetResult(result);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            throw new InvalidOperationException("Wywołanie bez własnego limitu czasu - Blazor przerwałby je po minucie.");

        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add((identifier, args));
            return (TValue)(await _result.Task.WaitAsync(cancellationToken))!;
        }
    }
}
