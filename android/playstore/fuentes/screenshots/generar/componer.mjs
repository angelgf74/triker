// Monta las capturas de la ficha (titular arriba, pantalla de la app debajo) a 1080x2160.
// Las pantallas sin titular están en crudas/ (1080x2100, de capture_screenshots.py).
// Uso: node componer.mjs   (deja el resultado en ../../../listing/es-ES/images/phoneScreenshots/)
import { execFileSync } from 'node:child_process';
import { mkdirSync, writeFileSync, rmSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const AQUI = dirname(fileURLToPath(import.meta.url)).replaceAll('\\', '/');
const SALIDA = resolve(AQUI, '../../../listing/es-ES/images/phoneScreenshots').replaceAll('\\', '/');
const TMP = `${AQUI}/tmp`;
const CHROME = 'C:/Program Files/Google/Chrome/Application/chrome.exe';

const TEXTOS = [
  ['Triker, el juego de cartas', 'Letras, figuras y colores en cada carta'],
  ['Descarta y mejora tu mano', 'Cambia las cartas que no te sirven'],
  ['Apuesta por tu jugada', 'Sube la apuesta o pasa'],
  ['Gana la mejor jugada', 'Contra amigos o contra bots'],
  ['Se aprende en un minuto', 'Las reglas, dentro del juego'],
];
const ACENTOS = ['#f2c037', '#7ee0a8', '#ff8fa3', '#7dd3fc', '#c4b5fd'];
// La captura (1080x2100) va a 880 px de ancho; se enseñan los primeros 1590 px de alto.
const ANCHO = 880, ALTO = 1590;

const pagina = (n, [titulo, sub]) => `<!doctype html><html lang="es"><meta charset="utf-8"><style>
  html, body { margin: 0; width: 1080px; height: 2160px; overflow: hidden; }
  body { background: radial-gradient(1300px 1000px at 50% 0%, #343a8a 0%, #1a1e4d 50%, #0b0d24 100%);
         font-family: "Segoe UI", Roboto, Arial, sans-serif; color: #fff; display: flex; flex-direction: column; align-items: center; }
  .texto { height: ${2160 - ALTO - 70}px; width: 980px; display: flex; flex-direction: column; justify-content: center; align-items: center; text-align: center; }
  h1 { margin: 0; font-size: 80px; line-height: 1.08; font-weight: 800; letter-spacing: -1px; text-wrap: balance; }
  h1::after { content: ''; display: block; width: 120px; height: 10px; border-radius: 5px; background: ${ACENTOS[n]}; margin: 24px auto 0; }
  p { margin: 22px 0 0; font-size: 44px; line-height: 1.15; font-weight: 600; color: #d9dcff; text-wrap: balance; }
  .movil { width: ${ANCHO}px; height: ${ALTO}px; border-radius: 44px; overflow: hidden;
           box-shadow: 0 0 0 4px rgba(255,255,255,.22), 0 30px 90px rgba(0,0,0,.55); background: #14173a; }
  .movil img { display: block; width: ${ANCHO}px; }
</style><body><div class="texto"><h1>${titulo}</h1><p>${sub}</p></div>
<div class="movil"><img src="file:///${AQUI}/crudas/${n + 1}.png"></div></body></html>`;

mkdirSync(TMP, { recursive: true });
TEXTOS.forEach((textos, n) => {
  const html = `${TMP}/${n + 1}.html`;
  writeFileSync(html, pagina(n, textos));
  execFileSync(CHROME, ['--headless=new', '--disable-gpu', '--hide-scrollbars', '--force-device-scale-factor=1',
    '--window-size=1080,2160', '--allow-file-access-from-files', `--screenshot=${SALIDA}/${n + 1}.png`, `file:///${html}`], { stdio: 'ignore' });
});
rmSync(TMP, { recursive: true, force: true });
console.log('montadas', TEXTOS.length);
