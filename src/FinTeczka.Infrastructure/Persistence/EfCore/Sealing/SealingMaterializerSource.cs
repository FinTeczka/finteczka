using System.Linq.Expressions;
using System.Reflection;
using FinTeczka.Domain.Users;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
#pragma warning disable EF1001 // wewnętrzne API EF Core - uzasadnienie w opisie klasy
using Microsoft.EntityFrameworkCore.Query.Internal;

namespace FinTeczka.Infrastructure.Persistence.EfCore.Sealing;

/// <summary>
/// Odszyfrowanie przy odczycie: wyrażenie, które tworzy encję z <see cref="ISealedEntity"/>, kończy się wywołaniem
/// <see cref="SealingInterceptor.Open"/> (już po ustawieniu właściwości z kolumn). Encje pozostałych typów EF tworzy bez zmian.
/// <para>
/// Nie przez <c>IMaterializationInterceptor</c>: sama jego rejestracja przełącza EF na wolniejszą ścieżkę dla encji wszystkich typów (notowania,
/// kursy, walory też) - przy każdym wierszu słownik i po dwa delegaty na każdą właściwość; 6000 operacji bankowych wczytywało się 145 ms zamiast
/// 52 ms, nawet bez szyfrowania. Klasa bazowa to wewnętrzne API EF Core - zmianę po aktualizacji EF wychwycą testy odczytu zaszyfrowanych danych.
/// </para>
/// </summary>
internal sealed class SealingMaterializerSource(StructuralTypeMaterializerSourceDependencies dependencies)
    : StructuralTypeMaterializerSource(dependencies), IStructuralTypeMaterializerSource
{
    private static readonly MethodInfo OpenMethod = typeof(SealingInterceptor).GetMethod(nameof(SealingInterceptor.Open), BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Brak metody SealingInterceptor.Open.");

    // Metoda klasy bazowej nie jest wirtualna - zapytania wołają ją przez interfejs, więc tu jest jego ponowna implementacja.
    Expression IStructuralTypeMaterializerSource.CreateMaterializeExpression(StructuralTypeMaterializerSourceParameters parameters,
        Expression materializationContextExpression)
    {
        var expression = CreateMaterializeExpression(parameters, materializationContextExpression);
        return parameters.StructuralType is IEntityType entityType && entityType.GetDerivedTypesInclusive().Any(t => typeof(ISealedEntity).IsAssignableFrom(t.ClrType))
            ? Expression.Convert(Expression.Call(OpenMethod, Expression.Convert(expression, typeof(object)), materializationContextExpression), expression.Type)
            : expression;
    }
}
