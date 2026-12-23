/* Runs in <head> before the page paints: applies the saved color theme (no flash) and marks that
   scripts run. "auto" follows prefers-color-scheme; main.js handles the theme button. Also names the
   visitor's system, "mac" or "windows", so that style.css can point out its download; nothing is sent. */
(function () {
  'use strict';
  var root = document.documentElement;
  var theme = 'auto';
  try {
    var saved = window.localStorage.getItem('passtunnel-theme');
    if (saved === 'light' || saved === 'dark') theme = saved;
  } catch (e) {
    /* Storage blocked: stay on auto. */
  }
  root.setAttribute('data-theme', theme);
  var agent = window.navigator.userAgent;
  if (/Windows NT/.test(agent)) root.setAttribute('data-os', 'windows');
  else if (/Macintosh/.test(agent) && !window.navigator.maxTouchPoints) root.setAttribute('data-os', 'mac');
  root.classList.add('js');
})();
