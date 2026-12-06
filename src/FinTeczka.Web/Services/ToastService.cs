namespace FinTeczka.Web.Services;

public enum ToastKind
{
    Success,
    Info,
    Warning,
    Error,
}

public sealed record ToastMessage(string Title, string Content, ToastKind Kind);

/// <summary>Powiadomienia (Components/Ui/ToastHost w układzie strony).</summary>
public sealed class ToastService
{
    public event Action<ToastMessage>? Shown;

    public void Success(string content, string title = "Gotowe") => Shown?.Invoke(new ToastMessage(title, content, ToastKind.Success));
    public void Info(string content, string title = "Informacja") => Shown?.Invoke(new ToastMessage(title, content, ToastKind.Info));
    public void Warning(string content, string title = "Uwaga") => Shown?.Invoke(new ToastMessage(title, content, ToastKind.Warning));
    public void Error(string content, string title = "Błąd") => Shown?.Invoke(new ToastMessage(title, content, ToastKind.Error));
}
