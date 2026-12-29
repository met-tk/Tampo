using static NihongoVocab.Services.JapaneseDeinflector;
using static NihongoVocab.Services.JapaneseDeinflector.Form;

namespace NihongoVocab.Services;

/// <summary>
/// 日语活用表。按动词词干和音便组合反向转换，接续条件单独编码。
/// 与本机 Yomitan 26.12.8.0 的日语转换结果进行差分测试，运行时无扩展依赖。
/// </summary>
internal sealed class JapaneseInflectionRules
{
    internal readonly record struct Rule(string Ending, string Lemma, Form Result, Form Accepts,
        bool WholeWord, bool Supplemental);

    private readonly Dictionary<char, List<Rule>> _endings = new();

    internal IReadOnlyList<Rule> ForEnding(char last) => _endings.TryGetValue(last, out var rules) ? rules : [];

    private void Add(string ending, string lemma, Form result, Form accepts = Original,
        bool wholeWord = false, bool supplemental = false)
    {
        if (!_endings.TryGetValue(ending[^1], out var list)) _endings.Add(ending[^1], list = []);
        list.Add(new Rule(ending, lemma, result, accepts, wholeWord, supplemental));
    }

    internal JapaneseInflectionRules()
    {
        AddGodan();
        AddIchidanAndIrregular();
        AddAdjectives();
        AddAuxiliaries();
        AddColloquialForms();
        AddKansaiForms();
    }

    // 五段。每行依次为辞书形词尾、未然形、连用形、假定形、意向形、て形和假定缩约。
    private void AddGodan()
    {
        foreach (var (lemma, a, i, e, o, te, contracted) in new[]
        {
            ("う", "わ", "い", "え", "お", "って", "や"),
            ("く", "か", "き", "け", "こ", "いて", "きゃ"),
            ("ぐ", "が", "ぎ", "げ", "ご", "いで", "ぎゃ"),
            ("す", "さ", "し", "せ", "そ", "して", "しゃ"),
            ("つ", "た", "ち", "て", "と", "って", "ちゃ"),
            ("ぬ", "な", "に", "ね", "の", "んで", "にゃ"),
            ("ぶ", "ば", "び", "べ", "ぼ", "んで", "びゃ"),
            ("む", "ま", "み", "め", "も", "んで", "みゃ"),
            ("る", "ら", "り", "れ", "ろ", "って", "りゃ")
        })
        {
            GodanStems(lemma, a, i, e);
            TeAndPast(te, lemma, Godan);
            ContractTe(te, lemma, Godan);
            Volition(o, lemma == "う" ? "は" : a, lemma, Godan);
            Add(contracted, e + "ば", Conditional, ContractedConditional);
            Add(e + "る", lemma, lemma == "る" ? Ichidan | GodanPlain : GodanPlain, Ichidan);
        }

        // ハ行四段的旧假名，以及行く、問う一类的特殊音便。
        GodanStems("う", "は", "ひ", "へ");
        Add("ふ", "う", Godan);
        ContractTe("って", "く", Godan);
        foreach (char prefix in "い行逝往") TeAndPast(prefix + "って", prefix + "く", Godan);
        foreach (string lemma in new[] { "こう", "とう", "請う", "乞う", "恋う", "問う", "訪う", "宣う", "曰う", "給う", "賜う", "揺蕩う" })
            TeAndPast(lemma + "て", lemma, Godan);
        foreach (var (stem, lemma) in new[] { ("たもう", "たまう"), ("のたもう", "のたまう"), ("たゆとう", "たゆたう") })
            TeAndPast(stem + "て", lemma, Godan);

        // 这些敬语只有整词匹配时才把「います」还原为「る」。
        foreach (string stem in new[] { "ござ", "くださ", "下さ", "なさ", "いらっしゃ", "おっしゃ", "仰", "仰有" })
            Add(stem + "います", stem + "る", GodanPlain, Polite, wholeWord: true);
    }

