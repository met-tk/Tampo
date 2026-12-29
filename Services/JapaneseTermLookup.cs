using System.Globalization;
using System.Text.Json;
using SQLite;
using static NihongoVocab.Services.JapaneseDeinflector;

namespace NihongoVocab.Services;

public sealed class StandaloneToken
{
    public string Text { get; init; } = string.Empty;
    public string Reading { get; init; } = string.Empty;
    public bool IsKnown { get; init; }
}

/// <summary>查原文和读音共用同一批候选。只给最终命中的词条加载释义和媒体。</summary>
internal sealed class JapaneseTermLookup(SQLiteAsyncConnection database)
{
    internal sealed record Match(string Surface, int[] Ids, string Reading, IReadOnlyDictionary<int, string>? FilteredGlossaries);

    private readonly record struct Hit(Entry Row, Candidate Form);

    private sealed class Entry
    {
        public int Id { get; set; }
        public string Expression { get; set; } = "";
        public string Reading { get; set; } = "";
        public string Rules { get; set; } = "";
        public int Priority { get; set; }
        public int Score { get; set; }
        public int Sequence { get; set; }
        public string? LinkedGlossary { get; set; }
        [Ignore] public string? Senses { get; private set; }
        [Ignore] public List<(string Lemma, int Depth)>? Links { get; private set; }

