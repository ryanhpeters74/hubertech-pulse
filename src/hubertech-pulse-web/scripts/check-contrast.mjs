// Verifies WCAG 2.1 AA contrast for every themed token pair by reading src/styles/tokens.css.
// Text pairs need >= 4.5:1; non-text UI boundaries and focus indicators need >= 3:1.
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const css = readFileSync(fileURLToPath(new URL('../src/styles/tokens.css', import.meta.url)), 'utf8');

function readTheme(selectorRegex) {
  const block = css.match(selectorRegex)?.[1];
  if (!block) throw new Error(`Theme block not found: ${selectorRegex}`);
  return Object.fromEntries([...block.matchAll(/--color-([\w-]+):\s*(#[0-9a-f]{6})\s*;/gi)].map((m) => [m[1], m[2]]));
}

const themes = {
  dark: readTheme(/:root,\s*:root\[data-theme='dark'\]\s*\{([^}]*)\}/),
  light: readTheme(/:root\[data-theme='light'\]\s*\{([^}]*)\}/),
};

const luminance = (hex) => {
  const [r, g, b] = [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16) / 255)
    .map((c) => (c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4));
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
};
const ratio = (a, b) => {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (hi + 0.05) / (lo + 0.05);
};

const backgrounds = ['canvas', 'surface', 'elevated'];
const checks = [
  ...['text', 'text-muted', 'accent', 'success', 'warning', 'danger-text'].flatMap((fg) =>
    backgrounds.map((bg) => ({ fg, bg, min: 4.5 }))),
  { fg: 'danger', bg: 'surface', min: 4.5 },
  { fg: 'on-accent', bg: 'accent', min: 4.5 },
  ...['border-strong', 'focus'].flatMap((fg) => backgrounds.map((bg) => ({ fg, bg, min: 3 }))),
  // Map pins and markers drawn over offline land polygons (non-text graphics).
  ...['success', 'warning', 'text-muted', 'accent', 'text'].map((fg) => ({ fg, bg: 'land', min: 3 })),
];

let failures = 0;
for (const [name, tokens] of Object.entries(themes)) {
  console.log(`\n${name} theme`);
  for (const { fg, bg, min } of checks) {
    const value = ratio(tokens[fg], tokens[bg]);
    const ok = value >= min;
    if (!ok) failures++;
    console.log(`  ${ok ? 'PASS' : 'FAIL'}  ${fg.padEnd(14)} on ${bg.padEnd(9)} ${value.toFixed(2).padStart(5)}:1  (min ${min}:1)`);
  }
}

if (failures) {
  console.error(`\n${failures} contrast check(s) failed.`);
  process.exit(1);
}
console.log('\nAll contrast checks passed.');
