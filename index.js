/* Ghost MP: local osu!mania multiplayer against your past runs.
 * tosu v2 supplies live play data; GhostMpServer replays historical .osr inputs.
 */
(function () {
  'use strict';

  var Logic = window.GhostMpLogic;
  var config = Object.assign({}, Logic.DEFAULT_SETTINGS);
  var query = new URLSearchParams(window.location.search);
  var socket = null;

  var section = document.getElementById('leaderboard_section');
  var container = document.getElementById('rank_container');
  var rowElements = new Map();
  var latestData = null;
  var renderTimer = null;

  var ghostSeq = 0;
  var ghostState = newGhostState('');
  var lastRenderedState = -1;
  var lastPlayScore = 0;

  function newGhostState(key) {
    return {
      key: key || '',
      ghosts: [],
      total: 0,
      totalNotes: 0,
      loaded: false,
      error: '',
      loading: false,
      lastAttempt: 0
    };
  }

  function helperBase() {
    return String(config.helperUrl || '').trim().replace(/\/+$/, '');
  }

  function applyQueryOverrides() {
    if (query.has('helper')) config.helperUrl = query.get('helper');
    if (query.has('visibleRows')) config.visibleRows = query.get('visibleRows');
    if (query.has('showDate')) config.showDate = query.get('showDate') !== 'false' && query.get('showDate') !== '0';
    config.visibleRows = Logic.clampInt(config.visibleRows, Logic.MIN_VISIBLE_ROWS, Logic.MAX_VISIBLE_ROWS, Logic.DEFAULT_VISIBLE_ROWS);
  }

  function applyLayout() {
    var visibleRows = Logic.clampInt(config.visibleRows, Logic.MIN_VISIBLE_ROWS, Logic.MAX_VISIBLE_ROWS, Logic.DEFAULT_VISIBLE_ROWS);
    config.visibleRows = visibleRows;
    var height = visibleRows * Logic.ROW_PITCH + 5;
    var viewportHeight = window.innerHeight || 1440;
    section.style.height = height + 'px';
    section.style.top = Math.max(0, Math.round((viewportHeight - height) / 2)) + 'px';
  }

  function applyVisualSettings() {
    var background = 'rgba(0, 0, 0, 0)';
    if (config.background === 'white') background = 'rgba(255, 255, 255, 0.1)';
    if (config.background === 'black') background = 'rgba(0, 0, 0, 0.35)';
    document.documentElement.style.setProperty('--row-bg', background);

    var opacityText = String(config.opacity === undefined ? '0%' : config.opacity).trim();
    if (opacityText === '0%' || opacityText === '0' || opacityText === 'transparent') {
      section.style.background = 'transparent';
    } else if (opacityText.charAt(opacityText.length - 1) === '%') {
      var percent = Math.max(0, Math.min(100, parseFloat(opacityText)));
      if (!Number.isFinite(percent) || percent >= 100) section.style.background = 'black';
      else if (percent <= 0) section.style.background = 'transparent';
      else section.style.background = 'rgba(0, 0, 0, ' + (percent / 100).toFixed(3) + ')';
    } else {
      section.style.background = opacityText || 'transparent';
    }
    applyLayout();
  }

  function websocketUrl() {
    var override = query.get('ws');
    if (override) return override;
    var protocol = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
    var host = window.location.host || '127.0.0.1:24050';
    return protocol + '//' + host + '/websocket/v2';
  }

  function startWebSocket() {
    if (socket) return;
    socket = new ReconnectingWebSocket(websocketUrl());
    socket.onopen = function () {
      console.log('[ghost-mp] connected to tosu v2');
    };
    socket.onclose = function (event) {
      console.log('[ghost-mp] tosu websocket closed', event);
    };
    socket.onerror = function (error) {
      console.log('[ghost-mp] tosu websocket error', error);
    };
    socket.onmessage = function (event) {
      try {
        latestData = JSON.parse(event.data);
        scheduleRender();
      } catch (err) {
        console.log('[ghost-mp] invalid tosu message', err);
      }
    };
  }

  function hitWindowCsv(data) {
    var hw = data.beatmap && data.beatmap.stats && data.beatmap.stats.hitWindow;
    if (!hw) return '';
    var keys = ['perfect', 'great', 'good', 'ok', 'meh', 'miss'];
    var values = [];
    for (var i = 0; i < keys.length; i++) {
      var value = Number(hw[keys[i]]);
      if (!Number.isFinite(value) || value <= 0) return '';
      values.push(value);
    }
    return values.join(',');
  }

  function contextFromData(data) {
    if (!data || !data.state) return null;
    var stateNumber = Logic.finiteNumber(data.state.number, -1);
    if (stateNumber !== Logic.PLAY_STATE && stateNumber !== Logic.RESULT_STATE) return null;
    var beatmap = data.beatmap || {};
    if (!beatmap.mode || Logic.finiteNumber(beatmap.mode.number, -1) !== Logic.MANIA_MODE) return null;
    var md5 = Logic.normalizeMd5(beatmap.checksum);
    if (!md5) return null;
    var isResult = stateNumber === Logic.RESULT_STATE;
    var results = data.resultsScreen || {};
    if (isResult && Logic.finiteNumber(results.score, 0) <= 0) return null;

    var direct = data.directPath || {};
    var osuFile = String(direct.beatmapFile || '');
    if (!osuFile && direct.beatmapFolder && data.files && data.files.beatmap) {
      osuFile = String(direct.beatmapFolder) + '\\' + String(data.files.beatmap);
    }
    return {
      md5: md5,
      osuFile: osuFile,
      hw: hitWindowCsv(data),
      isResult: isResult,
      stateNumber: stateNumber
    };
  }

  function ghostKeyFor(context) {
    return context.md5 + '|' + context.osuFile + '|' + context.hw;
  }

  function ghostRequestLimit() {
    var visibleRows = Logic.clampInt(config.visibleRows, Logic.MIN_VISIBLE_ROWS, Logic.MAX_VISIBLE_ROWS, Logic.DEFAULT_VISIBLE_ROWS);
    return Math.min(16, visibleRows); // one extra candidate for result-screen deduplication
  }

  function startGhostFetch(context) {
    var base = helperBase();
    ghostState.loading = true;
    ghostState.lastAttempt = Date.now();
    if (!base) {
      ghostState.loading = false;
      ghostState.error = 'helper URL is empty';
      return;
    }
    if (!context.osuFile) {
      ghostState.loading = false;
      ghostState.error = 'tosu did not expose directPath.beatmapFile';
      return;
    }

    var requestSeq = ++ghostSeq;
    var requestKey = ghostState.key;
    var url = base + '/api/ghosts?md5=' + encodeURIComponent(context.md5) +
      '&osu=' + encodeURIComponent(context.osuFile) +
      '&limit=' + encodeURIComponent(ghostRequestLimit());
    if (context.hw) url += '&hw=' + encodeURIComponent(context.hw);

    fetch(url, { cache: 'no-store' }).then(function (response) {
      if (!response.ok) throw new Error('ghost service HTTP ' + response.status);
      return response.json();
    }).then(function (json) {
      if (requestSeq !== ghostSeq || requestKey !== ghostState.key) return;
      if (!json || json.ok !== true) throw new Error((json && json.error) || 'invalid ghost response');
      ghostState.ghosts = Array.isArray(json.ghosts) ? json.ghosts : [];
      ghostState.total = Logic.finiteNumber(json.total, ghostState.ghosts.length);
      ghostState.totalNotes = Logic.finiteNumber(json.totalNotes, 0);
      ghostState.loaded = true;
      ghostState.error = '';
      ghostState.loading = false;
      scheduleRender();
    }).catch(function (err) {
      if (requestSeq !== ghostSeq || requestKey !== ghostState.key) return;
      ghostState.loaded = false;
      ghostState.loading = false;
      ghostState.error = (err && err.message) || 'ghost service offline';
      scheduleRender();
    });
  }

  function ensureGhosts(context, now, force) {
    var key = ghostKeyFor(context);
    if (force || ghostState.key !== key) {
      ghostSeq++;
      ghostState = newGhostState(key);
      startGhostFetch(context);
      return;
    }
    if (!ghostState.loading && ghostState.error && now - ghostState.lastAttempt >= 5000) {
      startGhostFetch(context);
    }
  }

  function escapeHtml(value) {
    return String(value === undefined || value === null ? '' : value)
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;')
      .replace(/'/g, '&#39;');
  }

  function rowMarkup(item, view) {
    var meta = item.metaText || '';
    if (view.historyError && !view.historyLoaded && item.isCurrent) {
      meta += (meta ? ' · ' : '') + 'OFFLINE';
    }
    var tagClass = item.isCurrent ? ' rank_tag_you' : '';
    return '' +
      '<div class="rank_no">' + escapeHtml(item.rankText) + '</div>' +
      '<div class="rank_body">' +
        '<div class="rank_score">' + escapeHtml(item.scoreText) + '</div>' +
        '<div class="rank_metric">' + escapeHtml(item.metricText) + '</div>' +
      '</div>' +
      '<div class="rank_meta">' + escapeHtml(meta) + '</div>' +
      '<div class="rank_tag' + tagClass + '">' + escapeHtml(item.badgeText) + '</div>';
  }

  function renderRows(view) {
    var desired = new Set(view.items.map(function (item) { return item.key; }));
    rowElements.forEach(function (el, key) {
      if (!desired.has(key)) {
        el.remove();
        rowElements.delete(key);
      }
    });

    view.items.forEach(function (item) {
      var el = rowElements.get(item.key);
      if (!el) {
        el = document.createElement('div');
        el.className = 'rank_box';
        el.dataset.key = item.key;
        container.appendChild(el);
        rowElements.set(item.key, el);
      }
      el.classList.toggle('current', !!item.isCurrent);
      el.style.setProperty('--row-accent', item.color);
      el.style.top = item.top + 'px';
      el.style.zIndex = item.isCurrent ? '2' : '1';
      var signature = [
        item.isCurrent,
        item.rankText,
        item.scoreText,
        item.metricText,
        item.badgeText,
        item.metaText,
        item.color,
        view.historyError && !view.historyLoaded
      ].join('\u001f');
      if (el.__signature !== signature) {
        el.__signature = signature;
        el.innerHTML = rowMarkup(item, view);
      }
    });

    section.style.opacity = '1';
  }

  function hideOverlay() {
    section.style.opacity = '0';
  }

  function livePlayScore(data) {
    return data && data.play ? Logic.finiteNumber(data.play.score, 0) : 0;
  }

  function render(now) {
    renderTimer = null;
    if (!latestData) {
      hideOverlay();
      return;
    }
    var context = contextFromData(latestData);
    if (!context) {
      hideOverlay();
      lastRenderedState = -1;
      lastPlayScore = 0;
      return;
    }

    var key = ghostKeyFor(context);
    var currentPlayScore = livePlayScore(latestData);
    var enteringPlay = context.stateNumber === Logic.PLAY_STATE && lastRenderedState !== Logic.PLAY_STATE;
    var retryDetected = context.stateNumber === Logic.PLAY_STATE && lastPlayScore > 10000 && currentPlayScore <= 1000;
    var firstResult = context.isResult && ghostState.key !== key;
    ensureGhosts(context, now, enteringPlay || retryDetected || firstResult);
    lastRenderedState = context.stateNumber;
    if (context.stateNumber === Logic.PLAY_STATE) lastPlayScore = currentPlayScore;

    var view = Logic.buildViewModel(config, latestData, ghostState, now);
    if (!view) {
      hideOverlay();
      return;
    }
    renderRows(view);
  }

  function scheduleRender() {
    if (renderTimer !== null) return;
    renderTimer = setTimeout(function () { render(Date.now()); }, 33);
  }

  function loadSettings() {
    return fetch('./setting/setting.json?t=' + Date.now(), { cache: 'no-store' })
      .then(function (response) {
        if (!response.ok) throw new Error('settings HTTP ' + response.status);
        return response.json();
      })
      .then(function (json) {
        if (json && typeof json === 'object') config = Object.assign({}, Logic.DEFAULT_SETTINGS, config, json);
      })
      .catch(function (err) {
        console.log('[ghost-mp] using default settings', err);
      });
  }

  applyQueryOverrides();
  applyVisualSettings();
  window.addEventListener('resize', function () {
    applyLayout();
    scheduleRender();
  });
  loadSettings().then(function () {
    applyQueryOverrides();
    applyVisualSettings();
    startWebSocket();
  });
})();
