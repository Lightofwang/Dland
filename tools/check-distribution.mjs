import { createReadStream, readFileSync, statSync } from 'node:fs';
import { createHash } from 'node:crypto';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { pipeline } from 'node:stream/promises';
import { createBrotliDecompress } from 'node:zlib';

export async function checkDistribution(dir, release = null) {
  const file = name => join(dir, name);
  const m = JSON.parse(readFileSync(file('update.json'), 'utf8'));
  const sums = readFileSync(file('SHA256SUMS.txt'), 'utf8').trim().split(/\r?\n/);
  const files = [['exe', 'Shima.exe'], ['br', 'Shima.exe.br'], ['setup', 'Shima-Setup.exe']];
  if (sums.length !== files.length || !(m.brSize < m.exeSize)) throw Error('Invalid distribution sizes or checksums');
  const urls = ['https://shima.miruku.tech/download/', 'https://github.com/Miruku-H/Shima/releases/download/']
    .flatMap(base => ['Shima.exe.br', 'Shima.exe'].map(name => base + m.tag + '/' + name));
  if (m.urls?.length !== urls.length || !urls.every(url => m.urls.includes(url))) throw Error('Unexpected update URLs');
  for (const [key, name] of files) {
    const size = m[key + 'Size'], hash = m[key + 'Sha256'];
    if (!Number.isSafeInteger(size) || size <= 0 || !/^[a-f0-9]{64}$/.test(hash) ||
        !sums.includes(hash + '  ' + name)) throw Error('Invalid manifest entry for ' + name);
    if (release) {
      const asset = release.assets.find(a => a.name === name);
      if (asset?.size !== size || asset.digest !== 'sha256:' + hash) throw Error('Remote mismatch for ' + name);
    } else {
      const h = createHash('sha256');
      await pipeline(createReadStream(file(name)), h);
      if (statSync(file(name)).size !== size || h.digest('hex') !== hash) throw Error('File mismatch for ' + name);
    }
  }
  if (!release) {
    const h = createHash('sha256');
    let total = 0;
    await pipeline(createReadStream(file('Shima.exe.br')), createBrotliDecompress(), async chunks => {
      for await (const chunk of chunks) {
        total += chunk.length;
        if (total > m.exeSize) throw Error('Brotli output exceeds executable size');
        h.update(chunk);
      }
    });
    if (total !== m.exeSize || h.digest('hex') !== m.exeSha256) throw Error('Brotli round trip mismatch');
  }
  console.log('Verified portable app, installer and compressed update' + (release ? ' (remote)' : ' including Brotli round trip'));
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  await checkDistribution(resolve(process.argv[2] || 'dist'));
}
