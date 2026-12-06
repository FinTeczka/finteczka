using FinTeczka.Domain.RedFolder;

namespace FinTeczka.Domain.Tests;

public class RedFolderAnswersTests
{
    [Theory]
    [InlineData("Kraków", "krakow")]
    [InlineData(" ŁÓDŹ ", "lodz")]
    [InlineData("Żółć!", "zolc")]
    [InlineData("O'Neil", "oneil")]
    [InlineData("1984", "1984")]
    public void Answers_are_compared_without_case_polish_letters_and_punctuation(string answer, string normalized) =>
        Assert.Equal(normalized, RedFolderAnswers.Normalize(answer));

    [Theory]
    [InlineData("Burek", true)]
    [InlineData("  zielony  ", true)]
    [InlineData("Nowy Sącz", false)]
    [InlineData("a", false)]
    [InlineData("--", false)]
    [InlineData("", false)]
    public void An_answer_is_a_single_word_of_at_least_two_letters(string answer, bool valid) =>
        Assert.Equal(valid, RedFolderAnswers.IsSingleWord(answer));

    [Fact]
    public void Pdf_password_is_the_answers_one_after_another() =>
        Assert.Equal("burekkrakowzielony", RedFolderAnswers.Password(["Burek", "Kraków", "ZIELONY"]));
}
