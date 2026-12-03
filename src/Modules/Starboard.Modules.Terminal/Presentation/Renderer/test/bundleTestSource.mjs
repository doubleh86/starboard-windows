import { readFile } from "node:fs/promises";
import { dirname, extname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { build } from "esbuild";

export function bundleTestSource(entryUrl, {
  globalName, platform = "browser", entryExports = "", xtermSource, plugins = [],
}) {
  const entryPath = fileURLToPath(entryUrl);
  const namespace = "test-source";
  return build({
    entryPoints: [entryPath],
    bundle: true,
    write: false,
    format: "iife",
    globalName,
    platform,
    plugins: [...plugins, {
      name: namespace,
      setup(builder) {
        builder.onResolve({ filter: /.*/ }, ({ kind }) =>
          kind === "entry-point" ? { path: entryPath, namespace } : undefined);
        builder.onResolve({ filter: /^\.\.?\//, namespace }, ({ path, importer }) => ({
          path: resolve(dirname(importer), extname(path) ? path : `${path}.ts`),
          namespace,
        }));
        if (xtermSource) {
          builder.onResolve({ filter: /^(browser|common|vs)\//, namespace }, ({ path }) => ({
            path: fileURLToPath(new URL(`${path}.ts`, xtermSource)),
            namespace,
          }));
        }
        builder.onLoad({ filter: /.*/, namespace }, async ({ path }) => {
          const source = await readFile(path, "utf8");
          return {
            contents: path === entryPath ? `${source}\n${entryExports}` : source,
            loader: path.endsWith(".css") ? "empty" : "ts",
          };
        });
      },
    }],
  });
}
