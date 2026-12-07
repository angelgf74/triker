// La analitica propia (WebAnalytics) solo en la web, no dentro de la app Android.
// La app no tiene un consentimiento para ella: el de la UMP es para los
// anuncios de Google, y servirse de ese «si» para otra cosa no vale. En la web
// el tracker no guarda ningun identificador (ni cookie ni localStorage), quita
// el ultimo byte de la IP y cambia los uuid de la ruta por :id: lo explica
// privacidad.html.
//
// La direccion del tracker va en el atributo data-tracker de esta etiqueta en
// index.html, no aqui: deploy/csp.mjs la lee de ahi para permitir su origen.
(function () {
    var yo = document.currentScript;
    var src = yo && yo.getAttribute('data-tracker');
    if (!src) return;
    // El puente de la app (ads.js, isAndroidApp) ya esta cuando corre este script.
    if (window.AndroidAds && typeof window.AndroidAds.showInterstitial === 'function') return;
    var s = document.createElement('script');
    s.src = src;
    s.async = true;
    document.body.appendChild(s);
})();