    private void GodanStems(string lemma, string a, string i, string e)
    {
        Stem(i, lemma, Godan);
        Negative(a, lemma, Godan);
        Add(i, lemma, Godan);
        Add(e, lemma, Godan);
        Add(e + "ば", lemma, lemma == "る" ? Verb : Godan, Conditional);
        Add(a + "せる", lemma, Godan, Ichidan);
        Add(a + "す", lemma, Godan, lemma == "す" ? ShortSa : ShortOther);
        // 「読まされた」は短使役＋受身。「話さされた」には同じ短縮を適用しない。
        Add(a + "れる", lemma, lemma == "す" ? GodanPlain | ShortOther : Godan, Ichidan);
    }

    private void AddIchidanAndIrregular()
    {
        foreach (char kana in "いえきぎけげじせぜちてでにねひびへべみめりれ")
            Add(kana.ToString(), kana + "る", IchidanPlain);
        Add("ろ", "る", Ichidan);
        Add("よ", "る", Ichidan);
        Add("し", "する", Suru);
        Add("しろ", "する", Suru);
        Add("せよ", "する", Suru);
        Add("為ろ", "為る", Suru);
        Add("為よ", "為る", Suru);
        Add("じろ", "ずる", Zuru);
        Add("ぜよ", "ずる", Zuru);

        foreach (var (lemma, stem, neg, kind) in new[]
        {
            ("る", "", "", Ichidan), ("する", "し", "せ", Suru), ("為る", "為", "為", Suru),
            ("ずる", "じ", "ぜ", Zuru), ("くる", "き", "こ", Kuru), ("来る", "来", "来", Kuru),
            ("來る", "來", "來", Kuru)
        })
        {
            Stem(stem, lemma, kind);
            Negative(neg, lemma, kind, kind is Suru or Zuru ? stem : neg);
            TeAndPast(stem + "て", lemma, kind);
            ContractTe(stem + "て", lemma, kind);
            string volitional = kind == Kuru ? neg : stem;
            Volition(volitional + "よ", volitional + "や", lemma, kind);
            Add(volitional + "まい", lemma, kind);
            if (kind == Kuru)
            {
                Add(stem, lemma, Kuru);
                Add(neg + "い", lemma, Kuru);
                Add(neg + "れる", lemma, Kuru, Ichidan);
                Add(neg + "られる", lemma, Kuru, Ichidan);
                Add(neg + "させる", lemma, Kuru, Ichidan);
                Add(neg + "さす", lemma, Kuru, ShortSa);
            }
        }

        Add("られる", "る", Ichidan, Ichidan);
        Add("させる", "る", Ichidan, Ichidan);
        Add("さす", "る", Ichidan, ShortSa);
        foreach (var (lemma, stem) in new[] { ("する", "さ"), ("為る", "為") })
        {
            Add(stem + "せる", lemma, Suru, Ichidan);
            Add(stem + "す", lemma, Suru, ShortSa);
            Add(stem + "れる", lemma, Suru, Ichidan);
        }
        Add("せさせる", "する", Suru, Ichidan);
        Add("為させる", "為る", Suru, Ichidan);
        Add("せられる", "する", Suru, Ichidan);
        Add("為られる", "為る", Suru, Ichidan);
        Add("できる", "する", Suru, Ichidan);
        Add("出来る", "する", Suru, Ichidan);
        foreach (char stem in "じぜ")
        {
            Add(stem + "させる", "ずる", Zuru, Ichidan);
            Add(stem + "さす", "ずる", Zuru, ShortSa);
            Add(stem + "される", "ずる", Zuru, Ichidan);
        }
        Add("ざれる", "ずる", Zuru, Ichidan);
        Add("ぜられる", "ずる", Zuru, Ichidan);
    }

