// The page behind a dashboard link: asks for the page again, puts the new content in the place of the old one and goes on to
// the next dashboard. Written for old browsers too (screens in an office), so no library and no newer syntax.
(function () {
  'use strict';
  var everyMs = 60000; // a link that was revoked must disappear within a minute, also while one dashboard stays longer
  var againMs = 10000; // after no answer
  var key = /[?&]key=([^&#]*)/.exec(location.search);
  var stale = document.getElementById('stale');
  if (!key) return;

  var state = read(document.getElementById('view'));
  var shownSince = Date.now(), updated = new Date();
  plan(1000);

  function read(view) {
    function of(name) { return view.getAttribute('data-' + name); }
    return { number: +of('number'), count: +of('count'), ms: +of('seconds') * 1000, stay: of('stay') === '1', version: of('version') };
  }

  function rotates() { return state.count > 1 && !state.stay; }

  function plan(atLeast) {
    var left = rotates() ? state.ms - (Date.now() - shownSince) : everyMs;
    setTimeout(load, Math.min(everyMs, Math.max(atLeast, left)));
  }

  function load() {
    var next = rotates() && Date.now() - shownSince >= state.ms - 500 ? state.number % state.count + 1 : state.number;
    var address = location.pathname + '?key=' + key[1] + '&n=' + next + (state.stay ? '&stay=1' : '');
    var request = new XMLHttpRequest();
    request.onload = function () {
      if (request.status === 404 || request.status === 403) { empty(); plan(everyMs); }
      else if (request.status === 200 && show(request.responseText, next, address)) plan(1000);
      else failed();
    };
    request.onerror = request.ontimeout = failed;
    request.open('GET', address);
    request.timeout = 20000;
    request.send();
  }

  // False when the answer is not a dashboard, for example the page of a proxy.
  function show(html, number, address) {
    var page = new DOMParser().parseFromString(html, 'text/html');
    var view = page.getElementById('view'), old = document.getElementById('view');
    if (!view) return false;
    var now = read(view);
    // After an update of TopFeed: script and style of the new version too.
    if (now.version !== state.version) { location.replace(address); return true; }
    if (now.number !== state.number || !old.firstChild) { shownSince = Date.now(); window.scrollTo(0, 0); }
    old.parentNode.replaceChild(document.importNode(view, true), old);
    document.body.setAttribute('data-theme', page.body.getAttribute('data-theme'));
    document.title = page.title;
    state = now;
    updated = new Date();
    stale.hidden = true;
    return true;
  }

  // The link is not valid any more (404), or this address may not open it any more (403): nothing stays on the screen.
  // It asks on, in case only a proxy said so.
  function empty() {
    document.getElementById('view').innerHTML = '';
    document.title = '';
    stale.hidden = true;
  }

  // TopFeed does not answer, for example during an update: the last picture stays, and says how old it is.
  function failed() {
    setTimeout(load, againMs);
    if (!document.getElementById('view').firstChild) return;
    stale.textContent = 'Not updated since ' + ('0' + updated.getHours()).slice(-2) + ':' + ('0' + updated.getMinutes()).slice(-2);
    stale.hidden = false;
  }
})();
