// Signs a release of Callouts Helper, so installed helpers accept it as an update (see src/Updater.cs).
//   node tools/sign-release.mjs <folder with CalloutsHelper.exe> <version> <private key .pem>
// Writes CalloutsHelper.json and CalloutsHelper.json.sig next to the exe. Upload all three to the GitHub release.
// The private key never goes into the repository or a chat; it stays on the build machine.
import fs from "node:fs"; import path from "node:path"; import crypto from "node:crypto";
const [dir, version, keyFile] = process.argv.slice(2);
if (!dir || !/^\d+\.\d+\.\d+$/.test(version || "") || !keyFile) { console.error("usage: sign-release.mjs <dir> <x.y.z> <key.pem>"); process.exit(1); }
const exe = fs.readFileSync(path.join(dir, "CalloutsHelper.exe"));
const manifest = Buffer.from(JSON.stringify({ version, sha256: crypto.createHash("sha256").update(exe).digest("hex"), size: exe.length }));
const sig = crypto.sign("sha256", manifest, { key: fs.readFileSync(keyFile), dsaEncoding: "der" }).toString("base64");
fs.writeFileSync(path.join(dir, "CalloutsHelper.json"), manifest);
fs.writeFileSync(path.join(dir, "CalloutsHelper.json.sig"), sig);
console.log(`signed ${version}: ${exe.length} bytes`);
