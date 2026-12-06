using System.Buffers;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Ai;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Estates;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Domain.Tax;
using FinTeczka.Domain.Transactions;
using FinTeczka.Domain.Users;
using FinTeczka.Domain.Utilities;
using FinTeczka.Domain.Valuation;

namespace FinTeczka.Infrastructure.Persistence.EfCore.Sealing;

/// <summary>Wrażliwa właściwość encji: zapisywana w pakiecie, a w swojej kolumnie jako wartość neutralna.</summary>
internal sealed class SealedProperty(PropertyInfo property)
{
    public string Name { get; } = property.Name;
    public Type Type { get; } = property.PropertyType;

    /// <summary>Wartość w kolumnie zaszyfrowanego wiersza: null dla typów dopuszczających null, pusty tekst albo zero dla pozostałych.</summary>
    public object? Neutral { get; } = property.PropertyType == typeof(string)
        ? new NullabilityInfoContext().Create(property).WriteState == NullabilityState.Nullable ? null : string.Empty
        : property.PropertyType.IsValueType && Nullable.GetUnderlyingType(property.PropertyType) is null ? Activator.CreateInstance(property.PropertyType) : null;

    public object? Get(object entity) => property.GetValue(entity);
    public void Set(object entity, object? value) => property.SetValue(entity, value);
}

/// <summary>Encja z zaszyfrowanym pakietem pól: nazwa do AAD (stała mimo zmian w kodzie), obszar kluczy, właściciel i wrażliwe właściwości.</summary>
internal sealed record SealedEntitySpec
{
    public required Type ClrType { get; init; }
    public required string Name { get; init; }
    /// <summary>Obszar kluczy encji - dla <see cref="KeyArea.Server"/> szyfruje serwer, dla pozostałych właściciel (<see cref="SealedDataMigrator"/>).</summary>
    public required KeyArea Area { get; init; }
    /// <summary>Obszar zależny od treści wiersza (ustawienia użytkownika - <see cref="SettingKeys.AreaOf"/>); null - <see cref="Area"/>.</summary>
    public Func<object, KeyArea>? RowArea { get; init; }
    /// <summary>Właściwość z identyfikatorem właściciela (do zapytań przy pierwszym szyfrowaniu).</summary>
    public required string OwnerProperty { get; init; }
    public required Func<object, Guid> Owner { get; init; }
    public required Func<object, Guid> Id { get; init; }
    public required IReadOnlyList<SealedProperty> Properties { get; init; }

    /// <summary>Obszar kluczy do zapisu wiersza (odczyt szuka klucza po identyfikatorze z nagłówka pakietu).</summary>
    public KeyArea AreaOf(object entity) => RowArea?.Invoke(entity) ?? Area;

    /// <summary>AAD pakietu: encja, wiersz i właściciel - pakiet przeniesiony do innego wiersza albo innego właściciela się nie otworzy.</summary>
    public byte[] Aad(object entity) => Encoding.UTF8.GetBytes($"{Name}|{Id(entity):N}|{Owner(entity):N}");

    /// <summary>Wrażliwe pola jako JSON - kwoty zapisane tekstem (dokładnie, bez zaokrągleń liczb zmiennoprzecinkowych).</summary>
    public byte[] Serialize(object entity)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in Properties)
            {
                switch (property.Get(entity))
                {
                    case null:
                        writer.WriteNull(property.Name);
                        break;
                    case string text:
                        writer.WriteString(property.Name, text);
                        break;
                    case decimal number:
                        writer.WriteString(property.Name, number.ToString(CultureInfo.InvariantCulture));
                        break;
                    case var other:
                        throw new NotSupportedException($"Typ {other.GetType().Name} właściwości {Name}.{property.Name} nie jest obsługiwany w pakiecie.");
                }
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Wartości z pakietu do encji. Właściwość, której pakiet nie zna (dodana w nowszej wersji), zostaje z wartością z kolumny.</summary>
    public void Apply(object entity, byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        foreach (var property in Properties)
        {
            if (!document.RootElement.TryGetProperty(property.Name, out var value))
            {
                continue;
            }

            property.Set(entity, value.ValueKind == JsonValueKind.Null ? null : (Nullable.GetUnderlyingType(property.Type) ?? property.Type) switch
            {
                var t when t == typeof(string) => value.GetString(),
                var t when t == typeof(decimal) => decimal.Parse(value.GetString()!, NumberStyles.Number, CultureInfo.InvariantCulture),
                var t => throw new NotSupportedException($"Typ {t.Name} właściwości {Name}.{property.Name} nie jest obsługiwany w pakiecie."),
            });
        }
    }
}

