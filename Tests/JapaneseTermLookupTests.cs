using NihongoVocab.Services;
using SQLite;
using static NihongoVocab.Services.JapaneseDeinflector;

namespace Tampo.Tests;

public class JapaneseDeinflectorTests
{
    [Theory]
    [InlineData("むくんで", "むくむ", "v5")]
    [InlineData("むくんだ", "むくむ", "v5")]
    [InlineData("浮腫んでいた", "浮腫む", "v5")]
    [InlineData("むくんでいませんでした", "むくむ", "v5")]
    [InlineData("むくんじゃった", "むくむ", "v5")]
    [InlineData("読んでしまった", "読む", "v5m")]
    [InlineData("読まされた", "読む", "v5")]
    [InlineData("読まなかった", "読む", "v5")]
    [InlineData("読めば", "読む", "v5")]
    [InlineData("読めなかった", "読む", "v5")]
    [InlineData("遊んでる", "遊ぶ", "v5")]
    [InlineData("死んだら", "死ぬ", "v5")]
    [InlineData("買っておいた", "買う", "v5")]
    [InlineData("待ってた", "待つ", "v5")]
    [InlineData("帰ったり", "帰る", "v5")]
    [InlineData("泳いで", "泳ぐ", "v5")]
    [InlineData("書いて", "書く", "v5")]
    [InlineData("話しました", "話す", "v5")]
    [InlineData("行った", "行く", "v5")]
    [InlineData("行きたくなかった", "行く", "v5")]
    [InlineData("食べさせられなかった", "食べる", "v1")]
    [InlineData("食べすぎた", "食べる", "v1")]
    [InlineData("食べちゃった", "食べる", "v1")]
    [InlineData("勉強して", "勉強する", "vs")]
    [InlineData("しました", "する", "vs")]
    [InlineData("来ませんでした", "来る", "vk")]
    [InlineData("こなかった", "くる", "vk")]
    [InlineData("感じた", "感ずる", "vz")]
    [InlineData("美しくなかった", "美しい", "adj-i")]
    [InlineData("高くて", "高い", "adj-i")]
    [InlineData("楽しかったら", "楽しい", "adj-i")]
    [InlineData("ムクンデ", "むくむ", "v5")]
    [InlineData("ﾑｸﾝﾃﾞ", "むくむ", "v5")]
    [InlineData("むくんて\u3099", "むくむ", "v5")]
    public void RecoversDictionaryFormWithRequiredClass(string surface, string lemma, string rules)
    {
        var candidates = Expand(surface, true);
        Assert.Equal(surface, candidates[0].Text);
        Assert.Contains(candidates, c => c.Text == lemma && (c.Required & ParsePartsOfSpeech(rules)) != 0);
        Assert.Equal(candidates.Count, candidates.DistinctBy(c => (c.Text, c.Required)).Count());
    }

    [Fact]
    public void AmbiguousNasalEndingPreservesAllThreeGodanPossibilities()
    {
        var terms = Expand("よんで", true).Where(c => c.Required == Form.Godan).Select(c => c.Text);
        Assert.Equal(new[] { "よぬ", "よぶ", "よむ" }, terms.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void InvalidChainsAndIntermediateFormsAreNotDictionaryCandidates()
    {
        Assert.DoesNotContain(Expand("むくんで", true), c => c.Text == "むくんる");
        Assert.DoesNotContain(Expand("高くた", true), c => c.Text == "高い");
        Assert.DoesNotContain(Expand("読んでいた", true), c => c.Text == "読んで");
        Assert.True(Expand(string.Concat(Enumerable.Repeat("られ", 35)) + "た", true).Count <= 128);
        Assert.Single(Expand("むくんで", false));
    }
}

public class JapaneseTermLookupTests : IAsyncLifetime
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"tampo-terms-{Guid.NewGuid():N}.db");
    private SQLiteAsyncConnection _db = null!;
    private JapaneseTermLookup _lookup = null!;

    public async Task InitializeAsync()
    {
        SQLitePCL.Batteries_V2.Init();
        _db = new SQLiteAsyncConnection(_path);
        _lookup = new JapaneseTermLookup(_db);
        await _db.ExecuteAsync("CREATE TABLE YomitanDictionaries(Id INTEGER PRIMARY KEY, Enabled INT, Priority INT)");
        await _db.ExecuteAsync("CREATE TABLE YomitanTerms(Id INTEGER PRIMARY KEY, DictionaryId INT, Expression TEXT, Reading TEXT, Rules TEXT, Score INT, Sequence INT)");
        await _db.ExecuteAsync("CREATE TABLE YomitanKanji(DictionaryId INT, Character TEXT)");
        await _db.ExecuteAsync("INSERT INTO YomitanDictionaries VALUES (1,1,2),(2,1,1),(3,0,0)");
        await _db.ExecuteAsync("""
            INSERT INTO YomitanTerms VALUES
            (1,1,'浮腫む','むくむ','v5',10,0), (2,2,'浮腫む','むくむ','v1 v5',0,0),
            (3,3,'浮腫む','むくむ','v5',50,0), (4,1,'無垢','むく','',100,0),
            (5,1,'読む','よむ','v5',20,0), (6,1,'呼ぶ','よぶ','v5',10,0),
            (7,2,'よむ','よむ','',99,0), (8,2,'よぶ','よぶ','v1',99,0),
            (9,1,'浮腫','むくみ','',1,0), (10,1,'足','あし','',10,0),
            (11,1,'が','が','',0,0), (12,3,'未登録語','みとうろくご','',0,0)
            """);
        await _db.ExecuteAsync("""ALTER TABLE YomitanTerms ADD COLUMN GlossaryJson TEXT DEFAULT '["definition"]'""");
    }