        // In a V3 term bank, only a top-level [lemma, [reason, ...]] denotes a link.
        // Nested arrays in structured definitions are ordinary display content.
        public void SplitLinks()
        {
            if (LinkedGlossary == null) return;
            using var doc = JsonDocument.Parse(LinkedGlossary);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            var definitions = new List<JsonElement>();
            Links = [];
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Array)
                {
                    definitions.Add(item);
                    continue;
                }
                if (item.GetArrayLength() != 2 || item[0].ValueKind != JsonValueKind.String ||
                    item[1].ValueKind != JsonValueKind.Array) continue;
                string? lemma = item[0].GetString();
                if (!string.IsNullOrWhiteSpace(lemma) && item[1].EnumerateArray().All(x => x.ValueKind == JsonValueKind.String))
                    Links.Add((lemma, item[1].GetArrayLength()));
            }
            Senses = definitions.Count == 0 ? null : JsonSerializer.Serialize(definitions);
        }
    }

    private const int MaxTokenLength = 24;
    private const int MaxSelectionLength = 256;

    public async Task<Match?> FindAsync(string text, bool inflect, int limit, CancellationToken cancellationToken)
    {
        var whole = await FirstMatchAsync([text], inflect, limit, cancellationToken);
        if (whole != null || !inflect || text.Length < 2 || text.Length > MaxSelectionLength) return whole;

        // A selection can include punctuation, particles or adjacent words. Prefer the longest
        // recognized span, breaking ties by position. Avoid guessing from a single kana.
        int[] offsets = StringInfo.ParseCombiningCharacters(text);
        IEnumerable<string> Spans()
        {
            for (int length = Math.Min(offsets.Length - 1, MaxTokenLength); length > 0; length--)
            {
                for (int start = 0; start + length <= offsets.Length; start++)
                {
                    int first = offsets[start];
                    if (!IsJapanese(text[first]) || (length == 1 && !IsKanji(text[first]))) continue;
                    int last = start + length;
                    if (!IsJapanese(text[offsets[last - 1]])) continue;
                    yield return text[first..(last == offsets.Length ? text.Length : offsets[last])];
                }
            }
        }
        return await FirstMatchAsync(Spans().Distinct(StringComparer.Ordinal), true, limit, cancellationToken);
    }

    public async Task<IReadOnlyList<StandaloneToken>> TokenizeAsync(string text, bool inflect, CancellationToken cancellationToken)
    {
        var tokens = new List<StandaloneToken>();
        int[] offsets = StringInfo.ParseCombiningCharacters(text);
        for (int i = 0; i < offsets.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int start = offsets[i];
            int max = Math.Min(MaxTokenLength, offsets.Length - i);
            var prefixes = Enumerable.Range(i + 1, max).Reverse()
                .Select(end => text[start..(end == offsets.Length ? text.Length : offsets[end])]);
            var match = await FirstMatchAsync(prefixes, inflect, 1, cancellationToken);
            string surface = match?.Surface ?? text[start..(i + 1 < offsets.Length ? offsets[i + 1] : text.Length)];
            bool known = match != null;
            if (!known && IsKanji(surface[0]))
            {
                known = await database.ExecuteScalarAsync<int>(
                    "SELECT EXISTS(SELECT 1 FROM YomitanKanji k JOIN YomitanDictionaries d ON d.Id=k.DictionaryId WHERE d.Enabled=1 AND k.Character=?)",
                    surface) != 0;
            }
            tokens.Add(new StandaloneToken { Text = surface, Reading = match?.Reading ?? "", IsKnown = known });
            do { i++; } while (i < offsets.Length && offsets[i] < start + surface.Length);
        }
        return tokens;
    }

    private static bool IsKanji(char c) => c is >= '\u3400' and <= '\u9fff' or '々';
    private static bool IsJapanese(char c) => IsKanji(c) || c is >= 'ぁ' and <= 'ゖ' or >= 'ァ' and <= 'ヺ' or 'ー' or >= 'ｦ' and <= 'ﾟ';

    private async Task<Match?> FirstMatchAsync(IEnumerable<string> surfaces, bool inflect, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        foreach (var batch in surfaces.Chunk(48))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var variants = batch.Select(s => Expand(s, inflect)).ToArray();
            var keys = variants.SelectMany(group => group).Select(c => c.Text);
            var entries = await ReadEntriesAsync(keys, cancellationToken);
            for (int i = 0; i < batch.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var hits = new List<Hit>();
                foreach (var candidate in variants[i])
                {
                    if (!entries.TryGetValue(candidate.Text, out var rows)) continue;
                    foreach (var row in rows)
                    {
                        if (candidate.Required != Form.Original && (ParsePartsOfSpeech(row.Rules) & candidate.Required) == 0)
                            continue;
                        hits.Add(new Hit(row, candidate));
                    }
                }
                if (hits.Count == 0) continue;
                if (inflect && hits.Any(h => h.Row.Links != null))
                    await AddLinkedEntriesAsync(hits, cancellationToken);

                hits.RemoveAll(h => h.Row.Links != null && h.Row.Senses == null);
                if (hits.Count == 0) continue;
                if (hits.Any(h => !h.Form.Supplemental)) hits.RemoveAll(h => h.Form.Supplemental);
                var ordered = hits.OrderBy(h => h.Form.Normalized).ThenBy(h => h.Form.Steps)
                    .ThenByDescending(h => h.Row.Expression == h.Form.Text)
                    .ThenBy(h => h.Row.Priority).ThenByDescending(h => h.Row.Score)
                    .ThenBy(h => h.Row.Sequence).ThenBy(h => h.Row.Id)
                    .Select(h => h.Row).DistinctBy(e => e.Id).Take(limit).ToArray();
                var filtered = ordered.Any(e => e.Senses != null)
                    ? ordered.Where(e => e.Senses != null).ToDictionary(e => e.Id, e => e.Senses!)
                    : null;
                return new Match(batch[i], ordered.Select(e => e.Id).ToArray(), ordered[0].Reading, filtered);
            }
        }
        return null;
    }

    private async Task AddLinkedEntriesAsync(List<Hit> hits, CancellationToken cancellationToken)
    {
        // Resolve one hop across enabled dictionaries, just like Yomitan. A cycle of aliases
        // cannot run another lookup, and link-only rows never consume the user's result limit.
        var forms = new List<Candidate>();
        foreach (var hit in hits)
        {
            if (hit.Row.Links == null) continue;
            foreach (var (lemma, depth) in hit.Row.Links)
                forms.Add(hit.Form with { Text = lemma, Required = Form.Original, Steps = hit.Form.Steps + depth });
        }
        var entries = await ReadEntriesAsync(forms.Select(c => c.Text), cancellationToken);
        foreach (var form in forms.Distinct())
        {
            if (entries.TryGetValue(form.Text, out var rows))
                foreach (var row in rows) hits.Add(new Hit(row, form));
        }
    }

    private async Task<Dictionary<string, List<Entry>>> ReadEntriesAsync(IEnumerable<string> terms, CancellationToken cancellationToken)
    {
        var entries = new Dictionary<string, List<Entry>>(StringComparer.Ordinal);
        void Index(string key, Entry entry)
        {
            if (string.IsNullOrEmpty(key)) return;
            if (!entries.TryGetValue(key, out var list)) entries.Add(key, list = []);
            list.Add(entry);
        }

        // Keep large glossaries in SQLite unless the entry contains a dictionary form link.
        // Limit each statement to 800 parameters and use the indexes on both spellings.
        foreach (string[] keys in terms.Distinct(StringComparer.Ordinal).Chunk(400))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string parameters = string.Join(",", Enumerable.Repeat("?", keys.Length));
            var rows = await database.QueryAsync<Entry>($"""
                SELECT t.Id, t.Expression, t.Reading, t.Rules, t.Score, t.Sequence, d.Priority,
                       CASE WHEN EXISTS (
                           SELECT 1 FROM json_each(CASE WHEN json_valid(t.GlossaryJson) THEN t.GlossaryJson ELSE '[]' END)
                           WHERE type = 'array'
                       ) THEN t.GlossaryJson END AS LinkedGlossary
                FROM YomitanTerms t JOIN YomitanDictionaries d ON d.Id = t.DictionaryId
                WHERE d.Enabled = 1 AND (t.Expression IN ({parameters}) OR t.Reading IN ({parameters}))
                """, keys.Concat(keys).Cast<object>().ToArray());
            foreach (var row in rows)
            {
                row.SplitLinks();
                Index(row.Expression, row);
                if (row.Reading != row.Expression) Index(row.Reading, row);
            }
        }
        return entries;
    }
}
