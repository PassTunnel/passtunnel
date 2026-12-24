/* The download of the Windows page: asks GitHub's public API which release has the newest installer for Windows, and only
   when the button is clicked. Without scripts the button is a link to the list of releases. The rules are the app's
   (windows/PassTunnel.App/Live/Updates.cs): from the answer come only version numbers, never an address. */
(function () {
  'use strict';

  var API = 'https://api.github.com/repos/PassTunnel/passtunnel/releases?per_page=100&page=';
  var RELEASES = 'https://github.com/PassTunnel/passtunnel/releases';
  var PAGES = 5;
  var PATIENCE = 15000;
  var TAG = /^v((?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})(?:-beta\.[1-9][0-9]{0,3})?)$/;

  function fileOf(version) {
    return 'PassTunnel-' + version + '-Windows-x64.exe';
  }

  // A beta comes before its stable version.
  function isNewer(a, b) {
    var x = a.split(/\.|-beta\./).map(Number);
    var y = b.split(/\.|-beta\./).map(Number);
    for (var i = 0; i < 4; i++) {
      var difference = (i < x.length ? x[i] : Infinity) - (i < y.length ? y[i] : Infinity);
      if (difference > 0) return true;
      if (difference < 0) return false;
    }
    return false;
  }

  // The newest version with an installer for Windows, or null.
  function newest(releases) {
    var found = null;
    releases.forEach(function (release) {
      var match = release && typeof release.tag_name === 'string' && TAG.exec(release.tag_name);
      if (!match || release.draft || !Array.isArray(release.assets)) return;
      var version = match[1];
      if (release.prerelease && version.indexOf('-beta.') === -1) return;
      var has = release.assets.some(function (asset) { return asset && asset.name === fileOf(version); });
      if (has && (!found || isNewer(version, found))) found = version;
    });
    return found;
  }

  // The newest version of this page and all after it, or `found` when that is newer. A higher version can be on an older page.
  function ask(page, signal, found) {
    return window.fetch(API + page, { credentials: 'omit', referrerPolicy: 'no-referrer', signal: signal }).then(function (answer) {
      if (!answer.ok) throw new Error('GitHub answered ' + answer.status);
      return answer.json();
    }).then(function (releases) {
      if (!Array.isArray(releases)) throw new Error('not a list');
      var version = newest(releases);
      if (!version || (found && isNewer(found, version))) version = found;
      return releases.length < 100 || page === PAGES ? version : ask(page + 1, signal, version);
    });
  }

  var button = document.querySelector('[data-windows-download]');
  var status = document.querySelector('[data-windows-status]');
  if (!button || !status || !window.fetch || !window.AbortController) return;

  // TEXT, then a link if there is one, then a full stop.
  function say(text, label, url) {
    status.textContent = text;
    if (!label) return;
    var link = document.createElement('a');
    link.className = 'text-link';
    link.href = url;
    link.textContent = label;
    status.appendChild(link);
    status.appendChild(document.createTextNode('.'));
  }

  var busy = false;
  button.addEventListener('click', function (event) {
    // Opening the list of releases in a new tab stays possible.
    if (event.ctrlKey || event.metaKey || event.shiftKey) return;
    event.preventDefault();
    if (busy) return;
    busy = true;
    say('Asking GitHub for the newest version…');
    var stop = new window.AbortController();
    var timer = window.setTimeout(function () { stop.abort(); }, PATIENCE);
    ask(1, stop.signal, null).then(function (version) {
      if (!version) {
        say('There is no version for Windows to download yet. New ones appear in the ', 'list of releases', RELEASES);
        return;
      }
      say('Downloading PassTunnel ' + version + '. What is new and the hash of the file are in its ', 'release notes', RELEASES + '/tag/v' + version);
      window.location.assign(RELEASES + '/download/v' + version + '/' + fileOf(version));
    }).catch(function () {
      say('GitHub did not answer. Look for the newest version with “for Windows” in the ', 'list of releases', RELEASES);
    }).then(function () {
      window.clearTimeout(timer);
      busy = false;
    });
  });
})();
