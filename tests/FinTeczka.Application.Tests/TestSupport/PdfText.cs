using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace FinTeczka.Application.Tests.TestSupport;

/// <summary>
/// Tekst stron PDF do asercji, czytany niezależną implementacją (PdfPig): litery w kolejności rysowania, nowa linia przy zmianie wiersza tekstu,
/// spacja przy przerwie między kolumnami tabeli. Bez hasła albo ze złym hasłem plik zaszyfrowany rzuca wyjątek.
/// </summary>
public static class PdfText
{
    public static IReadOnlyList<string> Pages(byte[] pdf, string? password = null)
    {
        using var document = PdfDocument.Open(pdf, password is null ? null : new ParsingOptions { Password = password });
        return document.GetPages().Select(Text).ToList();
    }

    private static string Text(Page page)
    {
        var text = new StringBuilder();
        Letter? previous = null;
        foreach (var letter in page.Letters)
        {
            if (previous is not null)
            {
                if (Math.Abs(letter.StartBaseLine.Y - previous.StartBaseLine.Y) > 1 || letter.StartBaseLine.X < previous.EndBaseLine.X - 1)
                {
                    text.Append('\n');
                }
                else if (letter.StartBaseLine.X - previous.EndBaseLine.X > 1 && letter.Value != " " && previous.Value != " ")
                {
                    text.Append(' ');
                }
            }

            text.Append(letter.Value);
            previous = letter;
        }

        return text.ToString();
    }
}
