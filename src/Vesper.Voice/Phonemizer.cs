using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Vesper.Voice;

/// <summary>
/// English text to Kokoro's phonemes (misaki's alphabet), sentence by sentence.
/// <para>
/// Why this exists: sherpa-onnx 2.x dropped espeak-ng, and its own Kokoro frontend only looks words up in the
/// lexicon and silently skips everything else: numbers, and plain words the lexicon lacks ("kilometers", "minutes",
/// "degrees", "Vesper's"). The Python version spoke those through espeak. Here, as misaki (Kokoro's own G2P) does:
/// numbers and units become words, unknown words try the lexicon with misaki's suffix rules (-s, -ed, -ing), then
/// two known halves (compounds), then letters (acronyms), and last a few spelling rules. The phonemes go to sherpa
/// as codepoints, so its lexicon path is not used at all.
/// </para>
/// </summary>
internal sealed partial class Phonemizer
{
    /// <summary>Phoneme symbols that make a syllable (misaki: A=eɪ I=aɪ O=oʊ Q=əʊ W=aʊ Y=ɔɪ).</summary>
    const string Vowels = "AIOQWYaeiouæɑɐɒɔəɛɜɪʊʌᵻᵊ";

    /// <summary>misaki US_TAUS: a t after these (and before a vowel) is a flap.</summary>
    const string UsTaus = "AIOWYiuæɑəɛɪɹʊʌ";

    const char Primary = 'ˈ';
    const char Secondary = 'ˌ';

    /// <summary>Kokoro reads at most ~510 tokens at once and sherpa cuts longer input blindly at 400.</summary>
    public const int MaxChunk = 380;

    readonly Dictionary<string, string> _lex;
    readonly bool _british;
    readonly HashSet<char>? _allowed;

    /// <param name="lexicon">word (lower case) to phonemes.</param>
    /// <param name="british">GB lexicon and suffix rules (voices bf_*, bm_*).</param>
    /// <param name="allowed">The model's symbols (tokens.txt); anything else is dropped.</param>
    public Phonemizer(Dictionary<string, string> lexicon, bool british, IEnumerable<char>? allowed = null)
    {
        _lex = lexicon;
        _british = british;
        _allowed = allowed?.ToHashSet();
    }

    /// <summary>Loads a sherpa-onnx Kokoro lexicon ("word p h o n e s" per line; the first entry of a word wins, as in
    /// sherpa) and the model's tokens.</summary>
    public static Phonemizer Load(string lexiconPath, bool british, string? tokensPath = null) =>
        new(ReadLexicon(lexiconPath), british, tokensPath == null ? null : ReadTokens(tokensPath));

    public static Dictionary<string, string> ReadLexicon(string path)
    {
        var lex = new Dictionary<string, string>(200_000, StringComparer.Ordinal);
        var sb = new StringBuilder();
        foreach (var line in File.ReadLines(path, Encoding.UTF8))
        {
            var space = line.IndexOf(' ');
            if (space <= 0)
                continue;
            var word = line[..space];
            if (lex.ContainsKey(word))
                continue;
            sb.Clear();
            foreach (var c in line.AsSpan(space + 1))
                if (c != ' ')
                    sb.Append(c);
            lex[word] = sb.ToString();
        }
        return lex;
    }

    /// <summary>tokens.txt: "symbol id" per line, the symbol a single character (" 16" is the space).</summary>
    public static HashSet<char> ReadTokens(string path)
    {
        var set = new HashSet<char>();
        foreach (var line in File.ReadLines(path, Encoding.UTF8))
        {
            var last = line.LastIndexOf(' ');
            if (last == 1)
                set.Add(line[0]);
            else if (last == 0 && line.Length > 1)
                set.Add(' ');
        }
        return set;
    }

