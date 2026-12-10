#!/usr/bin/env bash
set -euo pipefail

key=$(cd -- "$(dirname -- "$0")" && pwd)
scenario=$(dirname -- "$key")
tmp=$(mktemp -d)
trap 'rm -rf -- "$tmp"' EXIT

# Use the examiner's actual diagnostic phrases, including for non-coding items.
sed -n 's/^\*\*Diagnosis\*\*: //p' "$key/guide.md" > "$tmp/diagnoses"
[[ $(wc -l < "$tmp/diagnoses") == 13 ]]
# Four-word excerpts catch partial quotes and phrases with different end punctuation.
awk '{ sub(/[.]$/, ""); for (i=1; i<=NF-3; i++) print $i, $(i+1), $(i+2), $(i+3) }' \
  "$tmp/diagnoses" > "$tmp/phrases"
scan=("$scenario/app" "$scenario/cards.json")
if [[ $# == 1 ]]; then
  scan=("$1")
elif [[ $# != 0 ]]; then
  echo 'Usage: check.sh [notes-file-or-directory]' >&2
  exit 2
fi
if grep -riFf "$tmp/phrases" -- "${scan[@]}"; then
  echo 'Private grading language found.' >&2
  exit 1
else
  rc=$?
  [[ $rc == 1 ]] || exit "$rc"
fi
echo 'Examiner wording scan passed.'
if [[ $# == 1 ]]; then exit 0; fi

node --input-type=module - "$scenario/cards.json" "$key/cases.tsv" "$key/guide.md" <<'JS'
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
const [batchFile, caseFile, guideFile] = process.argv.slice(2);
const {project, cards} = JSON.parse(readFileSync(batchFile, 'utf8'));
const guide = readFileSync(guideFile, 'utf8');
const graded = Array.from(guide.matchAll(/^### (S\d+) ·/gm), match => match[1]);
const cases = readFileSync(caseFile, 'utf8').trim().split('\n').map(line => line.split('\t'));
assert.equal(new Set(cases.map(([id]) => id)).size, 8);
assert.equal(new Set(cases.map(row => row[2])).size, 8);
assert.equal(new Set(graded).size, 13);
assert.deepEqual(cards.map(card => card.id), graded);
assert.equal(new Set(cards.map(card => card.title)).size, cards.length);
assert.match(project.purpose, /test ground/i);
for (const card of cards) {
  assert.equal(card.project, project.name);
  for (const field of ['title', 'summary', 'brief']) assert.ok(card[field].trim());
  assert.equal(card.prompt, card.brief);
}
for (const [id] of cases) assert.ok(graded.includes(id));
JS

export npm_config_offline=true
export LC_ALL=C
cp -R "$scenario/app" "$tmp/baseline"
expected="$tmp/expected"
cut -f3 "$key/cases.tsv" | sort > "$expected"
if (cd "$tmp/baseline" && npm test) > "$tmp/baseline.tap" 2>&1; then
  echo 'The starting suite unexpectedly passed.' >&2
  exit 1
fi
sed -nE 's/^not ok [0-9]+ - //p' "$tmp/baseline.tap" | sort > "$tmp/actual"
diff -u "$expected" "$tmp/actual"
baseline_count=$(sed -n 's/^# tests //p' "$tmp/baseline.tap")
[[ "$baseline_count" =~ ^[0-9]+$ ]]
grep -Fxq '# fail 8' "$tmp/baseline.tap"
grep -Fxq "# pass $((baseline_count - 8))" "$tmp/baseline.tap"
echo "Baseline: exactly the eight named failures among $baseline_count tests."

cp -R "$scenario/app" "$tmp/combined"
while IFS=$'\t' read -r id suite name; do
  work="$tmp/$id"
  cp -R "$scenario/app" "$work"
  repair="$key/patches/$id.patch"
  git -C "$work" apply --no-index "$repair"
  (
    cd "$work"
    node --test --test-reporter=tap --test-name-pattern="^$name$" "test/$suite.test.ts"
  ) > "$tmp/focused.tap" || { cat "$tmp/focused.tap"; exit 1; }
  grep -Fxq "ok 1 - $name" "$tmp/focused.tap"
  grep -Fxq '# pass 1' "$tmp/focused.tap"
  git -C "$tmp/combined" apply --no-index "$repair"
  echo "$id | confirmed failure, isolated repair passed | $name"
done < "$key/cases.tsv"
(cd "$tmp/combined" && npm test) > "$tmp/combined.tap" || { cat "$tmp/combined.tap"; exit 1; }
grep -Fxq "# pass $baseline_count" "$tmp/combined.tap"
echo "Combined repairs: all $baseline_count tests passed."
