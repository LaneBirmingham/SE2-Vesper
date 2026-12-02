namespace Vesper.Voice.Tests;

/// <summary>The phonemizer on a small hand-made lexicon (misaki phonemes), so every rule is checked exactly.</summary>
public class PhonemizerTests
{
    static readonly Dictionary<string, string> Lexicon = new()
    {
        ["drone"] = "dɹˈOn", ["the"] = "ði", ["a"] = "A", ["an"] = "æn", ["asteroid"] = "ˈæstəɹˌYd",
        ["kilometer"] = "kəlˈɑməɾəɹ", ["one"] = "wˈʌn", ["two"] = "tˈu", ["three"] = "θɹˈi", ["four"] = "fˈɔɹ",
        ["five"] = "fˈIv", ["twelve"] = "twˈɛlv", ["point"] = "pˈYnt", ["percent"] = "pəɹsˈɛnt",
        ["hundred"] = "hˈʌndɹəd", ["thousand"] = "θˈWzᵊnd", ["minus"] = "mˈInəs", ["first"] = "fˈɜɹst",
        ["meter"] = "mˈiɾəɹ", ["second"] = "sˈɛkənd", ["per"] = "pɜɹ", ["minute"] = "mˈɪnət",
        ["vesper"] = "vˈɛspəɹ", ["storm"] = "stˈɔɹm", ["breaker"] = "bɹˈAkəɹ", ["fly"] = "flˈI", ["box"] = "bˈɑks",
        ["jump"] = "ʤˈʌmp", ["land"] = "lˈænd", ["wait"] = "wˈAt", ["stop"] = "stˈɑp", ["dock"] = "dˈɑk",
        ["it"] = "ɪt", ["is"] = "ɪz", ["to"] = "tu", ["out"] = "ˈWt", ["and"] = "ænd", ["l"] = "ˈɛl", ["c"] = "sˈi", ["d"] = "dˈi",
        ["m"] = "ˈɛm", ["k"] = "kˈA", ["x"] = "ˈɛks", ["r"] = "ˈɑɹ", ["times"] = "tˈImz", ["degrees"] = "dəɡɹˈiz",
    };

    static Phonemizer Us() => new(Lexicon, british: false);

    static string Say(string text, Phonemizer? p = null) => string.Join(" | ", (p ?? Us()).Phonemize(text));

    [Theory]
    [InlineData("drones", "dɹˈOnz")] // -s after a voiced sound
    [InlineData("boxes", "bˈɑksᵻz")] // -es after a sibilant
    [InlineData("flies", "flˈIz")] // -ies from -y
    [InlineData("docks", "dˈɑks")] // after a voiceless one
    [InlineData("kilometers", "kəlˈɑməɾəɹz")]
    [InlineData("jumped", "ʤˈʌmpt")]
    [InlineData("landed", "lˈændᵻd")]
    [InlineData("waited", "wˈAɾᵻd")] // a flap in American English
    [InlineData("stopping", "stˈɑpɪŋ")] // doubled consonant
    [InlineData("docking", "dˈɑkɪŋ")]
    [InlineData("vesper's", "vˈɛspəɹz")]
    [InlineData("drones'", "dɹˈOnz")]
    [InlineData("it'll", "ɪtl")]
    [InlineData("stormbreaker", "stˈɔɹmbɹˌAkəɹ")] // compound: the second stress becomes secondary
    [InlineData("LCD", "ˌɛlsˌidˈi")] // acronym: letters, stress on the last
    [InlineData("Mk", "ˌɛmkˈA")] // no vowel: letters
    public void Words(string word, string expected) => Assert.Equal(expected, Us().Lookup(word));

    [Fact]
    public void Capitals_glued_onto_a_word_are_two_words()
    {
        var p = Us();
        Assert.Equal(p.Lookup("V") + " " + p.Lookup("Bind"), p.Lookup("VBind"));
        Assert.Equal(p.Lookup("HUD") + " " + p.Lookup("Mode"), p.Lookup("HUDMode"));
        Assert.DoesNotContain(" ", p.Lookup("Vesper"));
    }

