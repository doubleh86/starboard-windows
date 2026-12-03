import { mkdir, readFile, writeFile } from "node:fs/promises";
import { basename, dirname, extname, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { build } from "esbuild";

const outputDirectory = new URL("./dist/", import.meta.url);
const xtermPackages = ["@xterm/xterm", "@xterm/addon-fit", "@xterm/addon-search", "@xterm/addon-web-links"];
const loaders = { ".ts": "ts", ".mjs": "js", ".css": "css" };

function installedPackage(name) {
  return new URL(`./node_modules/${name}/`, import.meta.url);
}

export async function buildRendererAssets() {
  const entryPath = fileURLToPath(new URL("./src/index.ts", import.meta.url));
  const packageEntries = new Map(await Promise.all(xtermPackages.map(async (name) => {
    const directory = installedPackage(name);
    const manifest = JSON.parse(await readFile(new URL("package.json", directory), "utf8"));
    return [name, fileURLToPath(new URL(manifest.module, directory))];
  })));
  packageEntries.set("@xterm/xterm/css/xterm.css", fileURLToPath(new URL("css/xterm.css", installedPackage("@xterm/xterm"))));

  const namespace = "renderer-source";
  const { outputFiles } = await build({
    entryPoints: [entryPath],
    bundle: true,
    write: false,
    format: "iife",
    minify: true,
    outfile: fileURLToPath(new URL("app.js", outputDirectory)),
    platform: "browser",
    sourcemap: false,
    target: ["chrome120"],
    plugins: [{
      name: namespace,
      setup(builder) {
        builder.onResolve({ filter: /.*/ }, ({ kind, path, importer }) => {
          if (kind === "entry-point") {
            return { path: entryPath, namespace };
          }
          if (/^\.\.?\//.test(path)) {
            return { path: resolve(dirname(importer), extname(path) ? path : `${path}.ts`), namespace };
          }
          const packagePath = packageEntries.get(path);
          return packagePath === undefined ? undefined : { path: packagePath, namespace };
        });
        builder.onLoad({ filter: /.*/, namespace }, async ({ path }) => ({
          contents: await readFile(path),
          loader: loaders[extname(path)],
        }));
      },
    }],
  });

  const licenses = await Promise.all(xtermPackages.map(async (name) => {
    const label = name === "@xterm/xterm" ? "xterm" : `xterm-${basename(name)}`;
    return [`${label}-LICENSE.txt`, await readFile(new URL("LICENSE", installedPackage(name)))];
  }));
  return new Map([
    ...outputFiles.map(({ path, contents }) => [basename(path), contents]),
    ["index.html", await readFile(new URL("./src/index.html", import.meta.url))],
    ...licenses,
  ]);
}

if (process.argv[1] !== undefined && pathToFileURL(process.argv[1]).href === import.meta.url) {
  const assets = await buildRendererAssets();
  await mkdir(outputDirectory, { recursive: true });
  await Promise.all([...assets].map(([name, contents]) => writeFile(new URL(name, outputDirectory), contents)));
}