/// <summary>
/// Encje z zaszyfrowanymi polami (docs/szyfrowanie-danych.md, punkt 9). Kolejne obszary dochodziły krokami: media, adresy e-mail i nazwy
/// użytkowników, czerwona teczka, wydatki, portfel, ustawienia. Wiersze zapisane przed włączeniem szyfrowania zostają jawne do pierwszego
/// otwarcia kluczy właściciela (<see cref="SealedDataMigrator"/>).
/// </summary>
internal static class SealedEntities
{
    public static readonly IReadOnlyDictionary<Type, SealedEntitySpec> All = new[]
    {
        Spec<User>("User", KeyArea.Server, nameof(User.Id), u => u.Id, nameof(User.DisplayName), nameof(User.Email), nameof(User.TotpSecret), nameof(User.BackupCodes)),
        Spec<UserPasskey>("UserPasskey", KeyArea.Server, nameof(UserPasskey.UserId), p => p.UserId, nameof(UserPasskey.Name)),
        Spec<UtilityMeter>("UtilityMeter", KeyArea.Media, nameof(UtilityMeter.OwnerUserId), m => m.OwnerUserId, nameof(UtilityMeter.Name)),
        Spec<UtilityReading>("UtilityReading", KeyArea.Media, nameof(UtilityReading.OwnerUserId), r => r.OwnerUserId,
            nameof(UtilityReading.Value), nameof(UtilityReading.NewMeterValue), nameof(UtilityReading.Note)),

        // Nieruchomości (z licznikami mediów jako częścią) - kluczem mediów; jawne zostają rodzaje, daty i odstępy przeglądów.
        Spec<Estate>("Estate", KeyArea.Media, nameof(Estate.OwnerUserId), e => e.OwnerUserId,
            nameof(Estate.Name), nameof(Estate.Address), nameof(Estate.LandRegistryNumber), nameof(Estate.PlotNumber), nameof(Estate.Area),
            nameof(Estate.PlotArea), nameof(Estate.PurchasePrice), nameof(Estate.EstimatedValue), nameof(Estate.Notes)),
        Spec<EstateInspection>("EstateInspection", KeyArea.Media, nameof(EstateInspection.OwnerUserId), i => i.OwnerUserId,
            nameof(EstateInspection.Title), nameof(EstateInspection.Performer), nameof(EstateInspection.Cost), nameof(EstateInspection.Note)),
        Spec<EstateInsurance>("EstateInsurance", KeyArea.Media, nameof(EstateInsurance.OwnerUserId), i => i.OwnerUserId,
            nameof(EstateInsurance.Insurer), nameof(EstateInsurance.PolicyNumber), nameof(EstateInsurance.Scope), nameof(EstateInsurance.Premium),
            nameof(EstateInsurance.SumInsured), nameof(EstateInsurance.Note)),
        Spec<EstateEntry>("EstateEntry", KeyArea.Media, nameof(EstateEntry.OwnerUserId), e => e.OwnerUserId, nameof(EstateEntry.Amount), nameof(EstateEntry.Note)),

        // Czerwona teczka: treść - kluczem teczki właściciela; to, co serwer wysyła bez właściciela - kluczem serwera.
        // Nowa encja obszaru Server wymaga obsługi w SealedDataMigrator.ResetServerAreaAsync (utrata klucza serwera).
        Spec<RedFolderEntry>("RedFolderEntry", KeyArea.RedFolder, nameof(RedFolderEntry.OwnerUserId), e => e.OwnerUserId,
            nameof(RedFolderEntry.Title), nameof(RedFolderEntry.Institution), nameof(RedFolderEntry.Identifier), nameof(RedFolderEntry.Amount),
            nameof(RedFolderEntry.ContactPerson), nameof(RedFolderEntry.Phone), nameof(RedFolderEntry.Email), nameof(RedFolderEntry.Website),
            nameof(RedFolderEntry.Location), nameof(RedFolderEntry.Beneficiaries), nameof(RedFolderEntry.Notes), nameof(RedFolderEntry.Deposits),
            nameof(RedFolderEntry.AmountAsOf), nameof(RedFolderEntry.Facts)),
        Spec<RedFolderAlert>("RedFolderAlert", KeyArea.Server, nameof(RedFolderAlert.OwnerUserId), a => a.OwnerUserId, nameof(RedFolderAlert.Message)),
        Spec<RedFolderRecipient>("RedFolderRecipient", KeyArea.Server, nameof(RedFolderRecipient.OwnerUserId), r => r.OwnerUserId,
            nameof(RedFolderRecipient.Name), nameof(RedFolderRecipient.Email), nameof(RedFolderRecipient.Question1), nameof(RedFolderRecipient.Question2),
            nameof(RedFolderRecipient.Question3)),
        Spec<RedFolderAlertEvent>("RedFolderAlertEvent", KeyArea.Server, nameof(RedFolderAlertEvent.OwnerUserId), e => e.OwnerUserId,
            nameof(RedFolderAlertEvent.Detail)),
        Spec<RedFolderPreparedPdf>("RedFolderPreparedPdf", KeyArea.Server, nameof(RedFolderPreparedPdf.OwnerUserId), d => d.OwnerUserId, nameof(RedFolderPreparedPdf.Pdf)),
        Spec<RedFolderTestPdf>("RedFolderTestPdf", KeyArea.Server, nameof(RedFolderTestPdf.OwnerUserId), d => d.OwnerUserId, nameof(RedFolderTestPdf.Pdf)),

        // Wydatki - kluczem wydatków właściciela; duplikaty importu i reguły porównuje się w pamięci po odszyfrowaniu.
        Spec<BankAccount>("BankAccount", KeyArea.Expenses, nameof(BankAccount.OwnerUserId), a => a.OwnerUserId,
            nameof(BankAccount.Name), nameof(BankAccount.BankName), nameof(BankAccount.AccountNumber), nameof(BankAccount.SourceKey),
            nameof(BankAccount.ImportLayoutJson), nameof(BankAccount.DeletedExternalIds)),
        Spec<BankTransaction>("BankTransaction", KeyArea.Expenses, nameof(BankTransaction.OwnerUserId), t => t.OwnerUserId,
            nameof(BankTransaction.Amount), nameof(BankTransaction.AmountPln), nameof(BankTransaction.Description), nameof(BankTransaction.Counterparty),
            nameof(BankTransaction.CounterpartyAccount), nameof(BankTransaction.Category), nameof(BankTransaction.CategoryKey),
            nameof(BankTransaction.CoveredAmount), nameof(BankTransaction.Note), nameof(BankTransaction.RefundedAmount), nameof(BankTransaction.ExternalId)),
        Spec<BankRule>("BankRule", KeyArea.Expenses, nameof(BankRule.OwnerUserId), r => r.OwnerUserId, nameof(BankRule.Pattern), nameof(BankRule.Label)),
        Spec<BankCategory>("BankCategory", KeyArea.Expenses, nameof(BankCategory.OwnerUserId), c => c.OwnerUserId, nameof(BankCategory.Name)),
        Spec<BankCategoryRule>("BankCategoryRule", KeyArea.Expenses, nameof(BankCategoryRule.OwnerUserId), r => r.OwnerUserId,
            nameof(BankCategoryRule.Pattern), nameof(BankCategoryRule.CategoryKey)),
        Spec<BankImportBatch>("BankImportBatch", KeyArea.Expenses, nameof(BankImportBatch.OwnerUserId), b => b.OwnerUserId, nameof(BankImportBatch.FileName)),

        // Portfel - kluczem portfela właściciela (odbiorcy udostępnienia dostają ten klucz zawinięty ECDH). Jawne zostają typ i data operacji,
        // walor i waluty - z nich korzystają zadania w tle (historia notowań, kursy walut).
        Spec<BrokerAccount>("BrokerAccount", KeyArea.Portfolio, nameof(BrokerAccount.OwnerUserId), a => a.OwnerUserId,
            nameof(BrokerAccount.Name), nameof(BrokerAccount.AccountNumber), nameof(BrokerAccount.Description), nameof(BrokerAccount.InstitutionContact),
            nameof(BrokerAccount.InstitutionName), nameof(BrokerAccount.Beneficiaries)),
        Spec<Transaction>("Transaction", KeyArea.Portfolio, nameof(Transaction.OwnerUserId), t => t.OwnerUserId,
            nameof(Transaction.Quantity), nameof(Transaction.Price), nameof(Transaction.FxRate), nameof(Transaction.GrossAmount), nameof(Transaction.Fee),
            nameof(Transaction.Tax), nameof(Transaction.CounterAmount), nameof(Transaction.Note), nameof(Transaction.ExternalId), nameof(Transaction.LotKey),
            nameof(Transaction.HolderLabel)),
        Spec<Institution>("Institution", KeyArea.Portfolio, nameof(Institution.OwnerUserId), i => i.OwnerUserId,
            nameof(Institution.Name), nameof(Institution.Contact), nameof(Institution.Website), nameof(Institution.Note)),
        Spec<ImportBatch>("ImportBatch", KeyArea.Portfolio, nameof(ImportBatch.OwnerUserId), b => b.OwnerUserId,
            nameof(ImportBatch.FileName), nameof(ImportBatch.ReplacedTransactions)),
        Spec<TaxLoss>("TaxLoss", KeyArea.Portfolio, nameof(TaxLoss.OwnerUserId), l => l.OwnerUserId,
            nameof(TaxLoss.Amount), nameof(TaxLoss.AlreadyDeducted), nameof(TaxLoss.DeductionsByYear), nameof(TaxLoss.Note)),
        Spec<CashAccount>("CashAccount", KeyArea.Portfolio, nameof(CashAccount.OwnerUserId), c => c.OwnerUserId, nameof(CashAccount.Name)),
        Spec<SecuritiesAccount>("SecuritiesAccount", KeyArea.Portfolio, nameof(SecuritiesAccount.OwnerUserId), a => a.OwnerUserId, nameof(SecuritiesAccount.Name)),

        // Ustawienia użytkownika - kluczem obszaru, którego dotyczą (wydatki do zasady 4% i stawki PIT kluczem portfela - widzi je odbiorca
        // udostępnienia); założenia do ceny docelowej - kluczem profilu (każdy ma własne, nie są udostępniane).
        Spec<UserSetting>("UserSetting", KeyArea.Profile, nameof(UserSetting.OwnerUserId), u => u.OwnerUserId, nameof(UserSetting.Value))
            with { RowArea = e => SettingKeys.AreaOf(((UserSetting)e).Key) },
        Spec<TargetPriceAssumption>("TargetPriceAssumption", KeyArea.Profile, nameof(TargetPriceAssumption.UserId), a => a.UserId,
            nameof(TargetPriceAssumption.Eps), nameof(TargetPriceAssumption.RevenuePerShare), nameof(TargetPriceAssumption.PeMedian),
            nameof(TargetPriceAssumption.PeHigh), nameof(TargetPriceAssumption.PeLow), nameof(TargetPriceAssumption.PsMedian), nameof(TargetPriceAssumption.PsHigh)),
        // Analizy walorów przez AI - pytanie i odpowiedź kluczem profilu (walor, data, dostawca i model jawne - do listy historii).
        Spec<AiAnalysis>("AiAnalysis", KeyArea.Profile, nameof(AiAnalysis.OwnerUserId), a => a.OwnerUserId,
            nameof(AiAnalysis.Question), nameof(AiAnalysis.Answer)),
    }.ToDictionary(s => s.ClrType);

    private static SealedEntitySpec Spec<T>(string name, KeyArea area, string ownerProperty, Func<T, Guid> owner, params string[] properties)
        where T : Domain.Common.Entity, ISealedEntity => new()
    {
        ClrType = typeof(T),
        Name = name,
        Area = area,
        OwnerProperty = ownerProperty,
        Owner = e => owner((T)e),
        Id = e => ((T)e).Id,
        Properties = properties.Select(p => new SealedProperty(typeof(T).GetProperty(p)
            ?? throw new InvalidOperationException($"Encja {typeof(T).Name} nie ma właściwości {p}."))).ToList(),
    };
}
