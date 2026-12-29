using System.Text;

namespace NihongoVocab.Services;

/// <summary>由表层词形逐步还原。词典词性是可接受的终态，助动词和接续形只用于继续推导。</summary>
internal static class JapaneseDeinflector
{
    [Flags]
    internal enum Form
    {
        Original = 0,
        IchidanPlain = 1, Progressive = 2, Ichidan = IchidanPlain | Progressive,
        GodanPlain = 4, ShortSa = 8, ShortOther = 16, Godan = GodanPlain | ShortSa | ShortOther,
        Kuru = 32, Suru = 64, Zuru = 128, Verb = Ichidan | Godan | Kuru | Suru | Zuru,
        Adjective = 256,
        Polite = 512, PoliteNegative = 1024, Te = 2048, Past = 4096, Adverb = 8192,
        NegativeN = 16384, Conditional = 32768, ContractedConditional = 65536, PoliteCommand = 131072
    }

    internal readonly record struct Candidate(string Text, Form Required, int Steps, bool Supplemental = false, bool Normalized = false);
    private static readonly JapaneseInflectionRules Rules = new();
    private const int MaxSteps = 24;
    private const int MaxCandidates = 128;

    internal static Form ParsePartsOfSpeech(string? rules)
    {
        Form result = Form.Original;
        if (string.IsNullOrWhiteSpace(rules)) return result;
        foreach (string tag in rules.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            result |= tag switch
            {
                "vk" => Form.Kuru,
                "vz" => Form.Zuru,
                "v1" or "v1-s" => Form.Ichidan,
                "adj-i" or "adj-ix" => Form.Adjective,
                "vs" or "vs-i" or "vs-s" => Form.Suru,
                _ when tag.StartsWith("v5", StringComparison.Ordinal) => Form.Godan,
                _ => Form.Original
            };
        }
        return result;
    }

    internal static IReadOnlyList<Candidate> Expand(string text, bool enabled)
    {
        if (!enabled || text.Length is 0 or > 128) return [new Candidate(text, Form.Original, 0)];
        return Transform(Spellings(text), includeSupplemental: true);
    }

    // Breadth-first traversal keeps the shortest path for each spelling and grammatical state.
    // Merging by spelling alone would e.g. turn a continuative ending in で into an auxiliary.
    internal static IReadOnlyList<Candidate> Transform(IEnumerable<string> spellings, bool includeSupplemental = false)
    {
        var candidates = new List<Candidate>();
        var seen = new HashSet<(string, Form)>();
        foreach (string text in spellings)
        {
            if (text.Length > 0 && seen.Add((text, Form.Original)))
                candidates.Add(new Candidate(text, Form.Original, 0, Normalized: candidates.Count > 0));
        }

        void Visit(int index, bool supplementalOnly, bool supplemental)
        {
            var current = candidates[index];
            if (current.Steps >= MaxSteps) return;
            foreach (var rule in Rules.ForEnding(current.Text[^1]))
            {
                if (rule.Supplemental && !supplemental || !rule.Supplemental && supplementalOnly) continue;
                if (current.Required != Form.Original && (current.Required & rule.Accepts) == 0) continue;
                int stemLength = current.Text.Length - rule.Ending.Length;
                if (rule.WholeWord && stemLength != 0 || !current.Text.EndsWith(rule.Ending, StringComparison.Ordinal)) continue;
                if (stemLength == 0 && rule.Lemma.Length == 0) continue;
                string next = string.Concat(current.Text.AsSpan(0, stemLength), rule.Lemma);
                if (!seen.Add((next, rule.Result))) continue;
                candidates.Add(new Candidate(next, rule.Result, current.Steps + 1, supplemental, current.Normalized));
                if (candidates.Count >= MaxCandidates) break;
            }
        }

        for (int i = 0; i < candidates.Count && candidates.Count < MaxCandidates; i++)
            Visit(i, supplementalOnly: false, supplemental: false);

        // Keep Tampo's additional auxiliary phrases behind all standard Japanese forms.
        if (includeSupplemental)
        {
            int primaryCount = candidates.Count;
            for (int i = 0; i < candidates.Count && candidates.Count < MaxCandidates; i++)
                Visit(i, supplementalOnly: i < primaryCount, supplemental: true);
        }

        candidates.RemoveAll(c => c.Required != Form.Original && (c.Required & (Form.Verb | Form.Adjective)) == 0);
        return candidates;
    }

    private static IEnumerable<string> Spellings(string text)
    {
        yield return text;
        string normalized = text.IsNormalized(NormalizationForm.FormKC) ? text : text.Normalize(NormalizationForm.FormKC);
        if (normalized != text) yield return normalized;

        foreach (var spelling in KanaVariants(normalized))
        {
            if (spelling != normalized) yield return spelling;
            if (spelling.AsSpan().IndexOfAny('っ', 'ッ', 'ー') < 0) continue;
            string reduced = Collapse(spelling, false);
            if (reduced != spelling) yield return reduced;
            string plain = Collapse(spelling, true);
            if (plain != reduced) yield return plain;
        }
    }

    private static IEnumerable<string> KanaVariants(string text)
    {
        yield return text;
        char[]? hira = null, kata = null;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is >= 'ぁ' and <= 'ゖ') (kata ??= text.ToCharArray())[i] = (char)(c + 0x60);
            if (c is >= 'ァ' and <= 'ヴ') (hira ??= text.ToCharArray())[i] = (char)(c - 0x60);
            if (c == 'ー' && i > 0)
            {
                char previous = hira == null ? text[i - 1] : hira[i - 1];
                char vowel = Prolong(previous);
                if (vowel != 'ー') (hira ??= text.ToCharArray())[i] = vowel;
            }
        }
        if (hira != null) yield return new string(hira);
        if (kata != null) yield return new string(kata);
    }

    private static char Prolong(char kana)
    {
        if ("ぁあかがさざただなはばぱまゃやらゎわヵヷ".Contains(kana)) return 'あ';
        if ("ぃいきぎしじちぢにひびぴみりゐヸ".Contains(kana)) return 'い';
        if ("ぇえけげせぜてでねへべぺめれゑヶヹ".Contains(kana)) return 'え';
        if ("ぅうくぐすずっつづぬふぶぷむゅゆるぉおこごそぞとどほぼぽもょよろをヺ".Contains(kana)) return 'う';
        return 'ー';
    }

    private static string Collapse(string text, bool remove)
    {
        static bool Emphasis(char c) => c is 'っ' or 'ッ' or 'ー';
        int first = 0, last = text.Length - 1;
        while (first <= last && Emphasis(text[first])) first++;
        while (last >= first && Emphasis(text[last])) last--;
        StringBuilder? result = null;
        for (int i = first + 1; i < last; i++)
        {
            if (Emphasis(text[i]) && (remove || text[i] == text[i - 1]))
                result ??= new StringBuilder(text.Length).Append(text, 0, i);
            else
                result?.Append(text[i]);
        }
        return result?.Append(text, last, text.Length - last).ToString() ?? text;
    }
}