    /// <summary>The text's phonemes, one string per sentence (long sentences split at commas, then between words),
    /// each at most <paramref name="maxChunk"/> symbols. Empty when nothing in it can be said.</summary>
    public List<string> Phonemize(string text, int maxChunk = MaxChunk)
    {
        var items = Words(Scan(Normalize(text)));
        var said = items.Select(i => i.Punct ? i.Text : Lookup(i.Text)).ToList();
        Context(items, said);

        var sb = new StringBuilder();
        var cuts = new List<(int At, int Level)>();
        for (var k = 0; k < items.Count; k++)
        {
            var p = Filter(said[k]);
            if (p.Length == 0)
                continue;
            if (items[k].Punct)
            {
                // One mark between two words; a sentence end wins over a comma ("out)!" is "out!").
                var level = p is "." or "!" or "?" or "…" ? 2 : 1;
                if (sb.Length == 0)
                    continue;
                if (IsMark(sb[^1]))
                {
                    if (level < 2 || cuts[^1].Level == 2)
                        continue;
                    sb.Length--;
                    cuts.RemoveAt(cuts.Count - 1);
                }
                sb.Append(p);
                cuts.Add((sb.Length, level));
            }
            else
            {
                if (sb.Length > 0)
                {
                    cuts.Add((sb.Length, 0));
                    sb.Append(' ');
                }
                sb.Append(p);
            }
        }
        return Chunk(sb.ToString(), cuts, maxChunk);
    }

    /// <summary>Kokoro's pause token (U+2014), written as an escape so the source stays free of the character.</summary>
    const char Dash = '\u2014';

    static bool IsMark(char c) => c is '.' or ',' or '!' or '?' or ';' or ':' or Dash or '…';

    /// <summary>Only the model's symbols; a word left with nothing but stress marks is nothing.</summary>
    string Filter(string p)
    {
        if (_allowed != null && !p.All(_allowed.Contains))
            p = new string(p.Where(_allowed.Contains).ToArray());
        return p.Any(c => c is not (Primary or Secondary)) ? p : "";
    }

    /// <summary>Cuts at every sentence end, and long sentences at the last clause end (else word) that fits.</summary>
    static List<string> Chunk(string ipa, List<(int At, int Level)> cuts, int max)
    {
        var chunks = new List<string>();
        void Add(int from, int to)
        {
            var s = ipa[from..to].Trim();
            if (s.Length > 0)
                chunks.Add(s);
        }
        var start = 0;
        foreach (var end in cuts.Where(c => c.Level == 2).Select(c => c.At).Append(ipa.Length))
        {
            if (end <= start)
                continue;
            var s = start;
            while (end - s > max)
            {
                var inside = cuts.Where(c => c.At > s && c.At <= s + max && c.At < end).ToList();
                var cut = inside.Where(c => c.Level >= 1).Select(c => c.At).DefaultIfEmpty(-1).Max();
                if (cut < 0)
                    cut = inside.Select(c => c.At).DefaultIfEmpty(s + max).Max();
                Add(s, cut);
                s = cut;
            }
            Add(s, end);
            start = end;
        }
        return chunks;
    }

    // ------------------------------------------------------------------ text to words

    enum Kind { Word, Number, Punct, Space, Slash }

    readonly record struct Token(Kind Kind, string Text, string Suffix = "", bool Negative = false, char Currency = '\0');

    readonly record struct Item(string Text, bool Punct);

    static string Normalize(string text)
    {
        var t = text.Normalize(NormalizationForm.FormC)
            .Replace('’', '\'').Replace('‘', '\'').Replace('ʼ', '\'').Replace('`', '\'')
            .Replace("...", "…").Replace("--", Dash.ToString()).Replace('−', '-');
        t = NumberRange().Replace(t, "$1 to $2"); // 3–5, 3-5
        return t.Replace('–', Dash);
    }

