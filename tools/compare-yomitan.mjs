// Usage: node tools/compare-yomitan.mjs <path to an unpacked Yomitan extension>
// Generates a local test corpus from the installed reference, never ships the extension or its data.
import {spawnSync} from 'node:child_process';
import {randomUUID} from 'node:crypto';
import {mkdirSync, unlinkSync, writeFileSync} from 'node:fs';
import {join, resolve} from 'node:path';
import {fileURLToPath, pathToFileURL} from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const source = resolve(process.argv[2] ?? join(root, 'yomitan26.12.8.0_0'));
const load = (file) => import(pathToFileURL(join(source, 'js/language', file)));
const {japaneseTransforms} = await load('ja/japanese-transforms.js');
const {LanguageTransformer} = await load('language-transformer.js');
const transformer = new LanguageTransformer();
transformer.addDescriptor(japaneseTransforms);
const classes = Object.keys(japaneseTransforms.conditions).filter(k => japaneseTransforms.conditions[k].isDictionaryForm);
const groups = Object.values(japaneseTransforms.transforms);
const rules = groups.flatMap(t => t.rules).map(rule => {
    const ending = rule.isInflected.source.replace(/^\^|\$$/g, '');
    if (!['suffix', 'wholeWord'].includes(rule.type) || !rule.isInflected.test(ending)) {
        throw new Error('Unsupported reference rule ' + rule.isInflected);
    }
    return {ending, lemma: rule.deinflect(ending), whole: rule.type === 'wholeWord'};
});

const surfaces = new Set([
    'むくんで', 'むくんじゃった', '読んでいませんでした', '食べさせられなかった', '行かへんかった',
    '買うてもうた', '書かなきゃ', '話さされた', '来られませんでした', 'おっしゃいました', '読んどいた',
    '食べらんなかった', '聞きたくねぇ', '持ってんな', '分かんなきゃ', '信ぜざる', '取らんとした',
    '持って来ませんでした', '来ませんでした',
]);
// Exercise naked endings, stems, whole-word boundaries and stacked endings. Include invalid
// transitions too, so a permissive implementation fails on spurious candidates.
for (const inner of rules) {
    const stemmed = '試' + inner.ending;
    surfaces.add(inner.ending);
    surfaces.add(stemmed);
    const word = inner.whole ? inner.ending : stemmed;
    for (const outer of rules) {
        if (outer.whole || !word.endsWith(outer.lemma)) continue;
        surfaces.add(word.substring(0, word.length - outer.lemma.length) + outer.ending);
    }
}

const flags = classes.map(c => [c, transformer.getConditionFlagsFromPartsOfSpeech([c])]);
function expected(surface) {
    const forms = new Map();
    for (const {text, conditions, trace} of transformer.transform(surface)) {
        if (!text) continue;
        const tags = conditions === 0 ? ['*'] : flags.filter(([, f]) => (conditions & f) !== 0).map(([c]) => c);
        for (const tag of tags) {
            const key = text + '/' + tag;
            forms.set(key, Math.min(forms.get(key) ?? Infinity, trace.length));
        }
    }
    return [...forms].map(([term, depth]) => term + '/' + depth).sort();
}

const folder = join(root, 'Tests/obj');
mkdirSync(folder, {recursive: true});
const corpus = join(folder, 'yomitan-' + randomUUID() + '.jsonl');
const lines = [...surfaces].map(word => JSON.stringify({word, forms: expected(word)}));
console.log('Reference: ' + groups.length + ' groups, ' + rules.length + ' rules, ' + lines.length + ' distinct inputs');
writeFileSync(corpus, lines.join('\n'), {flag: 'wx'});
try {
    const run = spawnSync('dotnet', ['test', 'Tests/Tampo.Tests.csproj', '--filter', 'FullyQualifiedName~MatchesNativeJapaneseForms', '--nologo'], {
        cwd: root,
        env: {...process.env, TAMPO_YOMITAN_CORPUS: corpus},
        stdio: 'inherit',
    });
    if (run.error) throw run.error;
    process.exitCode = run.status ?? 1;
} finally {
    unlinkSync(corpus);
}
