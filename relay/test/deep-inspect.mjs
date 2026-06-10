import puppeteer from "puppeteer-core";
const browser = await puppeteer.connect({ browserURL: "http://127.0.0.1:9223", defaultViewport: null });
const pages = await browser.pages();
let board = null;
for (const p of pages) { try { if (await p.evaluate(() => !!document.querySelector(".ax-shell"))) { board = p; break; } } catch {} }
if (!board) { console.log("no board"); process.exit(2); }
const info = await board.evaluate(() => {
  const all = Array.from(document.querySelectorAll("script"));
  const html = document.documentElement.outerHTML;
  return {
    scriptCount: all.length,
    scriptKinds: all.map(s => ({ src: s.src || null, type: s.type || "(js)", len: (s.textContent||"").length })).slice(0, 12),
    echartsMentions: (html.match(/echarts/gi) || []).length,
    headHasEchartsTag: /<script[^>]*echarts/i.test(document.head.innerHTML),
    docLength: html.length,
    firstHeadChunk: document.head.innerHTML.slice(0, 400),
    nestedHtmlTags: (html.match(/<html/gi) || []).length,
    axBoardType: typeof window.axBoard,
  };
});
console.log(JSON.stringify(info, null, 1));
await browser.disconnect();