    static List<Token> Scan(string s)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            var prevSep = tokens.Count == 0 || tokens[^1].Kind is Kind.Space or Kind.Punct;
            if (char.IsWhiteSpace(c))
            {
                if (tokens.Count > 0 && tokens[^1].Kind != Kind.Space)
                    tokens.Add(new Token(Kind.Space, " "));
                i++;
            }
            else if (IsDigit(c) || (c == '.' && i + 1 < s.Length && IsDigit(s[i + 1]) && prevSep)
                     || ((c is '-' or '+' or '$' or '£' or '€') && i + 1 < s.Length && IsDigit(s[i + 1]) && prevSep))
            {
                var negative = c == '-';
                var currency = c is '$' or '£' or '€' ? c : '\0';
                if (c is '-' or '+' or '$' or '£' or '€')
                    i++;
                var m = NumberAt().Match(s, i);
                var digits = m.Groups["n"].Value;
                var suffix = m.Groups["s"].Value.ToLowerInvariant();
                i += m.Length;
                tokens.Add(new Token(Kind.Number, digits, suffix, negative, currency));
            }
            else if (char.IsLetter(c))
            {
                var start = i;
                while (i < s.Length && (char.IsLetter(s[i]) || char.GetUnicodeCategory(s[i]) == UnicodeCategory.NonSpacingMark
                                        || (s[i] == '\'' && i + 1 < s.Length && char.IsLetter(s[i + 1]))))
                    i++;
                if (i < s.Length && s[i] == '\'' && s[i - 1] is 's' or 'S') // the drones' bay
                    i++;
                tokens.Add(new Token(Kind.Word, s[start..i]));
            }
            else
            {
                i++;
                switch (c)
                {
                    case '.' or ',' or '!' or '?' or ';' or ':' or Dash or '…':
                        tokens.Add(new Token(Kind.Punct, c.ToString()));
                        break;
                    case '(' or ')' or '[' or ']' or '{' or '}':
                        tokens.Add(new Token(Kind.Punct, ","));
                        break;
                    case '-':
                        // XR-7, well-known: joins words; a dash between spaces is a pause.
                        tokens.Add(prevSep && i < s.Length && char.IsWhiteSpace(s[i])
                            ? new Token(Kind.Punct, ",")
                            : new Token(Kind.Space, " "));
                        break;
                    case '/':
                        tokens.Add(new Token(Kind.Slash, "/"));
                        break;
                    case '&':
                        tokens.Add(new Token(Kind.Word, "and"));
                        break;
                    case '+':
                        tokens.Add(new Token(Kind.Word, "plus"));
                        break;
                    case '=':
                        tokens.Add(new Token(Kind.Word, "equals"));
                        break;
                    case '@':
                        tokens.Add(new Token(Kind.Word, "at"));
                        break;
                    case '%':
                        tokens.Add(new Token(Kind.Word, "percent"));
                        break;
                    case '°':
                        tokens.Add(new Token(Kind.Word, "degrees"));
                        break;
                    default:
                        // quotes, emoji, symbols: nothing to say (a word boundary)
                        if (tokens.Count > 0 && tokens[^1].Kind == Kind.Word)
                            tokens.Add(new Token(Kind.Space, " "));
                        break;
                }
            }
        }
        return tokens;
    }

    static bool IsDigit(char c) => c is >= '0' and <= '9';

    /// <summary>Units after a number, as written in the game and by her (case matters: m is meters, M is not).</summary>
    static readonly Dictionary<string, string> Units = new(StringComparer.Ordinal)
    {
        ["m"] = "meter", ["km"] = "kilometer", ["cm"] = "centimeter", ["mm"] = "millimeter",
        ["s"] = "second", ["sec"] = "second", ["ms"] = "millisecond", ["min"] = "minute", ["h"] = "hour",
        ["hr"] = "hour", ["kg"] = "kilogram", ["L"] = "liter", ["W"] = "watt", ["kW"] = "kilowatt",
        ["MW"] = "megawatt", ["GW"] = "gigawatt", ["kWh"] = "kilowatt hour", ["MWh"] = "megawatt hour",
        ["N"] = "newton", ["kN"] = "kilonewton", ["MN"] = "meganewton", ["Hz"] = "hertz", ["kHz"] = "kilohertz",
    };

    /// <summary>Tokens to the words to say and the pauses: numbers spelled out with their units, "m/s" as meters per
    /// second.</summary>
    List<Item> Words(List<Token> tokens)
    {
        var items = new List<Item>();
        void Say(IEnumerable<string> words) => items.AddRange(words.Select(w => new Item(w, false)));

        for (var k = 0; k < tokens.Count; k++)
        {
            var t = tokens[k];
            switch (t.Kind)
            {
                case Kind.Word:
                    items.Add(new Item(t.Text, false));
                    break;
                case Kind.Punct:
                    items.Add(new Item(t.Text, true));
                    break;
                case Kind.Slash:
                    // a unit after the slash (km/h): "per"; otherwise (and/or) just a word break
                    if (k + 1 < tokens.Count && tokens[k + 1].Kind == Kind.Word && Units.TryGetValue(tokens[k + 1].Text, out var per))
                    {
                        Say(["per", .. per.Split(' ')]);
                        k++;
                    }
                    break;
                case Kind.Number:
                {
                    if (t.Negative)
                        Say(["minus"]);
                    var ordinal = t.Suffix is "st" or "nd" or "rd" or "th";
                    var one = t.Text == "1";
                    if (ordinal && long.TryParse(t.Text.Replace(",", ""), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                        Say(NumberWords.Ordinal(n, _british));
                    else
                        Say(NumberWords.Spoken(t.Text, _british));
                    if (t.Suffix == "%")
                        Say(["percent"]);
                    else if (t.Suffix == "°")
                        Say([one ? "degree" : "degrees"]);
                    else if (t.Suffix == "x")
                        Say(["times"]);
                    // a unit right after it, with or without a space: 450 m/s, 3km
                    var u = k + 1;
                    if (u < tokens.Count && tokens[u].Kind == Kind.Space)
                        u++;
                    if (t.Suffix == "" && u < tokens.Count && tokens[u].Kind == Kind.Word && Units.TryGetValue(tokens[u].Text, out var unit))
                    {
                        var words = unit.Split(' ');
                        if (!one && !words[^1].EndsWith('z'))
                            words[^1] += "s";
                        Say(words);
                        k = u;
                    }
                    if (t.Currency != '\0')
                        Say([t.Currency switch { '$' => one ? "dollar" : "dollars", '£' => one ? "pound" : "pounds", _ => one ? "euro" : "euros" }]);
                    break;
                }
            }
        }
        return items;
    }

    /// <summary>The little words misaki says by context: "the" (ðə, ði before a vowel), the article "a" (ɐ) and
    /// "an" (ɐn).</summary>
    void Context(List<Item> items, List<string> said)
    {
        for (var k = 0; k < items.Count; k++)
        {
            if (items[k].Punct)
                continue;
            var next = k + 1 < items.Count && !items[k + 1].Punct ? said[k + 1] : null;
            var sentenceStart = k == 0 || items[k - 1].Punct;
            switch (items[k].Text)
            {
                case "the" or "The" or "THE":
                    said[k] = next != null && StartsWithVowel(next) ? "ði" : "ðə";
                    break;
                case "a" when next != null:
                case "A" when next != null && sentenceStart:
                    said[k] = "ɐ";
                    break;
                case "an" or "An":
                    said[k] = "ɐn";
                    break;
            }
        }
    }

    static bool StartsWithVowel(string phonemes)
    {
        foreach (var c in phonemes)
            if (c is not (Primary or Secondary))
                return Vowels.Contains(c);
        return false;
    }

    // ------------------------------------------------------------------ one word

    /// <summary>A word's phonemes: lexicon, suffix rules, contractions, compounds, letters, spelling rules.</summary>
    internal string Lookup(string word)
    {
        // Product-style names glue capitals onto a word: "VBind" is "V Bind", "HUDMode" is "HUD Mode", "iPhone" stays.
        var glued = System.Text.RegularExpressions.Regex.Match(word, "^([A-Z]+)([A-Z][a-z]{2,})$");
        if (glued.Success && !_lex.ContainsKey(word.ToLowerInvariant()))
            return Lookup(glued.Groups[1].Value) + " " + Lookup(glued.Groups[2].Value);
        var w = word.ToLowerInvariant();
        if (w.Length is >= 2 and <= 4 && IsUpper(word) && !_lex.ContainsKey(w))
            return Spell(w);
        if (Known(w) is { } p)
            return p;
        if (Contraction(w) is { } c)
            return c;
        if (Compound(w) is { } compound)
            return compound;
        var letters = Strip(w);
        if (letters.Length == 0)
            return "";
        if (Known(letters) is { } plain)
            return plain;
        if (!letters.Any(ch => "aeiouy".Contains(ch)) || (IsUpper(word) && word.Length <= 5))
            return Spell(letters);
        return Spelled(letters);
    }

    static bool IsUpper(string word) => word.All(c => !char.IsLetter(c) || char.IsUpper(c)) && word.Any(char.IsLetter);

    /// <summary>The lexicon, or misaki's -s / -ed / -ing rules on a stem the lexicon has.</summary>
    string? Known(string w)
    {
        if (_lex.TryGetValue(w, out var p))
            return p;
        return StemS(w) ?? StemEd(w) ?? StemIng(w);
    }

    string? StemS(string w)
    {
        if (w.Length < 3 || !w.EndsWith('s'))
            return null;
        string? stem = null;
        if (!w.EndsWith("ss") && _lex.ContainsKey(w[..^1]))
            stem = w[..^1];
        else if ((w.EndsWith("'s") || (w.Length > 4 && w.EndsWith("es") && !w.EndsWith("ies"))) && _lex.ContainsKey(w[..^2]))
            stem = w[..^2];
        else if (w.Length > 4 && w.EndsWith("ies") && _lex.ContainsKey(w[..^3] + "y"))
            stem = w[..^3] + "y";
        return stem == null ? null : AddS(_lex[stem]);
    }

    string AddS(string p)
    {
        var last = p[^1];
        if ("ptkfθ".Contains(last))
            return p + "s";
        if ("szʃʒʧʤ".Contains(last))
            return p + (_british ? "ɪ" : "ᵻ") + "z";
        return p + "z";
    }

    string? StemEd(string w)
    {
        if (w.Length < 4 || !w.EndsWith('d'))
            return null;
        string? stem = null;
        if (!w.EndsWith("dd") && _lex.ContainsKey(w[..^1]))
            stem = w[..^1];
        else if (w.Length > 4 && w.EndsWith("ed") && !w.EndsWith("eed") && _lex.ContainsKey(w[..^2]))
            stem = w[..^2];
        return stem == null ? null : AddEd(_lex[stem]);
    }

    string AddEd(string p)
    {
        var last = p[^1];
        if ("pkfθʃsʧ".Contains(last))
            return p + "t";
        if (last == 'd')
            return p + (_british ? "ɪ" : "ᵻ") + "d";
        if (last != 't')
            return p + "d";
        if (_british || p.Length < 2)
            return p + "ɪd";
        if (UsTaus.Contains(p[^2]))
            return p[..^1] + "ɾᵻd";
        return p + "ᵻd";
    }

    string? StemIng(string w)
    {
        if (w.Length < 5 || !w.EndsWith("ing"))
            return null;
        string? stem = null;
        if (w.Length > 5 && _lex.ContainsKey(w[..^3]))
            stem = w[..^3];
        else if (_lex.ContainsKey(w[..^3] + "e"))
            stem = w[..^3] + "e";
        else if (w.Length > 5 && DoubledIng().IsMatch(w) && _lex.ContainsKey(w[..^4]))
            stem = w[..^4];
        return stem == null ? null : AddIng(_lex[stem]);
    }

    string? AddIng(string p)
    {
        var last = p[^1];
        if (_british && last is 'ə' or 'ː')
            return null;
        if (!_british && p.Length > 1 && last == 't' && UsTaus.Contains(p[^2]))
            return p[..^1] + "ɾɪŋ";
        return p + "ɪŋ";
    }

    /// <summary>it'll, they're, Vesper's, drones'.</summary>
    string? Contraction(string w)
    {
        if (w.EndsWith("s'") && Known(w[..^1]) is { } plural)
            return plural;
        foreach (var (end, add) in (ReadOnlySpan<(string, string)>)
                 [("n't", "nt"), ("'ll", "l"), ("'re", "ɹ"), ("'ve", "v"), ("'d", "d"), ("'m", "m")])
            if (w.EndsWith(end) && w.Length > end.Length && Known(w[..^end.Length]) is { } stem)
                return stem + add;
        if (w.EndsWith("'s") && w.Length > 2 && Spoken(w[..^2]) is { Length: > 0 } owner)
            return AddS(owner);
        return null;
    }

    string Spoken(string w) => Known(w) ?? Compound(w) ?? (w.Length > 0 ? Spelled(Strip(w)) : "");

    /// <summary>Two known halves (stormbreaker = storm + breaker), the second one's stress made secondary.</summary>
    string? Compound(string w)
    {
        if (w.Length < 6 || !w.All(c => c is >= 'a' and <= 'z'))
            return null;
        string? best = null;
        var score = 0;
        for (var i = 3; i <= w.Length - 3; i++)
        {
            var shorter = Math.Min(i, w.Length - i);
            if (shorter <= score)
                continue;
            if (Known(w[..i]) is { } a && Known(w[i..]) is { } b)
            {
                best = a + b.Replace(Primary, Secondary);
                score = shorter;
            }
        }
        return best;
    }

    /// <summary>Letter names (LCD, Mk): stress on the last one.</summary>
    string Spell(string letters)
    {
        var sb = new StringBuilder();
        var list = letters.Where(c => c is >= 'a' and <= 'z').ToList();
        for (var k = 0; k < list.Count; k++)
        {
            var name = LetterName(list[k]);
            sb.Append(k < list.Count - 1 ? name.Replace(Primary, Secondary) : name);
        }
        return sb.ToString();
    }

    string LetterName(char c)
    {
        if (c == 'a')
            return "ˈA";
        var p = _lex.TryGetValue(c.ToString(), out var x) ? x : c.ToString();
        return p.Contains(Primary) ? p : Stress(p);
    }

    static string Strip(string w)
    {
        var sb = new StringBuilder();
        foreach (var c in w.Normalize(NormalizationForm.FormD))
            if (c is >= 'a' and <= 'z')
                sb.Append(c);
        return sb.ToString();
    }

    /// <summary>Last resort for a name the lexicon has never seen (Krios, Tarvos): plain English spelling rules,
    /// stress on the first syllable, later short vowels reduced. Rough, but better than the silence sherpa gives.</summary>
    internal string Spelled(string w)
    {
        var p = new StringBuilder();
        var n = w.Length;
        var i = 0;
        if (n > 2 && w[..2] is "kn" or "gn" or "pn" or "wr" or "ps")
        {
            p.Append(w[0] == 'w' ? 'ɹ' : w[1]);
            i = 2;
        }
        bool At(string g) => string.CompareOrdinal(w, i, g, 0, g.Length) == 0;
        bool Vowel(int k) => k < n && "aeiouy".Contains(w[k]);
        bool Take(string g, string ph)
        {
            if (!At(g))
                return false;
            p.Append(ph);
            i += g.Length;
            return true;
        }
        // An r-coloured vowel only before a consonant or the end (in "era" the r starts the next syllable).
        bool TakeR(string g, string ph) => At(g) && !Vowel(i + g.Length) && Take(g, ph);

        while (i < n)
        {
            var end1 = i == n - 1;
            if (Take("tion", "ʃən") || Take("sion", "ʒən") || Take("cian", "ʃən") || Take("cial", "ʃəl")
                || Take("tial", "ʃəl") || Take("ture", "ʧəɹ") || Take("ough", "O") || Take("augh", "ɔ")
                || Take("eigh", "A") || Take("igh", "I") || Take("tch", "ʧ") || Take("dge", "ʤ") || Take("sch", "sk")
                || Take("chr", "kɹ") || Take("ch", "ʧ") || Take("sh", "ʃ") || Take("th", "θ") || Take("ph", "f")
                || Take("wh", "w") || Take("ck", "k") || Take("nk", "ŋk") || Take("ng", "ŋ") || Take("qu", "kw")
                || Take("gh", i == 0 ? "ɡ" : "")
                || Take("ee", "i") || Take("ea", "i") || Take("oo", "u") || Take("ou", "W")
                || Take("ow", i + 2 == n ? "O" : "W") || Take("oi", "Y") || Take("oy", "Y") || Take("ai", "A")
                || Take("ay", "A") || Take("au", "ɔ") || Take("aw", "ɔ") || Take("ei", "A")
                || Take("ey", i + 2 == n ? "i" : "A") || Take("ie", i + 2 == n ? "I" : "i") || Take("oa", "O")
                || Take("ue", "u") || Take("ew", "u") || Take("io", "iO") || Take("ia", "iə")
                || TakeR("ar", "ɑɹ") || TakeR("or", "ɔɹ") || TakeR("er", i + 2 == n ? "əɹ" : "ɜɹ")
                || TakeR("ir", "ɜɹ") || TakeR("ur", "ɜɹ"))
                continue;

            var c = w[i];
            if (i + 1 < n && w[i + 1] == c && !"aeiouy".Contains(c))
            {
                i++; // doubled consonant: one sound
                continue;
            }
            // magic e: a vowel, one consonant, a final e (tane, mire)
            var magic = "aeiou".Contains(c) && i + 2 == n - 1 && w[n - 1] == 'e' && !Vowel(i + 1) && w[i + 1] != 'x';
            p.Append(c switch
            {
                'a' => magic ? "A" : "æ",
                'e' => magic ? "i" : end1 && n > 2 ? "" : "ɛ",
                'i' => magic ? "I" : "ɪ",
                'o' => magic || end1 ? "O" : "ɑ",
                'u' => magic ? "u" : "ʌ",
                'y' => i == 0 ? "j" : end1 ? (n <= 3 ? "I" : "i") : "ɪ",
                'c' => i + 1 < n && "eiy".Contains(w[i + 1]) ? "s" : "k",
                'g' => i + 1 < n && "eiy".Contains(w[i + 1]) ? "ʤ" : "ɡ",
                'x' => i == 0 ? "z" : "ks",
                'q' => "k",
                'j' => "ʤ",
                'r' => "ɹ",
                _ => c.ToString(),
            });
            i++;
            if (magic)
            {
                p.Append(w[i] switch { 'c' => "s", 'g' => "ʤ", 'r' => "ɹ", 'j' => "ʤ", var x => x.ToString() });
                i += 2; // the consonant and the silent e
            }
        }

        var s = p.ToString();
        if (_british)
            s = s.Replace("ɑɹ", "ɑː").Replace("ɔɹ", "ɔː").Replace("ɜɹ", "ɜː").Replace("əɹ", "ə").Replace('O', 'Q');
        return Stress(s, reduce: true);
    }

    /// <summary>Primary stress before the first vowel; with <paramref name="reduce"/>, later short vowels become ə.</summary>
    static string Stress(string p, bool reduce = false)
    {
        var sb = new StringBuilder();
        var seen = false;
        foreach (var c in p)
        {
            if (Vowels.Contains(c))
            {
                if (!seen)
                {
                    sb.Append(Primary);
                    seen = true;
                    sb.Append(c);
                    continue;
                }
                if (reduce && c is 'æ' or 'ɛ' or 'ɑ' or 'ʌ')
                {
                    sb.Append('ə');
                    continue;
                }
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"(\d)[–-](\d)")]
    private static partial Regex NumberRange();

    /// <summary>1,200.5 / 3.14 / 21st / 85% / 2x (the suffix only when no letter follows).</summary>
    [GeneratedRegex(@"\G(?<n>[0-9]+(?:,[0-9]{3})*(?:\.[0-9]+)?|\.[0-9]+)(?<s>(?:st|nd|rd|th|x)(?![A-Za-z])|%|°)?", RegexOptions.IgnoreCase)]
    private static partial Regex NumberAt();

    [GeneratedRegex(@"([bcdgklmnprstvxz])\1ing$|cking$")]
    private static partial Regex DoubledIng();
}
