// Capturas para la ficha de Play: 360x700 CSS a 3x = 1080x2100 (proporción 1,94).
// Uso, con los dos servidores de desarrollo arrancados: node capturas-ficha.mjs <carpeta>
// Orden en la ficha: 1-lobby, 2-tu-turno, 5-apuestas, 3-resultados, 4-ayuda-jugadas.
import { chromium } from 'playwright';
const WEB = 'https://localhost:7164/triker';
const OUT = process.argv[2];
const b = await chromium.launch({ channel: 'chrome' });
const nueva = async () => {
  const ctx = await b.newContext({ viewport: { width: 360, height: 700 }, deviceScaleFactor: 3, ignoreHTTPSErrors: true, locale: 'es-ES' });
  const p = await ctx.newPage();
  await p.goto(WEB + '/', { waitUntil: 'load' });
  await p.waitForSelector('.lobby .game-title', { timeout: 90_000 });
  await p.fill('#nombre-jugador', 'Ana');
  return p;
};
const foto = async (p, n) => { await p.mouse.move(0, 0); await p.waitForTimeout(700); await p.screenshot({ path: `${OUT}/${n}.png` }); };
const salir = async (p) => { await p.click('.btn-leave').catch(() => {}); await p.click('.leave-confirm .btn-danger').catch(() => {}); await p.waitForTimeout(800); await p.context().close(); };

// 1. Lobby con el abanico.
let p = await nueva();
await p.locator('#nombre-jugador').blur();
await foto(p, '1-lobby');

// 2 y 3. Tu turno contra bots, con dos cartas elegidas, y los resultados.
await p.click('.btn-play-now');
await p.waitForSelector('.turn-indicator.my-turn', { timeout: 30_000 });
await p.waitForFunction(() => document.querySelectorAll('.hand-cards .card.dealing').length === 0);
// Se descartan las cartas que no comparten nada con las demás (hasta 2), como haría
// un jugador; si todas forman parte de algo, la que menos comparte.
const elegidas = await p.evaluate(() => {
  const cs = [...document.querySelectorAll('.hand-cards .card')].map((c) => ({
    l: c.querySelector('.card-letter')?.textContent.trim(),
    f: c.querySelector('.card-figure')?.textContent.trim(),
    k: [...c.classList].find((x) => x.startsWith('color-')),
  }));
  const comparte = (i) => cs.filter((o, j) => j !== i && (o.l === cs[i].l || o.f === cs[i].f || o.k === cs[i].k)).length;
  return cs.map((_, i) => [i, comparte(i)]).sort((a, b) => a[1] - b[1]).slice(0, 2).filter(([, n], idx) => n === 0 || idx === 0).map(([i]) => i);
});
const cartas = p.locator('.hand-cards .card');
for (const i of elegidas) await cartas.nth(i).click();
await foto(p, '2-tu-turno');
await p.click('.btn-discard, .btn-pass');
await p.waitForSelector('.results-view .result-entry', { timeout: 60_000 });
await p.waitForTimeout(1500);
await foto(p, '3-resultados');
await salir(p);

// 4. Ayuda: la escala de jugadas.
p = await nueva();
await p.click('.btn-help');
await p.click('#help-tab-1');
await p.waitForSelector('#help-tab-1[aria-selected="true"]');
await foto(p, '4-ayuda-jugadas');
await p.context().close();

// 5. Modo apuestas: tu turno de apostar, cuando debes fichas si llega a pasar.
p = await nueva();
await p.click('.btn-new-game');
await p.selectOption('#modo-partida', 'Apuestas');
await p.fill('#nombre-partida', 'Mesa de fichas');
await p.click('.create-form .btn-primary');
await p.waitForSelector('.waiting-room', { timeout: 10_000 });
for (let i = 0; i < 3; i++) await p.click('.waiting-actions .btn-secondary');
await p.waitForFunction(() => document.querySelectorAll('.waiting-player').length === 4);
await p.click('.btn-start');
await p.waitForSelector('.apuesta-controls', { timeout: 30_000 });
await p.waitForFunction(() => document.querySelectorAll('.hand-cards .card.dealing').length === 0);
await p.evaluate(() => window.scrollTo(0, 90)); // arriba del todo la barra de reacciones tapa «Subida»
await foto(p, '5-apuestas');
await salir(p);
await b.close();
