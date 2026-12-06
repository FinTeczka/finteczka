using System.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Import;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

/// <summary>Schematy importu użytkownika (Opis.txt pkt 49) - przykład z instrukcji dla AI.</summary>
public class ImportSchemaServiceTests
{
    private static string InstructionBlock(string language)
    {
        var markdown = ImportSchemaInstruction.Markdown;
        var start = markdown.IndexOf("```" + language + "\n", StringComparison.Ordinal) + language.Length + 4;
        return markdown[start..markdown.IndexOf("\n```", start, StringComparison.Ordinal)];
    }

    [Fact]
    public async Task Saved_schema_is_an_import_source_of_its_owner_and_a_second_import_adds_no_duplicates()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var anna = await host.RegisterAsync("anna");
        var schemas = host.Get<ImportSchemaService>();
        var import = host.Get<ImportService>();

        var schema = await schemas.SaveAsync(jan.Id, "Proszę, oto schemat:\n```json\n" + InstructionBlock("json") + "\n```");
        var error = await Assert.ThrowsAsync<DomainException>(() => schemas.SaveAsync(jan.Id, InstructionBlock("json")));
        Assert.Contains("już jest", error.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<DomainException>(() => schemas.SaveAsync(jan.Id, "{ \"format\": \"inny\" }"));

        var key = ImportSchemaService.ImporterKey(schema.Id);
        Assert.Contains(await import.GetImportersAsync(jan.Id), i => i.Key == key && i.DisplayName == "Przykładowy Dom Maklerski - historia operacji");
        Assert.DoesNotContain(await import.GetImportersAsync(anna.Id), i => i.Key == key);

        ImportFile[] files = [new("historia.csv", Encoding.UTF8.GetBytes(InstructionBlock("csv")))];
        await Assert.ThrowsAsync<DomainException>(() => import.ParseAsync(key, files, anna.Id)); // cudzy schemat
        var parsed = await import.ParseAsync(key, files, jan.Id);
        var first = await import.CommitAsync(new ImportCommitRequest { OwnerUserId = jan.Id, FileName = "historia.csv", Parsed = parsed, ResolveInstrumentsOnline = false });
        Assert.Equal((6, 1), (first.Imported, first.CreatedAccounts));

        var account = Assert.Single(await host.Get<IBrokerAccountRepository>().GetByOwnerAsync(jan.Id));
        Assert.Equal("Przykładowy Dom Maklerski", account.Name);
        var stored = await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]);
        Assert.Equal(5_000m, stored.Single(t => t.Type == TransactionType.Deposit).GrossAmount);
        Assert.Equal((10m, 62.5m, 3m), stored.Where(t => t.Type == TransactionType.Buy).Select(t => (t.Quantity, t.Price, t.Fee)).Single());

        var again = await import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = jan.Id, FileName = "historia.csv", Parsed = await import.ParseAsync(key, files, jan.Id), ResolveInstrumentsOnline = false,
            AccountMapping = new Dictionary<string, Guid?> { ["sch-account"] = account.Id },
        });
        Assert.Equal((0, 6), (again.Imported, again.SkippedDuplicates));

        // Edycja zachowuje identyfikator (te same operacje dalej są duplikatami), usunięcie zdejmuje źródło importu - operacje zostają.
        var renamed = await schemas.SaveAsync(jan.Id, InstructionBlock("json").Replace("\"name\": \"Przykładowy Dom Maklerski - historia operacji\"",
            "\"name\": \"Mój DM\"", StringComparison.Ordinal), schema.Id);
        Assert.Equal((schema.Id, "Mój DM"), (renamed.Id, renamed.Name));
        await schemas.DeleteAsync(jan.Id, schema.Id);
        Assert.DoesNotContain(await import.GetImportersAsync(jan.Id), i => i.Key == key);
        Assert.Equal(6, (await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id])).Count);
    }

    [Fact]
    public async Task Operation_saved_under_the_id_of_an_older_version_is_replaced_by_the_one_read_now()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var import = host.Get<ImportService>();
        var key = ImportSchemaService.ImporterKey((await host.Get<ImportSchemaService>().SaveAsync(jan.Id, InstructionBlock("json"))).Id);
        ImportFile[] files = [new("historia.csv", Encoding.UTF8.GetBytes(InstructionBlock("csv")))];

        // Zapis starszej wersji: wpłata odczytana jako 1 zł (przecinek tysięcy jako dziesiętny) pod innym identyfikatorem.
        var old = await import.ParseAsync(key, files, jan.Id);
        var deposit = old.Transactions.FindIndex(t => t.Type == TransactionType.Deposit);
        old.Transactions[deposit] = old.Transactions[deposit] with { ExternalId = "sch:dawny", GrossAmount = 1m };
        await import.CommitAsync(new ImportCommitRequest { OwnerUserId = jan.Id, FileName = "historia.csv", Parsed = old, ResolveInstrumentsOnline = false });
        var account = Assert.Single(await host.Get<IBrokerAccountRepository>().GetByOwnerAsync(jan.Id));

        // Ten sam wiersz odczytany teraz - z identyfikatorem starszej wersji w LegacyIds: zastępuje zapisaną operację, a nie dochodzi obok niej.
        var now = await import.ParseAsync(key, files, jan.Id);
        now.Transactions[deposit] = now.Transactions[deposit] with { LegacyIds = ["sch:dawny"] };
        var result = await import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = jan.Id, FileName = "historia.csv", Parsed = now, ResolveInstrumentsOnline = false,
            AccountMapping = new Dictionary<string, Guid?> { ["sch-account"] = account.Id },
        });

        Assert.Equal((1, 5), (result.Imported, result.SkippedDuplicates));
        Assert.Contains(result.Warnings, w => w.Contains("czyta 1 operacji z pliku inaczej", StringComparison.Ordinal));
        var stored = await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]);
        Assert.Equal(5_000m, stored.Single(t => t.Type == TransactionType.Deposit).GrossAmount);
        Assert.Equal(6, stored.Count);
    }

    [Fact]
    public async Task File_matching_two_schemas_is_recognized_as_both_for_the_user_to_choose()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var schemas = host.Get<ImportSchemaService>();
        ImportFile[] files = [new("historia.csv", Encoding.UTF8.GetBytes(InstructionBlock("csv")))];

        var first = await schemas.SaveAsync(jan.Id, InstructionBlock("json"));
        var single = await host.Import.RecognizeAsync(files, jan.Id);
        Assert.Equal(ImportSchemaService.ImporterKey(first.Id), Assert.Single(single.Candidates).Importer.Key);

        // Drugi dostawca z tym samym formatem pliku - rozpoznanie nie zgaduje, podpowiada oba.
        var second = await schemas.SaveAsync(jan.Id, InstructionBlock("json").Replace("\"name\": \"Przykładowy Dom Maklerski - historia operacji\"",
            "\"name\": \"Inny dom maklerski\"", StringComparison.Ordinal));
        var both = await host.Import.RecognizeAsync(files, jan.Id);
        Assert.Equal(new[] { first.Id, second.Id }.Order(), both.Candidates.Select(c => ImportSchemaService.SchemaId(c.Importer.Key)!.Value).Order());
        Assert.All(both.Candidates, c => Assert.Equal(6, c.Parsed.Transactions.Count));

        // Schematy innego użytkownika nie są jego formatami.
        var anna = await host.RegisterAsync("anna");
        Assert.Empty((await host.Import.RecognizeAsync(files, anna.Id)).Candidates);
    }

    [Fact]
    public async Task Unreadable_saved_schemas_are_shown_as_none_but_are_not_overwritten()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var schemas = host.Get<ImportSchemaService>();
        await host.Get<SettingsService>().SetUserSettingAsync(jan.Id, FinTeczka.Domain.Settings.SettingKeys.ImportSchemas, "[{\"Id\": \"nie-guid\"}]");

        Assert.Empty(await schemas.GetAsync(jan.Id));
        await Assert.ThrowsAsync<DomainException>(() => schemas.SaveAsync(jan.Id, InstructionBlock("json")));
        await Assert.ThrowsAsync<DomainException>(() => schemas.DeleteAsync(jan.Id, Guid.NewGuid()));
        Assert.Equal("[{\"Id\": \"nie-guid\"}]", await host.Get<SettingsService>().GetUserSettingAsync(jan.Id, FinTeczka.Domain.Settings.SettingKeys.ImportSchemas));
    }

    [Fact]
    public async Task Demo_account_cannot_save_schemas()
    {
        using var host = new TestHost();
        var demo = await host.RegisterAsync("pokaz");
        await host.Get<IUserRepository>().PatchAsync(demo.Id, u => u.IsDemo = true);

        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Get<ImportSchemaService>().SaveAsync(demo.Id, InstructionBlock("json")));
        Assert.Empty(await host.Get<ImportSchemaService>().GetAsync(demo.Id));
    }
}