    private void Stem(string stem, string lemma, Form kind)
    {
        var politeKind = kind == Godan && lemma != "す" ? GodanPlain : kind;
        Add(stem + "ます", lemma, politeKind, Polite);
        Add(stem + "なさい", lemma, kind, PoliteCommand);
        Add(stem + "たい", lemma, kind, Adjective);
        Add(stem + "すぎる", lemma, kind, Ichidan);
        Add(stem + "過ぎる", lemma, kind, Ichidan);
        Add(stem + "やがる", lemma, kind, Godan);
        Add(stem + "やしない", lemma, kind, Adjective);
        Add(stem + "やしません", lemma, kind, PoliteNegative);
        if (stem != "ひ") Add(stem + "そう", lemma, kind);
        if (stem != "い") Add(stem + "さう", lemma, kind);
    }

    private void Negative(string stem, string lemma, Form kind, string? modern = null)
    {
        foreach (string tail in new[] { "ず", "ぬ", "む", "ざる", "んばかり" }) Add(stem + tail, lemma, kind);
        Add(stem + "ん", lemma, kind, NegativeN);
        Add(stem + "んとする", lemma, kind, Suru);
        Add(stem + "ねば", lemma, kind, Conditional);
        Add((modern ?? stem) + "ない", lemma, kind, Adjective);
        Add(stem + "ずに", lemma, kind, supplemental: true);
    }

    private void Volition(string modern, string historic, string lemma, Form kind)
    {
        Add(modern + "う", lemma, kind);
        Add(historic + "う", lemma, kind);
        Add(modern + "っか", lemma, kind);
    }

    private void TeAndPast(string te, string lemma, Form kind)
    {
        string past = te[..^1] + (te[^1] == 'で' ? "だ" : "た");
        Add(te, lemma, kind, Te);
        Add(past, lemma, kind, Past);
        Add(past + "ら", lemma, kind);
        Add(past + "り", lemma, kind);
    }

    private void ContractTe(string te, string lemma, Form kind)
    {
        bool voiced = te[^1] == 'で';
        string stem = te[..^1];
        string contracted = stem + (voiced ? "じゃ" : "ちゃ");
        Add(contracted, lemma, kind, Godan);
        Add(contracted + "う", lemma, kind, Godan);
        Add(stem + (voiced ? "じまう" : "ちまう"), lemma, kind, Godan);
    }

    private void AddAdjectives()
    {
        Add("く", "い", Adjective, Adverb);
        Add("くて", "い", Adjective, Te);
        Add("くない", "い", Adjective, Adjective);
        Add("くあります", "い", Adjective, Polite);
        Add("かった", "い", Adjective, Past);
        Add("ければ", "い", Adjective, Conditional);
        Add("けりゃ", "ければ", Conditional, ContractedConditional);
        Add("きゃ", "ければ", Conditional, ContractedConditional);
        foreach (string ending in new[] { "き", "さ", "げ", "気", "そう", "さう", "かったら", "かったり", "かろう", "からう" })
            Add(ending, "い", Adjective);
        Add("すぎる", "い", Adjective, Ichidan);
        Add("過ぎる", "い", Adjective, Ichidan);
        Add("がる", "い", Adjective, Godan);
    }

    private void AddAuxiliaries()
    {
        Add("まい", "", Verb);
        Add("まい", "", Polite);
        Add("れば", "", Polite, Conditional);
        Add("ました", "ます", Polite, Past);
        Add("でした", "", PoliteNegative, Past);
        Add("かった", "", PoliteNegative | NegativeN, Past);
        Add("ません", "ます", Polite, PoliteNegative);
        foreach (string tail in new[] { "ましたら", "まして", "ましょう", "ませう", "ましょっか" })
            Add(tail, "ます", Polite);

        foreach (string te in new[] { "て", "で" })
        {
            Add(te + "しまう", te, Te, Godan);
            Add(te + "おく", te, Te, Godan);
            Add(te + "おる", te, Te, Godan);
            Add(te + "いる", te, Te, Ichidan);
            Add(te + "ゐる", te, Te, Ichidan);
            Add(te + "る", te, Te, Progressive);
            // Preserve Tampo's longer auxiliary phrases if the usual rules found no entry.
            foreach (string tail in new[] { "みる", "くれる", "あげる" })
                Add(te + tail, te, Te, Ichidan, supplemental: true);
            foreach (string tail in new[] { "ある", "いく", "もらう" })
                Add(te + tail, te, Te, Godan, supplemental: true);
            Add(te + "くる", te, Te, Kuru, supplemental: true);
        }
        Add("とく", "て", Te, Godan);
        Add("どく", "で", Te, Godan);
        Add("とる", "て", Te, Godan);
        Add("どる", "で", Te, Godan, supplemental: true);
        Add("ないでおく", "ない", Adjective, Godan);
        Add("ないどく", "ない", Adjective, Godan);
        Add("ないでいる", "ない", Adjective, Ichidan);
        Add("ないでゐる", "ない", Adjective, Ichidan);
        Add("ないで", "ない", Adjective, supplemental: true);
        Add("なくちゃ", "ない", Adjective, supplemental: true);
    }

