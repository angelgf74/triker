// Comprobación en local del pie del lobby con el puente de la app Android
// simulado. «Privacidad» (la política) se ve siempre y abre privacidad.html.
// «Privacidad de los anuncios»: cuándo se ve, que mide 44 px y que abre el
// formulario. Y la analítica de la web: se carga en el navegador, nunca dentro
// de la app (js/analitica.js). Solo contra localhost.
import { join } from 'node:path';
import { chromium, WEB, MOVIL, SHOTS, ok, fallar, terminar, soloLocal } from './lib/comun.mjs';

soloLocal();

async function lobby(browser, puente) {
  const ctx = await browser.newContext({ ...MOVIL });
  const page = await ctx.newPage();
  const errores = [];
  page.on('pageerror', (e) => { if (!/ServiceWorker/.test(e.message)) errores.push(e.message); });
  if (puente) await page.addInitScript(puente);
  // La analítica no sale de la prueba: se anota y se corta.
  const analitica = [];
  await page.route(/webanalytics-api.angelgf.com.es/, (r) => { analitica.push(r.request().url()); return r.abort(); });
  await page.goto(WEB + '/', { waitUntil: 'load' });
  await page.waitForSelector('.lobby .game-title', { timeout: 90_000 });
  await page.waitForSelector('.loading', { state: 'detached', timeout: 10_000 }).catch(() => {});
  await page.waitForTimeout(500);
  return { page, errores, analitica };
}
const visible = (page) => page.locator('[data-ads-privacy]').isVisible();

const browser = await chromium.launch({ channel: 'chrome', headless: true });
try {
  console.log('== A. Navegador normal (sin app) ==');
  const a = await lobby(browser, null);
  ok(await a.page.locator('[data-ads-privacy]').count() === 1 && !await visible(a.page), 'el enlace no se ve');
  ok(a.analitica.some((u) => /tracker.js/.test(u)), 'la web carga la analítica');
  const politica = a.page.locator('.lobby-footer a[href="privacidad.html"]');
  ok(await politica.isVisible(), 'el enlace a la política de privacidad se ve, también fuera de la app');
  const cajaP = await politica.boundingBox();
  ok(cajaP.width >= 44 && cajaP.height >= 44, `y se toca con el dedo (${cajaP.width.toFixed(1)}×${cajaP.height.toFixed(1)})`);
  await politica.click();
  ok(await a.page.waitForURL(/privacidad.html$/, { timeout: 5000 }).then(() => true, () => false), 'y abre privacidad.html');
  ok(/Borrar tus datos/.test(await a.page.textContent('body')), 'que enlaza la página para borrar los datos');
  ok(a.errores.length === 0, `sin errores de página ${JSON.stringify(a.errores)}`);

  console.log('== B. App anterior a la 1.4.0 (puente sin los métodos nuevos) ==');
  const b = await lobby(browser, () => { window.AndroidAds = { showInterstitial() {} }; });
  ok(!await visible(b.page), 'el enlace no se ve');
  ok(b.analitica.length === 0, `dentro de la app no se carga la analítica (${b.analitica.length} peticiones)`);
  ok(b.errores.length === 0, `sin errores de página ${JSON.stringify(b.errores)}`);

  console.log('== C. App 1.4.0 ==');
  const c = await lobby(browser, () => {
    window.__obligatorias = false; window.__abierto = 0;
    window.AndroidAds = {
      showInterstitial() {},
      privacyOptionsRequired() { return window.__obligatorias; },
      showPrivacyOptions() { window.__abierto++; },
    };
  });
  ok(!await visible(c.page), 'mientras el consentimiento no es obligatorio (o aún no se sabe), no se ve');
  // Lo que hace la app cuando la UMP responde: avisa a la web.
  await c.page.evaluate(() => { window.__obligatorias = true; window.TrikerAds.refreshPrivacyLink(); });
  ok(await visible(c.page), 'cuando la app avisa de que es obligatorio, aparece');
  // Fuera de la app está oculto y diseno-movil no llega a medirlo: se mide aquí.
  ok(c.analitica.length === 0, 'tampoco en la app 1.4.0');
  ok(await c.page.locator('.lobby-footer a[href="privacidad.html"]').isVisible(), 'la política se ve también en la app');
  const caja = await c.page.locator('[data-ads-privacy]').boundingBox();
  ok(caja.width >= 44 && caja.height >= 44, `se toca con el dedo: al menos 44×44 px (${caja.width.toFixed(1)}×${caja.height.toFixed(1)})`);
  await c.page.fill('#nombre-jugador', 'Ana');   // fuerza a Blazor a repintar el lobby
  await c.page.click('.btn-refresh');
  await c.page.waitForTimeout(800);
  ok(await visible(c.page), 'y sigue ahí cuando Blazor repinta');
  await c.page.screenshot({ path: join(SHOTS, 'p01-enlace-privacidad.png'), fullPage: true });
  await c.page.click('[data-ads-privacy]');
  await c.page.waitForTimeout(300);
  ok(await c.page.evaluate(() => window.__abierto) === 1, 'al pulsarlo pide a la app el formulario de opciones');
  const scroll = await c.page.evaluate(() => document.documentElement.scrollWidth - innerWidth);
  ok(scroll <= 0, `sin scroll horizontal a 360 px (${scroll} px)`);

  console.log('== D. App 1.4.0 donde ya se sabía que es obligatorio (segunda sesión) ==');
  const d = await lobby(browser, () => {
    window.AndroidAds = { showInterstitial() {}, privacyOptionsRequired() { return true; }, showPrivacyOptions() {} };
  });
  ok(await d.page.locator('[data-ads-privacy]').waitFor({ state: 'visible', timeout: 5000 }).then(() => true, () => false), 'el enlace se ve al abrir el lobby, sin esperar aviso');
} catch (e) {
  fallar(e);
} finally {
  await browser.close();
}
terminar();
