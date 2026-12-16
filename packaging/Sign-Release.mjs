import {createHash, createPrivateKey, createPublicKey, sign, verify} from 'node:crypto';
import {createReadStream} from 'node:fs';
import {readFile, stat, writeFile} from 'node:fs/promises';
import {join} from 'node:path';

const [folder, tag] = process.argv.slice(2);
if (!/^v\d+\.\d+\.\d+(-preview)?$/.test(tag)) throw Error('Invalid release tag');
const Preview = tag.endsWith('-preview');
const key = createPrivateKey(process.env.CALLJOT_RELEASE_KEY_V1);
delete process.env.CALLJOT_RELEASE_KEY_V1;
const pinned = createPublicKey(await readFile(new URL('release-v1.pub', import.meta.url)));
const plugins = JSON.parse((await readFile(join(folder, 'plugin-metadata.json'), 'utf8')).replace(/^\uFEFF/, ''));
const manifest = (await readFile(join(folder, 'SHA256SUMS'), 'utf8')).trimEnd();
const Assets = [];
for (const row of manifest.split(/\r?\n/)) {
    const [hex, Name] = row.split('  ');
    if (!/^CallJot[.a-zA-Z0-9-]+$/.test(Name)) throw Error('Invalid filename');
    const path = join(folder, Name);
    const hash = createHash('sha256');
    for await (const data of createReadStream(path)) hash.update(data);
    if (hash.digest('hex') !== hex) throw Error(`Digest mismatch for ${Name}`);
    const entry = plugins.find(plugin => plugin.Name === Name);
    Assets.push({...entry, Name, Size: (await stat(path)).size, Sha256: hex, Architecture: 'x64'});
}
if (Assets.length !== 11 || Assets.filter(asset => asset.PluginVersion).length !== 7) throw Error('Incomplete release');
const notes = await readFile(new URL('release-notes.md', import.meta.url), 'utf8');
const WeixinRules = JSON.parse(await readFile(new URL('../src/CallJot/Detection/weixin.rules.json', import.meta.url), 'utf8'));
const payload = Buffer.from(JSON.stringify({Version: tag.slice(1).replace(/-preview$/, ''), Preview, Notes: notes.trim(), Assets, WeixinClient: '4.2.1.52', WeixinRules}));
const signature = sign('sha256', payload, key);
if (!verify('sha256', payload, pinned, signature)) throw Error('Signing key does not match public key');
const envelope = JSON.stringify({Key:'v1',Payload:payload.toString('base64'),Signature:signature.toString('base64')});
await writeFile(join(folder, 'release-index.json'), envelope);
await writeFile(join(folder, 'SHA256SUMS'), `${manifest}\n${createHash('sha256').update(envelope).digest('hex')}  release-index.json\n`);
