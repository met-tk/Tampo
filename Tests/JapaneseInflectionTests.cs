using System.Text.Json;
using static NihongoVocab.Services.JapaneseDeinflector;

namespace Tampo.Tests;

public class JapaneseInflectionTests
{
    [Theory]
    [InlineData("泣かんばかり", "泣く", "v5")]
    [InlineData("飛ばんとした", "飛ぶ", "v5")]
    [InlineData("信ぜざる", "信ずる", "vz")]
    [InlineData("食べねば", "食べる", "v1")]
    [InlineData("出来ました", "する", "vs")]
    [InlineData("為せられた", "為る", "vs")]
    [InlineData("読みやがった", "読む", "v5")]
    [InlineData("書きやしなかった", "書く", "v5")]
    [InlineData("食べやしませんでした", "食べる", "v1")]
    [InlineData("行こっか", "行く", "v5")]
    [InlineData("読みましょっか", "読む", "v5")]
    [InlineData("死ぬまい", "死ぬ", "v5")]
    [InlineData("行かんかった", "行く", "v5")]
    [InlineData("行かへんかった", "行く", "v5")]
    [InlineData("せえへん", "する", "vs")]
    [InlineData("食べへん", "食べる", "v1")]
    [InlineData("見ひん", "見る", "v1")]
    [InlineData("買うて", "買う", "v5")]
    [InlineData("買うたら", "買う", "v5")]
    [InlineData("笑うたり", "笑う", "v5")]
    [InlineData("ゆうた", "いう", "v5")]
    [InlineData("美しゅう", "美しい", "adj-i")]
    [InlineData("嬉しゅうて", "嬉しい", "adj-i")]
    [InlineData("高うない", "高い", "adj-i")]
    [InlineData("分かんない", "分かる", "v5")]
    [InlineData("やんなさい", "やる", "v5")]
    [InlineData("戻んなきゃ", "戻る", "v5")]
    [InlineData("触んな", "触る", "v5")]
    [InlineData("読まなきゃ", "読む", "v5")]
    [InlineData("食べらんない", "食べる", "v1")]
    [InlineData("知りてぇ", "知る", "v5")]
    [InlineData("行きたくねえ", "行く", "v5")]
    [InlineData("すげぇ", "すごい", "adj-i")]
    [InlineData("さみぃ", "さむい", "adj-i")]
    [InlineData("読んどいた", "読む", "v5")]
    [InlineData("読まないどいた", "読む", "v5")]
    [InlineData("待ってゐる", "待つ", "v5")]
    [InlineData("書いておりました", "書く", "v5")]
    [InlineData("思ひます", "思う", "v5")]
    [InlineData("思はざる", "思う", "v5")]
    [InlineData("思ふ", "思う", "v5")]
    [InlineData("思はう", "思う", "v5")]
    [InlineData("美しき", "美しい", "adj-i")]
    [InlineData("寂しげ", "寂しい", "adj-i")]
    [InlineData("高くありませんでした", "高い", "adj-i")]
    [InlineData("高けりゃ", "高い", "adj-i")]
    [InlineData("仰有いました", "仰有る", "v5")]
    [InlineData("いらっしゃいませう", "いらっしゃる", "v5")]
    [InlineData("請うた", "請う", "v5")]
    [InlineData("のたもうて", "のたまう", "v5")]
    [InlineData("來られました", "來る", "vk")]
    [InlineData("持って来ませんでした", "持って来る", "vk")]
    [InlineData("来ませんでした", "来る", "vk")]
    public void RestoresRegionalHistoricalAndChainedForms(string word, string lemma, string pos)
    {
        Assert.Contains(Transform([word]), x => x.Text == lemma && (x.Required & ParsePartsOfSpeech(pos)) != 0);
    }

    [Fact]
    public void RespectsWholeWordsAndRestrictsAuxiliaryChains()
    {
        Assert.DoesNotContain(Transform(["おいらっしゃいます"]), x => x.Text == "おいらっしゃる");
        Assert.DoesNotContain(Transform(["話さされた"]), x => x.Text == "話す");
        Assert.Contains(Transform(["話させられた"]), x => x.Text == "話す");
        Assert.DoesNotContain(Transform(["読んでいた"]), x => x.Text == "読んで");
        Assert.DoesNotContain(Transform(["読んで"]), x => x.Text == "読む" && x.Steps > 1);
        Assert.DoesNotContain(Transform(["食べます"]), x => x.Text == "食べ");
    }

    [Theory]
    [InlineData("すっっごーーい", "すごい")]
    [InlineData("がっこう", "ガッコウ")]
    [InlineData("ガッコー", "がっこう")]
    [InlineData("ﾖﾝﾃﾞｲﾏｾﾝﾃﾞｼﾀ", "よむ")]
    [InlineData("行きてー", "行く")]
    [InlineData("さむーい", "さむい")]
    public void NormalizesSpellingBeforeConjugation(string word, string expected)
    {
        Assert.Contains(Expand(word, true), x => x.Text == expected);
        Assert.Single(Expand(word, false));
    }

    private static readonly string[] Tags = ["v1", "v5", "vs", "vk", "vz", "adj-i"];

    // The offline suite includes a fixed example. tools/compare-yomitan.mjs replaces it with
    // locally generated reference outputs for every rule, without requiring Node in normal builds.
    [Fact]
    public void MatchesNativeJapaneseForms()
    {
        var corpus = Environment.GetEnvironmentVariable("TAMPO_YOMITAN_CORPUS");
        IEnumerable<string> lines = string.IsNullOrEmpty(corpus)
            ? ["""{"word":"むくんで","forms":["むくんで/*/0","むくむ/v5/1","むくぶ/v5/1","むくぬ/v5/1","むくんでる/v1/1"]}"""]
            : File.ReadLines(corpus);
        int tested = 0, errors = 0;
        var examples = new List<string>();
        foreach (string line in lines)
        {
            using var json = JsonDocument.Parse(line);
            var word = json.RootElement.GetProperty("word").GetString()!;
            var expected = json.RootElement.GetProperty("forms").EnumerateArray().Select(x => x.GetString()!).ToHashSet();
            var actual = Transform([word])
                .SelectMany(x => (x.Required == Form.Original ? ["*"] : Tags.Where(t => (x.Required & ParsePartsOfSpeech(t)) != 0))
                    .Select(tag => (Name: x.Text + "/" + tag, x.Steps)))
                .GroupBy(x => x.Name)
                .Select(g => $"{g.Key}/{g.Min(x => x.Steps)}").ToHashSet();
            tested++;
            if (expected.SetEquals(actual)) continue;
            errors++;
            if (examples.Count < 15)
                examples.Add($"{word} missing [{string.Join(", ", expected.Except(actual))}] extra [{string.Join(", ", actual.Except(expected))}]");
        }
        Assert.True(tested > 0);
        Assert.True(errors == 0, $"{errors} of {tested} inputs differ.\n{string.Join('\n', examples)}");
    }
}
