// Makes the list of every file a Steam build of a game installs, for the helper's "Check my game" (src/Check.cs), and signs it
// with the same key as the helper's updates, so a helper only trusts a list made here.
//   node tools/game-files.mjs <game id> <steam app> <install folder> <out folder> <private key .pem>
// Reads the build number from <install folder>/steamapps/appmanifest_<app>.acf (or from the Steam library the folder is in),
// skips that steamapps folder (it is not part of the game), and writes <out>/<build>.json, <out>/<build>.json.sig and
// <out>/latest.json (the newest build number and when it was made; not signed, only a hint).
// Every file gets its size and SHA-256. Hashing all of a game's data takes a few minutes: it is done once per build.
import fs from "node:fs"; import path from "node:path"; import crypto from "node:crypto";
const [game, app, root, out, keyFile] = process.argv.slice(2);
if (!game || !/^\d+$/.test(app || "") || !root || !out || !keyFile) { console.error("usage: game-files.mjs <game> <app> <install folder> <out> <key.pem>"); process.exit(1); }
const acfs = [path.join(root, "steamapps", `appmanifest_${app}.acf`), path.join(root, "..", "..", `appmanifest_${app}.acf`)];
const acf = acfs.find((f) => fs.existsSync(f)); if (!acf) { console.error("no appmanifest_" + app + ".acf next to the game"); process.exit(1); }
const build = (/"buildid"\s+"(\d+)"/.exec(fs.readFileSync(acf, "utf8")) || [])[1]; if (!build) { console.error("no build number in " + acf); process.exit(1); }

const files = [];
(function walk(dir, rel) {
  for (const e of fs.readdirSync(dir, { withFileTypes: true }).sort((a, b) => a.name.localeCompare(b.name))) {
    const r = rel ? rel + "/" + e.name : e.name, full = path.join(dir, e.name);
    if (!rel && e.name.toLowerCase() === "steamapps") continue;
    if (e.isDirectory()) walk(full, r); else if (e.isFile()) files.push({ p: r, full });
  }
})(root, "");

// Only what Steam put there. On 17 December 2026 a file copied into the folder by hand two hours after the game's own went onto the
// list, and the helper told nearly every player that a game file was missing. Steam writes the build's files, then its appmanifest:
// a file newer than that (ten minutes' grace) is not Steam's, and no list is made until somebody has looked.
const steamDone = Number((/"LastUpdated"\s+"(\d+)"/.exec(fs.readFileSync(acf, "utf8")) || [])[1] || 0) * 1000;
const strange = steamDone ? files.filter((f) => fs.statSync(f.full).mtimeMs > steamDone + 600e3).map((f) => f.p) : [];
if (strange.length) { console.error(`not Steam's (newer than the build itself), no list made:\n  ${strange.slice(0, 20).join("\n  ")}`); process.exit(2); }

const sha = (f) => new Promise((ok, bad) => { const h = crypto.createHash("sha256"); fs.createReadStream(f, { highWaterMark: 4 << 20 }).on("data", (d) => h.update(d)).on("end", () => ok(h.digest("hex"))).on("error", bad); });
let done = 0, bytes = 0; const t0 = Date.now();
for (const f of files) { const st = fs.statSync(f.full); f.s = st.size; f.h = await sha(f.full); bytes += st.size; if (++done % 50 === 0) console.log(`${done}/${files.length} files, ${(bytes / 1e9).toFixed(1)} GB, ${((Date.now() - t0) / 1000).toFixed(0)} s`); }

const list = Buffer.from(JSON.stringify({ game, app: +app, build: +build, made: new Date().toISOString(), files: files.map(({ p, s, h }) => ({ p, s, h })) }));
const sig = crypto.sign("sha256", list, { key: fs.readFileSync(keyFile), dsaEncoding: "der" }).toString("base64");
fs.mkdirSync(out, { recursive: true });
fs.writeFileSync(path.join(out, `${build}.json`), list); fs.writeFileSync(path.join(out, `${build}.json.sig`), sig);
fs.writeFileSync(path.join(out, "latest.json"), JSON.stringify({ build: +build, made: new Date().toISOString() }));
console.log(`${game} build ${build}: ${files.length} files, ${(bytes / 1e9).toFixed(1)} GB, list ${list.length} bytes, signed`);
