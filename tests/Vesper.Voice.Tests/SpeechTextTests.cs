namespace Vesper.Voice.Tests;

/// <summary>Speakable and Speed must say exactly what earlier versions said (the expected values were captured from
/// the Python implementation on the same inputs).</summary>
public class SpeechTextTests
{
    [Theory]
    [InlineData("**Bold** and `code` see https://example.com/x?y=1 now", "Bold and code see now")]
    [InlineData("# Heading\n> quote\n\n- item_one", "Heading quote - itemone")]
    [InlineData("Drone at 450 m/s, 3km out", "Drone at 450 meters per second, 3 kilometers out")]
    [InlineData("Bkm and  spaces\t\there ", "B kilometers and spaces here")]
    [InlineData("", "")]
    [InlineData("***", "")]
    [InlineData("`a` `b`", "a b")]
    [InlineData("snake_case_name > other", "snakecasename other")]
    [InlineData("go to http://a.b", "go to")]
    [InlineData("Speed  m/s", "Speed meters per second")]
    [InlineData("km", "kilometers")]
    public void Speakable_matches_python(string text, string expected) =>
        Assert.Equal(expected, SpeechText.Speakable(text));

    [Theory]
    [InlineData("+8%", 1.08)]
    [InlineData("-50%", 0.5)]
    [InlineData("+100%", 2.0)]
    [InlineData("+150%", 2.0)]
    [InlineData("-80%", 0.5)]
    [InlineData("", 1.0)]
    [InlineData(null, 1.0)]
    [InlineData("fast", 1.0)]
    [InlineData(" +8 % ", 1.08)]
    [InlineData("8%", 1.08)]
    [InlineData("+8.5%", 1.085)]
    [InlineData("+0%", 1.0)]
    [InlineData("-0%", 1.0)]
    [InlineData("8", 1.0)]
    [InlineData("+8%%", 1.0)]
    public void Speed_matches_python(string? rate, double expected) =>
        Assert.Equal(expected, SpeechText.Speed(rate), 5);
}

public class NumberWordsTests
{
    [Theory]
    [InlineData(0, "zero")]
    [InlineData(7, "seven")]
    [InlineData(13, "thirteen")]
    [InlineData(20, "twenty")]
    [InlineData(21, "twenty one")]
    [InlineData(100, "one hundred")]
    [InlineData(105, "one hundred five")]
    [InlineData(1200, "one thousand two hundred")]
    [InlineData(1_000_000, "one million")]
    [InlineData(2_500_017, "two million five hundred thousand seventeen")]
    [InlineData(-5, "minus five")]
    public void Cardinal(long n, string expected) => Assert.Equal(expected, string.Join(' ', NumberWords.Cardinal(n)));

    [Theory]
    [InlineData(105, "one hundred and five")]
    [InlineData(1005, "one thousand and five")]
    [InlineData(1250, "one thousand two hundred and fifty")]
    public void Cardinal_british(long n, string expected) =>
        Assert.Equal(expected, string.Join(' ', NumberWords.Cardinal(n, british: true)));

    [Theory]
    [InlineData(1, "first")]
    [InlineData(2, "second")]
    [InlineData(3, "third")]
    [InlineData(12, "twelfth")]
    [InlineData(20, "twentieth")]
    [InlineData(22, "twenty second")]
    [InlineData(105, "one hundred fifth")]
    public void Ordinal(long n, string expected) => Assert.Equal(expected, string.Join(' ', NumberWords.Ordinal(n)));

    [Theory]
    [InlineData("3.14", "three point one four")]
    [InlineData("1,200", "one thousand two hundred")]
    [InlineData("007", "zero zero seven")]
    [InlineData(".5", "point five")]
    [InlineData("0.25", "zero point two five")]
    [InlineData("12345678901234567", "one two three four five six seven eight nine zero one two three four five six seven")]
    public void Spoken(string digits, string expected) =>
        Assert.Equal(expected, string.Join(' ', NumberWords.Spoken(digits)));
}
