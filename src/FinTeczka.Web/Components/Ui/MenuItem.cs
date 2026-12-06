namespace FinTeczka.Web.Components.Ui;

/// <summary>Pozycja menu przycisku (<see cref="MenuButton"/>): tekst i nazwa ikony kreślarskiej (Shared/Icon.razor).</summary>
public sealed record MenuItem(string Text, string? Icon = null);

/// <summary>Zakres dat z <see cref="DateRangeField"/>: początek i koniec (null - bez ograniczenia z tej strony).</summary>
public sealed record DateRangeValue(DateTime? Start, DateTime? End);