    [Fact]
    public void British_suffixes()
    {
        var gb = new Phonemizer(Lexicon, british: true);
        Assert.Equal("wˈAtɪd", gb.Lookup("waited"));
        Assert.Equal("bˈɑksɪz", gb.Lookup("boxes"));
    }

    [Theory]
    [InlineData("Drone 3.4 kilometers out.", "dɹˈOn θɹˈi pˈYnt fˈɔɹ kəlˈɑməɾəɹz ˈWt.")]
    [InlineData("12% and -5", "twˈɛlv pəɹsˈɛnt ænd mˈInəs fˈIv")]
    [InlineData("the 1st drone", "ðə fˈɜɹst dɹˈOn")]
    [InlineData("4 m and 1 m", "fˈɔɹ mˈiɾəɹz ænd wˈʌn mˈiɾəɹ")]
    [InlineData("5m/s", "fˈIv mˈiɾəɹz pɜɹ sˈɛkənd")]
    [InlineData("2x", "tˈu tˈImz")]
    [InlineData("3-5 minutes", "θɹˈi tu fˈIv mˈɪnəts")]
    [InlineData("4°", "fˈɔɹ dəɡɹˈiz")]
    public void Numbers_and_units(string text, string expected) => Assert.Equal(expected, Say(text));

    [Theory]
    [InlineData("the asteroid", "ði ˈæstəɹˌYd")] // ði before a vowel
    [InlineData("the drone", "ðə dɹˈOn")]
    [InlineData("a drone", "ɐ dɹˈOn")] // the article, not the letter
    [InlineData("an asteroid", "ɐn ˈæstəɹˌYd")]
    [InlineData("A drone.", "ɐ dɹˈOn.")]
    public void Little_words(string text, string expected) => Assert.Equal(expected, Say(text));

    [Fact]
    public void Punctuation_and_sentences()
    {
        var chunks = Us().Phonemize("The drone, (it is out)! Dock it... \"Stop\" - and land?");
        Assert.Equal(["ðə dɹˈOn, ɪt ɪz ˈWt!", "dˈɑk ɪt…", "stˈɑp, ænd lˈænd?"], chunks);
    }

    [Fact]
    public void Long_sentences_split_at_commas_then_words()
    {
        var text = string.Join(", ", Enumerable.Repeat("the drone is out and the asteroid is out", 20)) + ".";
        var chunks = Us().Phonemize(text, maxChunk: 120);
        Assert.True(chunks.Count > 3);
        Assert.All(chunks, c => Assert.True(c.Length <= 120, c));
        Assert.All(chunks.SkipLast(1), c => Assert.EndsWith(",", c));
        Assert.Equal(Us().Phonemize(text, int.MaxValue)[0].Replace(" ", ""), string.Concat(chunks).Replace(" ", ""));

        var words = string.Join(" ", Enumerable.Repeat("drone", 100));
        var split = Us().Phonemize(words, maxChunk: 50);
        Assert.All(split, c => Assert.True(c.Length <= 50 && !c.Contains("dɹˈOndɹ"), c));
    }

    [Fact]
    public void Unknown_names_still_get_said()
    {
        var p = Us();
        foreach (var name in new[] { "Krios", "Tarvos", "Zhenya", "Ophiuchus", "Quellbrook" })
        {
            var ipa = p.Lookup(name);
            Assert.False(string.IsNullOrEmpty(ipa), name);
            Assert.Contains('ˈ', ipa);
        }
        Assert.Equal("kɹˈIm", p.Spelled("krime")); // magic e
        Assert.Equal("ʃˈɪp", p.Spelled("ship"));
    }

    [Fact]
    public void Nothing_to_say()
    {
        Assert.Empty(Us().Phonemize(""));
        Assert.Empty(Us().Phonemize("... !? -- \"\" 🚀"));
    }

    [Fact]
    public void Only_the_models_symbols()
    {
        var p = new Phonemizer(Lexicon, british: false, allowed: "dɹOn ˈ.".ToHashSet());
        Assert.Equal(["dɹˈOn."], p.Phonemize("drone."));
        Assert.Equal(["dɹˈOn dɹˈOn"], p.Phonemize("drone jump drone"));
    }
}
