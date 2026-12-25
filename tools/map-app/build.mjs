// Bundles the map app into one self-contained document. `--check` exits 1 when the committed document is stale.
import { mkdir, readFile, writeFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import { build } from 'esbuild';

const here = fileURLToPath(new URL('.', import.meta.url));
const output = new URL('../../src/maf/AutoOrg.Server/Desktop/map-app.html', import.meta.url);
const maxBytes = 2 * 1024 * 1024;

const { outputFiles } = await build({
  absWorkingDir: here,
  entryPoints: ['main.js', 'map-app.css'],
  outdir: 'out',
  write: false,
  bundle: true,
  minify: true,
  format: 'iife',
  platform: 'browser',
  target: ['chrome120', 'safari17', 'firefox121'],
  charset: 'ascii',
  legalComments: 'eof',
  logLevel: 'warning',
});
const text = extension => outputFiles.find(file => file.path.endsWith(extension)).text.trimEnd();
const script = text('.js'), style = text('.css');

// Inline content must not end its element early, evaluate strings or load anything.
for (const [name, source, pattern] of [
  ['script', script, /<\/script|<!--|\beval\(|\bnew Function\b|\bimport\(/i],
  ['style', style, /<\/style|url\(|@import|image-set\(/i],
]) {
  const match = pattern.exec(source);
  if (match) throw new Error(`The ${name} contains ${JSON.stringify(source.slice(Math.max(0, match.index - 60), match.index + 60))}`);
}

const html = `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Organization map</title>
<style>${style}</style>
</head>
<body>
<div id="app"></div>
<script>${script}</script>
</body>
</html>
`;
const bytes = Buffer.byteLength(html);
if (bytes > maxBytes) throw new Error(`The document is ${bytes} bytes. The limit is ${maxBytes}.`);

if (process.argv.includes('--check')) {
  const committed = await readFile(output, 'utf8').catch(() => '');
  if (committed.replaceAll('\r\n', '\n') !== html) {
    console.error('src/maf/AutoOrg.Server/Desktop/map-app.html is stale. Run: npm ci && npm run build (in tools/map-app)');
    process.exit(1);
  }
  console.log(`map-app.html is up to date (${bytes} bytes).`);
} else {
  await mkdir(new URL('.', output), { recursive: true });
  await writeFile(output, html);
  console.log(`Wrote map-app.html (${bytes} bytes).`);
}
