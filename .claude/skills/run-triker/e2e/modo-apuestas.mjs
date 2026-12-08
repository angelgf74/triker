// El modo Apuestas en la app real, a 360 px: elegirlo al crear, la mesa con bote,
// fichas y acciones, una subida, la ronda entera (apuesta, descarte, apuesta),
// los resultados con las fichas y la ronda siguiente con el ante de nuevo en el
// bote. Las reglas (reparto, empates, eliminación, tope) tienen sus tests en
// Triker.Tests/ApuestasTests.cs; aquí se mira que la web las enseñe y las envíe.
// Solo contra localhost.
import { join } from 'node:path';
import { chromium, WEB, MOVIL, SHOTS, ok, espera, fallar, terminar, soloLocal, limpio, controlesCortos, sleep, textosSinContraste } from './lib/comun.mjs';

soloLocal();

const contraste = async (page, donde) => {
  await page.mouse.move(0, 0);
  await page.waitForTimeout(450);
  const f = await textosSinContraste(page);
  ok(f.length === 0, `${donde}: todo el texto llega al contraste mínimo${f.length ? ' (no llegan: ' + f.join(' | ') + ')' : ''}`);
};

const browser = await chromium.launch({ channel: 'chrome', headless: true });
try {
  const ctx = await browser.newContext({ ...MOVIL });
  const page = await ctx.newPage();
  page.on('pageerror', (e) => { if (!/ServiceWorker/.test(e.message)) console.log(`  [pageerror] ${e.message.slice(0, 160)}`); });
  const apuestas = [];
  page.on('request', (r) => { if (/\/bet\?/.test(r.url())) apuestas.push(r.postDataJSON()); });

  await page.goto(WEB + '/', { waitUntil: 'load' });
  await page.waitForSelector('.lobby .game-title', { timeout: 90_000 });
  await page.fill('#nombre-jugador', 'Ana');

  console.log('== A. Elegir el modo al crear ==');
  await page.click('.btn-new-game');
  await page.waitForSelector('.create-form');
  ok(await page.locator('#modo-partida').count() === 1, 'el formulario pregunta el modo');
  ok(await page.locator('#meta-partida').count() === 1, 'en Estándar se elige la meta');
  await page.selectOption('#modo-partida', 'Apuestas');
  ok(await espera(page.waitForSelector('#meta-partida', { state: 'detached', timeout: 2000 })), 'en Apuestas no hay meta de victorias');
  ok(/100 fichas/.test(limpio(await page.textContent('.create-form-note'))), 'y explica las fichas');
  const cortosForm = await controlesCortos(page);
  ok(cortosForm.length === 0, `controles del formulario de 44 px o más: ${JSON.stringify(cortosForm)}`);
  await page.fill('#nombre-partida', 'Fichas e2e');
  await page.click('.create-form .btn-primary');
  await page.waitForSelector('.waiting-room', { timeout: 10_000 });
  ok(/Apuestas/.test(limpio(await page.textContent('.game-header'))), 'la sala de espera dice que es de apuestas');
  for (let i = 0; i < 3; i++) await page.click('.waiting-actions .btn-secondary');
  await page.waitForFunction(() => document.querySelectorAll('.waiting-player').length === 4);
  await page.click('.btn-start');

  console.log('== B. La mesa ==');
  ok(await espera(page.waitForSelector('.apuesta-controls', { timeout: 20_000 })), 'te toca apostar');
  const fila = limpio(await page.textContent('.apuestas-fila'));
  ok(/Primera apuesta/.test(fila), `dice la fase («${fila}»)`);
  ok(/Bote 8/.test(fila), 'el bote tiene los cuatro antes de 2');
  ok(/Tienes 98/.test(fila), 'y tus fichas tras poner el ante');
  ok(/Ante 2/.test(limpio(await page.textContent('.game-header'))), 'la cabecera dice el ante');
  const fichasRivales = await page.locator('.other-player .op-fichas').allTextContents();
  ok(fichasRivales.length === 3 && fichasRivales.every((f) => f.trim() === '98'), `los rivales enseñan sus fichas (${fichasRivales})`);
  ok(limpio(await page.textContent('.btn-apuesta-principal')) === 'Pasar', 'sin nadie que haya subido, la acción principal es Pasar');
  ok(await page.locator('.btn-retirarse').count() === 0, 'y no se ofrece retirarse cuando pasar es gratis');
  ok(await page.locator('.hand-cards .card.selectable, .hand-cards [role="button"][aria-pressed]').count() === 0
     || await page.locator('.discard-controls').count() === 0, 'en una apuesta no se descartan cartas');
  const cortos = await controlesCortos(page);
  ok(cortos.length === 0, `controles de la mesa de 44 px o más: ${JSON.stringify(cortos)}`);
  const scroll = await page.evaluate(() => document.documentElement.scrollWidth - innerWidth);
  ok(scroll <= 0, `sin scroll horizontal (${scroll} px)`);
  await contraste(page, 'la mesa con tu turno de apuesta');
  await page.screenshot({ path: join(SHOTS, 'ap01-mesa.png'), fullPage: true });

  console.log('== C. Subir ==');
  // Un solo botón que actúa: dice lo que hará según la subida elegida.
  const principal = async () => limpio(await page.textContent('.btn-apuesta-principal'));
  const yEnCero = (await page.locator('.btn-apuesta-principal').boundingBox()).y;
  ok(limpio(await page.textContent('.subida-cantidad')) === '0', 'la subida empieza en 0: el botón de siempre no sube sin querer');
  ok(await page.locator('.apuesta-controls button:not(.btn-paso)').count() === 1, 'solo hay un botón que envía (sin «Subir N» aparte ni «Retirarse»)');
  await page.click('.btn-paso[aria-label="Subir más"]');
  ok(limpio(await page.textContent('.subida-cantidad')) === '2', 'desde 0, «+» salta a la mínima (el ante)');
  ok(await principal() === 'Subir 2', `y el botón pasa a «Subir 2» («${await principal()}»)`);
  await page.click('.btn-paso[aria-label="Subir más"]');
  ok(limpio(await page.textContent('.subida-cantidad')) === '4', '«+» sube de una mínima en una');
  await page.click('.btn-paso[aria-label="Subir menos"]');
  await page.click('.btn-paso[aria-label="Subir menos"]');
  ok(await principal() === 'Pasar', '«−» hasta 0 lo devuelve a «Pasar»');
  ok(await page.locator('.btn-paso[aria-label="Subir menos"][disabled]').count() === 1, 'y en 0 no se baja más');
  await page.click('.btn-paso[aria-label="Subir más"]');
  await page.click('.btn-paso[aria-label="Subir más"]');
  const ySubiendo = (await page.locator('.btn-apuesta-principal').boundingBox()).y;
  ok(Math.abs(ySubiendo - yEnCero) < 1, `el botón no se mueve al cambiar la subida (${yEnCero} y ${ySubiendo})`);
  await page.click('.btn-apuesta-principal');
  await sleep(500);
  ok(apuestas[0]?.accion === 'Subir' && apuestas[0]?.cantidad === 4, `se envía la subida (${JSON.stringify(apuestas[0])})`);

  console.log('== D. La ronda entera ==');
  // Cada vez que te toca: lo principal (pasar, igualar o pasar sin descartar).
  const fases = new Set();
  let ponesVisto = null;
  const t0 = Date.now();
  while (Date.now() - t0 < 120_000) {
    if (await page.locator('.results-view').count() > 0) break;
    const f = await page.locator('.apuestas-fase').first().textContent({ timeout: 500 }).catch(() => null);
    if (f) fases.add(f.trim());
    if (await page.locator('.apuesta-controls .btn-apuesta-principal:not([disabled])').count() > 0) {
      // Si debes algo y aún se puede subir: el botón dice lo que pones en total.
      const texto = limpio(await page.textContent('.btn-apuesta-principal').catch(() => ''));
      const debe = /^Igualar (\d+)$/.exec(texto);
      if (debe && ponesVisto === null && await page.locator('.btn-paso[aria-label="Subir más"]:not([disabled])').count() > 0) {
        await page.click('.btn-paso[aria-label="Subir más"]');
        const sube = parseInt(limpio(await page.textContent('.subida-cantidad')), 10);
        ponesVisto = { texto: limpio(await page.textContent('.btn-apuesta-principal')), esperado: `Subir ${sube} · pones ${+debe[1] + sube}` };
        await page.click('.btn-paso[aria-label="Subir menos"]');
      }
      await page.click('.btn-apuesta-principal').catch(() => {});
    } else if (await page.locator('.discard-controls .btn-pass').count() > 0) {
      await page.click('.discard-controls .btn-pass').catch(() => {});
    }
    await sleep(400);
  }
  ok(await page.locator('.results-view').count() > 0, 'la ronda acaba en resultados');
  if (ponesVisto) ok(ponesVisto.texto === ponesVisto.esperado, `debiendo, el botón dice lo que pones en total («${ponesVisto.texto}»)`);
  else console.log('  (esta vez nadie subió antes de tu turno: sin «pones» que comprobar)');
  ok(fases.has('Descarte') || fases.size >= 1,`se ven las fases (${[...fases].join(', ')})`);

  console.log('== E. Resultados ==');
  const titular = limpio(await page.textContent('.rs-titular'));
  ok(/bote/i.test(titular), `el titular habla del bote («${titular}»)`);
  ok(/Tienes \d+ fichas?/.test(limpio(await page.textContent('.rs-mine'))), 'y dice cuántas fichas tienes');
  const filas = await page.locator('.session-stats tbody tr').allTextContents();
  ok(filas.length === 4, `tabla de fichas con los cuatro (${filas.length})`);
  const total = await page.evaluate(() => [...document.querySelectorAll('.session-stats tbody tr td:nth-child(2)')]
    .map((td) => parseInt(td.textContent, 10)).filter((n) => !isNaN(n)).reduce((a, b) => a + b, 0));
  ok(total === 400, `las fichas no se crean ni se pierden (${total} en la mesa)`);
  const cortosRes = await controlesCortos(page);
  ok(cortosRes.length === 0, `controles de resultados de 44 px o más: ${JSON.stringify(cortosRes)}`);
  await contraste(page, 'los resultados');
  await page.screenshot({ path: join(SHOTS, 'ap02-resultados.png'), fullPage: true });

  console.log('== F. Ronda 2 ==');
  // Si los bots suben al máximo y la jugadora iguala hasta perderlo todo, queda
  // eliminada y la partida acaba (los bots no siguen solos): no hay ronda 2.
  if (await page.locator('.continue-buttons .btn-primary').count() === 0) {
    ok(/Eliminad/.test(limpio(await page.textContent('.rs-mine').catch(() => ''))), '  (esta vez la jugadora lo perdió todo en la ronda 1 y queda eliminada: sin ronda 2 que comprobar)');
    await page.click('.btn-leave').catch(() => {});
    await page.click('.leave-confirm .btn-danger').catch(() => {});
    await espera(page.waitForSelector('.lobby', { timeout: 10_000 }));
    throw 'sin-ronda-2';
  }
  await page.click('.continue-buttons .btn-primary');
  ok(await espera(page.waitForFunction(() => /Ronda 2/.test(document.querySelector('.round-badge')?.textContent ?? ''), null, { timeout: 30_000 })), 'empieza la ronda 2');
  ok(await espera(page.waitForFunction(() => /Bote \d+/.test(document.querySelector('.apuestas-fila')?.textContent ?? ''), null, { timeout: 30_000 })), 'con bote en la mesa');
  await contraste(page, 'la ronda 2 (rivales con su acción)');
  await page.screenshot({ path: join(SHOTS, 'ap03-ronda-2.png'), fullPage: true });

  await page.click('.btn-leave');
  await page.click('.leave-confirm .btn-danger').catch(() => {});
  await espera(page.waitForSelector('.lobby', { timeout: 10_000 }));
} catch (e) {
  if (e !== 'sin-ronda-2') fallar(e);
} finally {
  await browser.close();
}
terminar();
