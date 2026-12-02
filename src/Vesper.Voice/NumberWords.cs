using System.Globalization;

namespace Vesper.Voice;

/// <summary>Numbers as English words ("3.5" -> three point five), for the phonemizer.</summary>
internal static class NumberWords
{
    static readonly string[] Ones =
    [
        "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve",
        "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen",
    ];

    static readonly string[] Tens = ["", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"];

    static readonly (long Value, string Name)[] Scales =
    [
        (1_000_000_000_000, "trillion"), (1_000_000_000, "billion"), (1_000_000, "million"), (1_000, "thousand"),
    ];

    /// <summary>A whole number: 1200 -> one thousand two hundred (British: "one hundred and twenty").</summary>
    public static List<string> Cardinal(long n, bool british = false)
    {
        var words = new List<string>();
        if (n < 0)
        {
            words.Add("minus");
            n = -n;
        }
        if (n == 0)
        {
            words.Add("zero");
            return words;
        }
        foreach (var (value, name) in Scales)
        {
            if (n >= value)
            {
                Below1000((int)(n / value), words, british);
                words.Add(name);
                n %= value;
            }
        }
        if (n > 0)
        {
            if (british && words.Count > 0 && n < 100)
                words.Add("and");
            Below1000((int)n, words, british);
        }
        return words;
    }

    static void Below1000(int n, List<string> words, bool british)
    {
        if (n >= 100)
        {
            words.Add(Ones[n / 100]);
            words.Add("hundred");
            n %= 100;
            if (n == 0)
                return;
            if (british)
                words.Add("and");
        }
        if (n < 20)
        {
            words.Add(Ones[n]);
            return;
        }
        words.Add(Tens[n / 10]);
        if (n % 10 != 0)
            words.Add(Ones[n % 10]);
    }

    /// <summary>1 -> first, 22 -> twenty second, 12 -> twelfth.</summary>
    public static List<string> Ordinal(long n, bool british = false)
    {
        var words = Cardinal(n, british);
        var last = words[^1];
        words[^1] = last switch
        {
            "one" => "first",
            "two" => "second",
            "three" => "third",
            "five" => "fifth",
            "eight" => "eighth",
            "nine" => "ninth",
            "twelve" => "twelfth",
            _ when last.EndsWith('y') => last[..^1] + "ieth",
            _ => last + "th",
        };
        return words;
    }

    /// <summary>The digits as written ("1,200", "3.14", "007"): cardinal with "point" and the decimals one by one;
    /// leading zeros and very long numbers digit by digit.</summary>
    public static List<string> Spoken(string digits, bool british = false)
    {
        digits = digits.Replace(",", "");
        var dot = digits.IndexOf('.');
        var whole = dot < 0 ? digits : digits[..dot];
        var words = new List<string>();
        if ((whole.Length > 1 && whole[0] == '0') || whole.Length > 15)
            words.AddRange(whole.Select(c => Ones[c - '0']));
        else if (whole.Length > 0) // ".5" is just "point five"
            words.AddRange(Cardinal(long.Parse(whole, CultureInfo.InvariantCulture), british));
        if (dot >= 0 && dot < digits.Length - 1)
        {
            words.Add("point");
            words.AddRange(digits[(dot + 1)..].Select(c => Ones[c - '0']));
        }
        return words;
    }
}
