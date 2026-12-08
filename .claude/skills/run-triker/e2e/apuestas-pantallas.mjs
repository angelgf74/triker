// Las pantallas del modo Apuestas que una ronda normal no enseña: el aviso de turno
// agotado en una apuesta, lo que ve un espectador, una ronda ganada sin enseñar, un
// bote repartido en un empate, un jugador eliminado (en la mesa y en los resultados)
// y el campeón. Las cuatro últimas no salen jugando: se retoca el estado que la
// página recibe por REST al recargar, con el hub cortado para que no lo pise el real
// (como empates.mjs). Eso prueba cómo se pintan, no la aritmética, que tiene tests en
// Triker.Tests/ApuestasTests.cs. En cada pantalla mide el contraste del texto y los
// controles de 44 px. Solo contra localhost; tarda unos 2 minutos (el turno agotado).
import { join } from 'node:path';
import { chromium, WEB, MOVIL, SHOTS, ok, espera, fallar, terminar, soloLocal, limpio, controlesCortos, sleep, textosSinContraste } from './lib/comun.mjs';
import { conCorte } from './lib/corte.mjs';

soloLocal();

const revisar = async (page, donde, foto) => {
  await page.mouse.move(0, 0);
  await page.waitForTimeout(450);
  const f = await textosSinContraste(page);
  ok(f.length === 0, `${donde}: todo el texto llega al contraste mínimo${f.length ? ' (no llegan: ' + f.join(' | ') + ')' : ''}`);
  const cortos = await controlesCortos(page);
  ok(cortos.length === 0, `${donde}: controles de 44 px o más${cortos.length ? ': ' + JSON.stringify(cortos) : ''}`);
  const scroll = await page.evaluate(() => document.documentElement.scrollWidth - innerWidth);
  ok(scroll <= 0, `${donde}: sin scroll horizontal (${scroll} px)`);
  await page.screenshot({ path: join(SHOTS, foto), fullPage: true });
};

const browser = await chromium.launch({ channel: 'chrome', headless: true });
const nuevaPagina = async (ctx, quien) => {
  const page = await ctx.newPage();
  page.on('pageerror', (e) => { if (!/ServiceWorker/.test(e.message)) console.log(`  [${quien} pageerror] ${e.message.slice(0, 160)}`); });
  await page.goto(WEB + '/', { waitUntil: 'load' });
  await page.waitForSelector('.lobby .game-title', { timeout: 90_000 });
  return page;
};

