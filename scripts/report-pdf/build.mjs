// Builds docs/report.pdf from docs/report.md.
//   cd scripts/report-pdf; npm ci; npm run build
// Markdown -> HTML with marked, Mermaid diagrams drawn by mermaid in the page, printed to PDF by a
// local Chrome or Edge through puppeteer-core (no browser is downloaded). Set CHROME_PATH to use
// another browser.
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { marked } from "marked";
import puppeteer from "puppeteer-core";

const here = dirname(fileURLToPath(import.meta.url));
const docs = resolve(here, "../../docs");
const source = join(docs, "report.md");
const output = join(docs, "report.pdf");

const browsers = [
  process.env.CHROME_PATH,
  "C:/Program Files/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
  "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
  "/usr/bin/google-chrome",
  "/usr/bin/chromium",
].filter(Boolean);
const executablePath = browsers.find((path) => existsSync(path));
if (!executablePath) throw new Error("No Chrome or Edge found: set CHROME_PATH");

const escape = (text) => text.replace(/[&<>]/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;" })[c]);
marked.use({
  renderer: {
    code({ text, lang }) {
      return lang === "mermaid"
        ? `<figure class="diagram"><pre class="mermaid">${escape(text)}</pre></figure>\n`
        : false; // default rendering for other code
    },
  },
});

const markdown = readFileSync(source, "utf8");
const title = markdown.match(/^# (.+)$/m)[1];
const html = `<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<base href="${pathToFileURL(docs + "/").href}">
<title>${escape(title)}</title>
<style>${readFileSync(join(here, "style.css"), "utf8")}</style>
</head>
<body>
${marked.parse(markdown)}
</body>
</html>`;

const work = mkdtempSync(join(tmpdir(), "report-pdf-"));
const page_file = join(work, "report.html");
writeFileSync(page_file, html);

const browser = await puppeteer.launch({ executablePath, args: ["--allow-file-access-from-files"] });
try {
  const page = await browser.newPage();
  await page.goto(pathToFileURL(page_file).href, { waitUntil: "load" });
  await page.addScriptTag({ path: join(here, "node_modules/mermaid/dist/mermaid.min.js") });
  await page.evaluate(async () => {
    mermaid.initialize({ startOnLoad: false, theme: "neutral", securityLevel: "strict",
      flowchart: { useMaxWidth: true, nodeSpacing: 30, rankSpacing: 35, wrappingWidth: 400 },
      sequence: { useMaxWidth: true }, er: { useMaxWidth: true } });
    await mermaid.run({ querySelector: ".mermaid" });
    document.querySelectorAll("body > div").forEach((d) => d.remove()); // mermaid's measuring box: would add a blank page
    await document.fonts.ready;
  });
  const failed = await page.$$eval(".mermaid", (nodes) => nodes.filter((n) => !n.querySelector("svg")).length);
  if (failed) throw new Error(`${failed} Mermaid diagram(s) were not drawn`);

  await page.pdf({
    path: output,
    format: "A4",
    printBackground: true,
    margin: { top: "18mm", bottom: "18mm", left: "16mm", right: "16mm" },
    displayHeaderFooter: true,
    headerTemplate: `<div style="font: 8px sans-serif; color: #888; width: 100%; padding: 0 16mm; text-align: right;">${escape(title)}</div>`,
    footerTemplate: `<div style="font: 8px sans-serif; color: #888; width: 100%; text-align: center;"><span class="pageNumber"></span> / <span class="totalPages"></span></div>`,
  });
  console.log(`wrote ${output}`);
} finally {
  await browser.close();
  rmSync(work, { recursive: true, force: true });
}