    private void AddColloquialForms()
    {
        // 元音融合。保留所有可能的长音和小假名写法，由词典再消歧。
        foreach (var (stem, original) in new[]
        {
            ("ね", "ない"), ("め", "むい"), ("せ", "すい"), ("け", "かい"), ("げ", "がい"),
            ("げ", "ごい"), ("せ", "さい"), ("め", "まい"), ("ぜ", "ずい"), ("っぜ", "ずい"),
            ("れ", "らい"), ("れ", "れい"), ("で", "どい"), ("べ", "ばい"), ("て", "たい")
        })
        {
            Add(stem + "え", original, Adjective);
            Add(stem + "ぇ", original, Adjective);
        }
        foreach (string tail in new[] { "い", "ぃ" })
        {
            Add("み" + tail, "むい", Adjective);
            Add("ち" + tail, "つい", Adjective);
        }
        Add("ちぇえ", "つい", Adjective);
        Add("ちぇえ", "ちゃい", Adjective);
        Add("いぇえ", "よい", Adjective);
        Add("うぇえ", "わい", Adjective);
        foreach (string original in new[] { "いい", "わい", "よい" }) Add("ええ", original, Adjective);

        Add("んなさい", "りなさい", PoliteCommand);
        Add("らんない", "られない", Adjective, Adjective);
        Add("んない", "らない", Adjective, Adjective);
        Add("んなきゃ", "らなきゃ", ContractedConditional);
        Add("んなきゃ", "れなきゃ", ContractedConditional);
        Add("んな", "る", Verb);
    }

    private void AddKansaiForms()
    {
        foreach (string ending in new[] { "へん", "ひん" })
        {
            Add(ending, "ない", Adjective);
            Add(ending + "かった", "なかった", Past, Past);
        }
        Add("せえへん", "しない", Adjective);
        Add("うてへん", "ってない", Adjective);

        // ウ音便。「買うた」「買うて」と形容词「高うて」「高うない」的后续条件不同。
        foreach (var (western, standard) in new[]
        {
            ("う", ""), ("おう", "あ"), ("こう", "か"), ("ごう", "が"), ("そう", "さ"),
            ("ぞう", "ざ"), ("とう", "た"), ("どう", "だ"), ("のう", "な"), ("ほう", "は"),
            ("ぼう", "ば"), ("もう", "ま"), ("ろう", "ら"), ("よう", "や"), ("ゆう", "い")
        })
        {
            Add(western + "て", standard + "って", Te, Te);
            Add(western + "た", standard + "った", Past, Past);
            foreach (string tail in new[] { "たら", "たり" }) Add(western + tail, standard + "っ" + tail, Original);
        }
        foreach (var (western, stem) in new[]
        {
            ("う", ""), ("こう", "か"), ("ごう", "が"), ("そう", "さ"), ("とう", "た"),
            ("のう", "な"), ("ぼう", "ば"), ("もう", "ま"), ("ろう", "ら"), ("よう", "よ"), ("しゅう", "し")
        })
        {
            Add(western, stem + "く", Adverb);
            Add(western + "て", stem + "くて", Te, Te);
            Add(western + "ない", stem + "くない", Adjective, Adjective);
        }
    }
}
