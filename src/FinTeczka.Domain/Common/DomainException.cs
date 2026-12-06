namespace FinTeczka.Domain.Common;

/// <summary>Błąd reguły biznesowej - komunikat jest przeznaczony dla użytkownika (po polsku).</summary>
public class DomainException : Exception
{
    public DomainException(string message) : base(message) { }
    public DomainException(string message, Exception inner) : base(message, inner) { }
    public DomainException() { }
}