    public async Task DisposeAsync()
    {
        await _db.CloseAsync();
        File.Delete(_path);
    }

    [Theory]
    [InlineData("むくんで", "むくんで")]
    [InlineData("浮腫んだ", "浮腫んだ")]
    [InlineData("ムクンデ", "ムクンデ")]
    [InlineData("「むくんで」", "むくんで")]
    [InlineData("足がむくんでいた。", "むくんでいた")]
    public async Task FindsLongestInflectedSpanInEnabledDictionaries(string selection, string expectedSpan)
    {
        var match = await _lookup.FindAsync(selection, true, 8, default);
        Assert.NotNull(match);
        Assert.Equal(expectedSpan, match.Surface);
        Assert.Equal("むくむ", match.Reading);
        Assert.Equal(new[] { 2, 1 }, match.Ids);
    }

    [Fact]
    public async Task FiltersWrongPartsOfSpeechBeforeLimitingAndPreservesExactHits()
    {
        Assert.Equal(new[] { 5, 6 }, (await _lookup.FindAsync("よんで", true, 8, default))!.Ids);
        Assert.Equal(new[] { 5 }, (await _lookup.FindAsync("よんで", true, 1, default))!.Ids);
        Assert.Equal(new[] { 9, 2, 1 }, (await _lookup.FindAsync("むくみ", true, 8, default))!.Ids);
        Assert.Equal(new[] { 7, 5 }, (await _lookup.FindAsync("よむ", false, 8, default))!.Ids);
        Assert.Null(await _lookup.FindAsync("むくんで", false, 8, default));
        Assert.Null(await _lookup.FindAsync("未登録語", true, 8, default));
        Assert.Null(await _lookup.FindAsync("xyz", true, 8, default));
    }

    [Fact]
    public async Task TokenizationKeepsOriginalSpansAndUsesTheSameInflectionRules()
    {
        var tokens = await _lookup.TokenizeAsync("足がむくんで。", true, default);
        Assert.Equal(new[] { "足", "が", "むくんで", "。" }, tokens.Select(t => t.Text));
        Assert.True(tokens[2].IsKnown);
        Assert.Equal("むくむ", tokens[2].Reading);
        Assert.False(tokens[3].IsKnown);
        Assert.DoesNotContain(await _lookup.TokenizeAsync("むくんで", false, default), t => t.Text == "むくんで");
        Assert.DoesNotContain(await _lookup.TokenizeAsync("未登録語", true, default), t => t.IsKnown);
    }

    [Fact]
    public async Task ResolvesV3LinksAcrossDictionariesBeforeApplyingLimit()
    {
        await _db.ExecuteAsync("""
            INSERT INTO YomitanTerms VALUES
            (13,2,'腫れぼったくなる','はれぼったくなる','v5',100,0,'[["浮腫む",["dialect"]],["未登録語",["alias"]]]'),
            (14,2,'別名','べつめい','',0,0,'["ordinary",["読む",["alias"]],{"type":"structured-content","content":["inner"]}]'),
            (15,1,'aliasA','aliasA','',0,0,'[["aliasB",[]]]'),
            (16,1,'aliasB','aliasB','',0,0,'[["aliasA",[]]]')
            """);
        var linked = await _lookup.FindAsync("腫れぼったくなった", true, 1, default);
        Assert.Equal(new[] { 2 }, linked!.Ids);
        Assert.Equal("むくむ", linked.Reading);
        Assert.Equal(new[] { 2, 1 }, (await _lookup.FindAsync("腫れぼったくなる", true, 8, default))!.Ids);
        var mixed = await _lookup.FindAsync("別名", true, 8, default);
        Assert.Equal(new[] { 14, 5 }, mixed!.Ids);
        Assert.Equal("""["ordinary",{"type":"structured-content","content":["inner"]}]""", mixed.FilteredGlossaries![14]);
        Assert.Null(await _lookup.FindAsync("aliasA", true, 8, default));
        Assert.Null(await _lookup.FindAsync("aliasA", false, 8, default));
        Assert.Equal(new[] { 14 }, (await _lookup.FindAsync("別名", false, 8, default))!.Ids);
    }

    [Fact]
    public async Task OriginalSpellingAndNativeRulesPrecedeOtherInterpretations()
    {
        await _db.ExecuteAsync("""
            INSERT INTO YomitanTerms VALUES
            (13,2,'ヨンデ','ヨンデ','',100,0,'["loanword"]'),
            (14,2,'読んでみる','よんでみる','v1',100,0,'["try reading"]')
            """);
        Assert.Equal(new[] { 5, 6, 13 }, (await _lookup.FindAsync("よんで", true, 8, default))!.Ids);
        Assert.Equal(13, (await _lookup.FindAsync("ヨンデ", true, 8, default))!.Ids[0]);
        Assert.Equal(new[] { 14 }, (await _lookup.FindAsync("読んでみた", true, 8, default))!.Ids);
        await _db.ExecuteAsync("DELETE FROM YomitanTerms WHERE Id=14");
        Assert.Equal(new[] { 5 }, (await _lookup.FindAsync("読んでみた", true, 8, default))!.Ids);
    }

    [Fact]
    public async Task CancelledLookupStopsBeforeSearching()
    {
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAsync<OperationCanceledException>(() => _lookup.FindAsync("むくんで", true, 8, cancelled));
        await Assert.ThrowsAsync<OperationCanceledException>(() => _lookup.TokenizeAsync("むくんで", true, cancelled));
    }
}
