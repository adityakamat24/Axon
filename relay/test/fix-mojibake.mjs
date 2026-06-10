// One-shot repair: UTF-8 source read as ANSI and re-saved doubles multi-byte chars.
// Em-dash U+2014 (E2 80 94) became "â€”". Repair and report residue.
import { readFileSync, writeFileSync } from 'node:fs';
const EMDASH_MOJI = 'â€”';
const files = process.argv.slice(2);
for (const f of files) {
  let s = readFileSync(f, 'utf8');
  const before = s.split(EMDASH_MOJI).length - 1;
  s = s.split(EMDASH_MOJI).join('—');
  writeFileSync(f, s);
  const residue = (s.match(/â/g) || []).length;
  console.log(`${f.split(/[\\/]/).pop()}: fixed ${before} em-dashes, residual mojibake lead bytes: ${residue}`);
}