let ana, carla;
try {
  const ctxAna = await browser.newContext({ ...MOVIL });
  const red = await conCorte(ctxAna, { soloHub: true });
  ana = await nuevaPagina(ctxAna, 'Ana');
  await ana.fill('#nombre-jugador', 'Ana');
  await ana.click('.btn-new-game');
  await ana.selectOption('#modo-partida', 'Apuestas');
  await ana.fill('#nombre-partida', 'Pantallas e2e');
  await ana.click('.create-form .btn-primary');
  await ana.waitForSelector('.waiting-room', { timeout: 10_000 });
  for (let i = 0; i < 3; i++) await ana.click('.waiting-actions .btn-secondary');
  await ana.waitForFunction(() => document.querySelectorAll('.waiting-player').length === 4);
  await ana.click('.btn-start');

  console.log('== A. Se te acaba el tiempo en una apuesta ==');
  ok(await espera(ana.waitForSelector('.apuesta-controls', { timeout: 20_000 })), 'te toca apostar');
  // La barra de reacciones flota abajo; en tu turno no puede tapar tus controles, que
  // en apuestas bajan más (fila de fase, contador «Subida»). A 360x700 tapaba el contador
  // y a 360x640 el botón de apostar.
  const tamano = ana.viewportSize();
  for (const alto of [640, 700]) {
    await ana.setViewportSize({ width: 360, height: alto });
    await ana.evaluate(() => window.scrollTo(0, 0));
    await ana.waitForTimeout(250);
    const tapados = await ana.evaluate(() => {
      const barra = document.querySelector('.reaction-toolbar').getBoundingClientRect();
      return [...document.querySelectorAll('.my-area button, .my-area [role="button"]')]
        .filter((e) => { const r = e.getBoundingClientRect(); return r.height > 0 && r.bottom > barra.top && r.top < barra.bottom && r.right > barra.left && r.left < barra.right; })
        .map((e) => e.textContent.trim().replace(/\s+/g, ' ').slice(0, 20) || e.className);
    });
    ok(tapados.length === 0, `a 360x${alto}, en tu turno la barra de reacciones no tapa nada de tu zona${tapados.length ? ' (tapa: ' + tapados.join(' | ') + ')' : ''}`);
  }
  await ana.setViewportSize(tamano);
  const debia = await ana.locator('.btn-apuesta-principal').textContent();
  console.log(`  la acción principal era «${limpio(debia)}»; espero a que se agote el turno…`);
  ok(await espera(ana.waitForSelector('.timeout-banner', { timeout: 80_000 })), 'aparece el aviso de turno agotado');
  const aviso = limpio(await ana.textContent('.timeout-banner'));
  const esperado = /^Igualar/.test(limpio(debia)) ? 'igualaste la apuesta' : 'pasaste';
  ok(aviso.includes(`Se acabó tu tiempo: ${esperado}.`), `dice lo que hizo el servidor por ti («${aviso}»)`);
  ok(!/sin descartar/.test(aviso), 'y no habla de descartar, que no tocaba');
  if (await ana.locator('.apuesta-controls, .discard-controls').count() === 0) {
    const pos = await ana.evaluate(() => getComputedStyle(document.querySelector('.reaction-toolbar')).position);
    ok(pos === 'sticky', `fuera de tu turno la barra de reacciones vuelve a flotar (${pos})`);
  }
  await revisar(ana, 'mesa con el aviso de turno agotado', 'apx01-turno-agotado.png');

  console.log('== B. Lo que ve un espectador ==');
  const ctxCarla = await browser.newContext({ ...MOVIL });
  carla = await nuevaPagina(ctxCarla, 'Carla');
  await carla.fill('#nombre-jugador', 'Carla');
  await carla.click('.game-card:has-text("Pantallas e2e") .btn-spectate', { timeout: 10_000 });
  ok(await espera(carla.waitForSelector('.spectator-badge', { timeout: 15_000 })), 'entra como espectadora');
  ok(await espera(carla.waitForSelector('.other-player .op-fichas', { timeout: 10_000 })), 've las fichas de los jugadores');
  ok(await carla.locator('.apuesta-controls').count() === 0, 'y no tiene controles de apuesta');
  // Sin zona propia, el espectador necesita su fila de fase y bote (la de Ana, en su tapete).
  ok(await espera(carla.waitForSelector('.apuestas-espectador .apuestas-fase', { timeout: 10_000 })), 've la fase de la ronda');
  // Las dos pantallas se leen una tras otra y un bot puede apostar en medio: se
  // relee hasta que coinciden (o se agota el plazo), para no fallar sin motivo.
  const boteDe = (t) => /Bote (\d+)/.exec(t)?.[1];
  let filaCarla = '', filaAna = '', faseAna = '';
  for (let i = 0; i < 10; i++) {
    filaCarla = limpio(await carla.textContent('.apuestas-espectador'));
    filaAna = limpio(await ana.textContent('.my-area .apuestas-fila'));
    faseAna = limpio(await ana.textContent('.my-area .apuestas-fase'));
    if (boteDe(filaCarla) && boteDe(filaCarla) === boteDe(filaAna) && filaCarla.startsWith(faseAna)) break;
    await sleep(300);
  }
  ok(boteDe(filaCarla) && boteDe(filaCarla) === boteDe(filaAna), `y el mismo bote que el jugador («${filaCarla}» / «${filaAna}»)`);
  ok(filaCarla.startsWith(faseAna), 'y la misma fase');
  ok(!/Tienes/.test(filaCarla), 'sin «Tienes»: no tiene fichas');
  await revisar(carla, 'mesa vista por un espectador', 'apx02-espectador-mesa.png');

  // Ana acaba la ronda (pasa o iguala, y no cambia nada).
  const t0 = Date.now();
  while (Date.now() - t0 < 120_000 && await ana.locator('.results-view .rs-titular').count() === 0) {
    if (await ana.locator('.apuesta-controls .btn-apuesta-principal:not([disabled])').count() > 0) await ana.click('.btn-apuesta-principal').catch(() => {});
    else if (await ana.locator('.discard-controls .btn-pass').count() > 0) await ana.click('.discard-controls .btn-pass').catch(() => {});
    await sleep(400);
  }
  ok(await espera(carla.waitForSelector('.results-view .rs-titular', { timeout: 20_000 })), 'la espectadora ve los resultados');
  ok(await carla.locator('.continue-buttons .btn-primary').count() === 0, 'sin botón para seguir: no juega');
  await revisar(carla, 'resultados vistos por un espectador', 'apx03-espectador-resultados.png');
  await carla.click('.btn-leave').catch(() => {});
  await carla.click('.leave-confirm .btn-danger').catch(() => {});
  await espera(carla.waitForSelector('.lobby', { timeout: 10_000 }));

  // A partir de aquí, estados retocados: el hub de Ana se corta y cada recarga
  // pasa el estado por `retoque`.
  let retoque = null;
  await ana.route(/\/api\/games\/[0-9a-f-]{36}\?/, async (route) => {
    if (route.request().method() !== 'GET' || !retoque) return route.continue();
    const res = await route.fetch();
    const e = await res.json();
    retoque(e);
    await route.fulfill({ response: res, json: e });
  });
  await red.cortar();
  const conEstado = async (f, esperar) => {
    retoque = f;
    await ana.reload({ waitUntil: 'load' });
    await ana.waitForSelector(esperar, { timeout: 90_000 });
    await sleep(600);
  };
  const yoDe = (e) => e.players.find((p) => p.id === e.myPlayerId);
  const otrosDe = (e) => e.players.filter((p) => p.id !== e.myPlayerId);
  // Reparte `bote` entre `ganadores` y deja las fichas cuadradas (suman lo mismo).
  const cobrar = (e, ganadores, bote) => {
    for (const p of e.players) p.ganadoRonda = 0;
    const parte = Math.floor(bote / ganadores.length);
    ganadores.forEach((p, i) => { p.ganadoRonda = parte + (i === 0 ? bote % ganadores.length : 0); });
  };

  console.log("== C. Uno cobra sin enseñar ==");
  let ganador = null;
  await conEstado((e) => {
    const [g, ...resto] = otrosDe(e);
    ganador = g.name;
    for (const p of [yoDe(e), ...resto]) p.retirado = true;
    e.ganoSinEnsenar = true;
    e.results = [];
    cobrar(e, [g], 30);
  }, '.results-view .rs-titular');
  const titularC = limpio(await ana.textContent('.rs-titular'));
  ok(new RegExp(`${ganador} se lleva el bote de 30 fichas sin enseñar`).test(titularC), `el titular dice que cobra sin enseñar («${titularC}»)`);
  ok(/Nadie enseñó sus cartas/.test(limpio(await ana.textContent('.results-view'))), 'y explica que no hay manos que ver');
  ok(await ana.locator('.result-entry').count() === 0, 'no se enseña ninguna mano');
  await revisar(ana, 'resultados de una ronda ganada sin enseñar', 'apx04-sin-ensenar.png');

  console.log('== D. Bote repartido en un empate ==');
  let socio = null;
  await conEstado((e) => {
    const yo = yoDe(e), o = otrosDe(e).find((p) => e.results.some((r) => r.playerId === p.id));   // uno que enseñó (un bot pudo retirarse)
    socio = o.name;
    const mejor = e.results[0];
    for (const r of e.results) {
      if (r.playerId === yo.id || r.playerId === o.id) Object.assign(r, { handRank: mejor.handRank, handName: mejor.handName, rank: 1 });
      else r.rank = 3;
    }
    e.results.sort((a, b) => a.rank - b.rank);
    e.ganoSinEnsenar = false;
    cobrar(e, [yo, o], 31);
  }, '.results-view .rs-titular');
  const titularD = limpio(await ana.textContent('.rs-titular'));
  ok(new RegExp(`Te llevas 16 fichas del bote, a medias con ${socio}`).test(titularD), `te llevas tu parte con el resto, a medias con ${socio} («${titularD}»)`);
  const ganados = (await ana.locator('.rs-ganado').allTextContents()).map(limpio);
  ok(ganados.includes('+16') && ganados.includes('+15'), `cada empatado ve lo que cobra (${ganados.join(' ')})`);
  ok(await ana.locator('.result-entry.rank-1').count() === 2, 'los dos empatados van como ganadores');
  await revisar(ana, 'resultados con el bote repartido', 'apx05-empate.png');

  console.log('== E. Eliminado ==');
  await conEstado((e) => {
    const yo = yoDe(e);
    // Como hace el servidor al eliminar: el eliminado ya no decide.
    Object.assign(yo, { fichas: 0, eliminado: true, puesto: 4, wantsToContinue: true });
  }, '.results-view .rs-titular');
  ok(/Eliminado · acabas 4º en la partida/.test(limpio(await ana.textContent('.rs-mine'))), 'los resultados dicen que estás eliminado y tu puesto en la partida, no el de la mano');
  ok(await ana.locator('.continue-buttons .btn-primary:has-text("Siguiente ronda")').count() === 0, 'no te ofrecen otra ronda');
  ok(await ana.locator('.results-view button:has-text("Salir de la mesa")').count() === 1, 'sí salir de la mesa');
  ok(/Esperando a los demás jugadores/.test(limpio(await ana.textContent('.continue-section'))), 'y esperas a los que siguen jugando');
  ok(/eliminado · 4º/.test(limpio(await ana.textContent('.session-stats'))), 'la tabla de fichas te pone eliminado');
  await revisar(ana, 'resultados de un eliminado', 'apx06-eliminado-resultados.png');

  // Y en la mesa, con la ronda siguiente en juego: sin cartas y con el aviso.
  await conEstado((e) => {
    const yo = yoDe(e);
    e.status = 'Playing'; e.results = null; e.fase = 'PrimeraApuesta'; e.bote = 6;
    Object.assign(yo, { fichas: 0, eliminado: true, puesto: 4, hand: [], play: null, isCurrentTurn: false });
    for (const p of otrosDe(e)) Object.assign(p, { fichas: p.fichas || 100, ganadoRonda: 0 });
  }, '.apuestas-aviso');
  const avisoE = limpio(await ana.textContent('.apuestas-aviso'));
  ok(/Te has quedado sin fichas: terminas en el puesto 4/.test(avisoE), `la mesa te dice que estás fuera («${avisoE}»)`);
  ok(await ana.locator('.apuesta-controls').count() === 0, 'sin controles de apuesta');
  ok(await ana.locator('.hand-cards .card').count() === 0, 'y sin cartas');
  await revisar(ana, 'mesa de un eliminado', 'apx07-eliminado-mesa.png');

  console.log('== F. Campeón ==');
  await conEstado((e) => {
    const yo = yoDe(e);
    e.gameOver = true;
    Object.assign(yo, { fichas: 400, puesto: 1, eliminado: false });
    otrosDe(e).forEach((p, i) => Object.assign(p, { fichas: 0, eliminado: true, puesto: i + 2 }));
  }, '.champion-banner');
  const banner = limpio(await ana.textContent('.champion-banner'));
  ok(/Ana/.test(banner), `el aviso de campeón te nombra («${banner}»)`);
  ok(await ana.locator('.continue-buttons .btn-primary:has-text("Siguiente ronda")').count() === 0, 'la partida acabó: no hay otra ronda');
  await revisar(ana, 'resultados con campeón', 'apx08-campeon.png');

  console.log('== G. Debes fichas y subes ==');
  await conEstado((e) => {
    const yo = yoDe(e), i = e.players.indexOf(yo);
    e.status = 'Playing'; e.results = null; e.gameOver = false; e.fase = 'PrimeraApuesta';
    Object.assign(e, { bote: 14, apuestaMayor: 6, topeApuesta: 90, subidaMinima: 2, sePuedeSubir: true, currentTurnIndex: i,
      turnDeadline: new Date(Date.now() + 55_000).toISOString() });
    e.players.forEach((p) => Object.assign(p, { eliminado: false, retirado: false, puesto: null, fichas: 90, apuestaFase: 0, isCurrentTurn: false }));
    Object.assign(otrosDe(e)[0], { apuestaFase: 6, ultimaAccion: 'Subir' });
    Object.assign(yo, { isCurrentTurn: true, wantsToContinue: false });
  }, '.apuesta-controls');
  const boton = async () => limpio(await ana.textContent('.btn-apuesta-principal'));
  ok(await boton() === 'Igualar 6', `con la subida en 0, el botón iguala («${await boton()}»)`);
  ok(await ana.locator('.btn-retirarse').count() === 1, 'y se puede retirar');
  await ana.click('.btn-paso[aria-label="Subir más"]');
  ok(await boton() === 'Subir 2 · pones 8', `al subir dice lo que pones en total («${await boton()}»)`);
  // Retirarse y el dorado en la misma fila: retirarse a la izquierda con su
  // texto entero, el dorado con el resto y un hueco entre los dos.
  const caja = async (s) => ana.locator(s).boundingBox();
  let [ret, oro] = [await caja('.btn-retirarse'), await caja('.btn-apuesta-principal')];
  ok(Math.abs(ret.y - oro.y) < 1 && ret.x + ret.width <= oro.x, 'retirarse a la izquierda del dorado, en la misma fila');
  ok(oro.x - (ret.x + ret.width) >= 12, `separados por al menos 12 px (${Math.round(oro.x - ret.x - ret.width)})`);
  ok(oro.width > ret.width * 1.5, `el dorado es el más ancho (${Math.round(oro.width)} frente a ${Math.round(ret.width)})`);
  const unaLinea = (s) => ana.locator(s).evaluate((b) => {
    const r = document.createRange(); r.selectNodeContents(b);
    return r.getClientRects().length <= 1 && b.scrollWidth <= b.clientWidth;
  });
  ok(await unaLinea('.btn-retirarse'), '«Retirarse» cabe en una línea');
  // El texto más largo que puede salir: dos cifras en los dos números.
  for (let i = 0; i < 23; i++) await ana.click('.btn-paso[aria-label="Subir más"]');
  ok(await boton() === 'Subir 48 · pones 54', `subida grande («${await boton()}»)`);
  ok(await unaLinea('.btn-apuesta-principal'), 'y el dorado la dice en una línea, sin desbordarse');
  [ret, oro] = [await caja('.btn-retirarse'), await caja('.btn-apuesta-principal')];
  ok(Math.abs(ret.height - oro.height) < 1, `los dos botones igual de altos (${ret.height} y ${oro.height})`);
  await revisar(ana, 'mesa debiendo fichas, con una subida elegida', 'apx09-debes-y-subes.png');

  // Salir de verdad (con el estado real, para que la mesa se cierre).
  retoque = null;
  red.volver();
  await ana.reload({ waitUntil: 'load' });
  await ana.click('.results-view button:has-text("Salir de la mesa")', { timeout: 60_000 });
  ok(await espera(ana.waitForSelector('.lobby', { timeout: 10_000 })), 'sales de la mesa');
} catch (e) {
  fallar(e);
} finally {
  await browser.close();
}
terminar();
