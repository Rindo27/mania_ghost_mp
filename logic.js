/* Ghost MP local mania leaderboard logic. Pure functions, no network or DOM. */
(function (root, factory) {
  if (typeof module === 'object' && module.exports) {
    module.exports = factory();
  } else {
    root.GhostMpLogic = factory();
  }
})(typeof self !== 'undefined' ? self : this, function () {
  'use strict';

  var DEFAULT_SETTINGS = {
    helperUrl: 'http://127.0.0.1:24052',
    background: 'transparent',
    opacity: '0%',
    visibleRows: 8,
    showDate: true
  };

  var MANIA_MODE = 3;
  var PLAY_STATE = 2;
  var RESULT_STATE = 7;
  var ROW_PITCH = 135;
  var ROW_OFFSET = 15;
  var DEFAULT_VISIBLE_ROWS = 8;
  var MIN_VISIBLE_ROWS = 6;
  var MAX_VISIBLE_ROWS = 10;
  var CURRENT_COLOR = '#ff9d2e';
  var GHOST_COLORS = [
    '#ffb86b', '#ff7aa2', '#b69cff', '#6fe3a1',
    '#ffd166', '#7ed6ff', '#ff9f80', '#a8e06f', '#d9a6ff'
  ];

  function finiteNumber(value, fallback) {
    var n = Number(value);
    return Number.isFinite(n) ? n : (fallback || 0);
  }

  function clampInt(value, min, max, fallback) {
    var n = parseInt(value, 10);
    if (!Number.isFinite(n)) n = fallback;
    return Math.max(min, Math.min(max, n));
  }

  function normalizeMd5(value) {
    var md5 = String(value || '').trim().toLowerCase();
    return /^[a-f0-9]{32}$/.test(md5) ? md5 : '';
  }

  function hitNumber(hits, key) {
    if (!hits) return 0;
    return finiteNumber(hits[key], 0);
  }

  function sumJudged(hits) {
    return hitNumber(hits, 'geki') + hitNumber(hits, '300') + hitNumber(hits, 'katu') +
      hitNumber(hits, '100') + hitNumber(hits, '50') + hitNumber(hits, '0');
  }

  function normalizeHits(hits) {
    return {
      geki: hitNumber(hits, 'geki'),
      '300': hitNumber(hits, '300'),
      katu: hitNumber(hits, 'katu'),
      '100': hitNumber(hits, '100'),
      '50': hitNumber(hits, '50'),
      '0': hitNumber(hits, '0')
    };
  }

  // Same convention as osu!stable/tosu: ScoreV1 MAX and 300 are equal;
  // ScoreV2 gives MAX a 305 weight.
  function accuracyFromHits(hits, modsValue) {
    var total = sumJudged(hits);
    if (total <= 0) return 0;
    var isScoreV2 = (((finiteNumber(modsValue, 0) >>> 0) & 536870912) !== 0);
    var perfectWeight = isScoreV2 ? 305 : 300;
    var weighted = perfectWeight * hitNumber(hits, 'geki') + 300 * hitNumber(hits, '300') +
      200 * hitNumber(hits, 'katu') + 100 * hitNumber(hits, '100') + 50 * hitNumber(hits, '50');
    return (weighted / (perfectWeight * total)) * 100;
  }

  function modsToName(modsValue) {
    var mods = finiteNumber(modsValue, 0) >>> 0;
    if (!mods) return 'NM';
    var names = [];
    function has(bit) { return (mods & bit) !== 0; }
    var nc = has(512);
    var dt = has(64);
    var pf = has(16384);
    var sd = has(32);
    if (has(1)) names.push('NF');
    if (has(2)) names.push('EZ');
    if (has(8)) names.push('HD');
    if (has(16)) names.push('HR');
    if (sd && !pf) names.push('SD');
    if (nc) names.push('NC');
    else if (dt) names.push('DT');
    if (has(256)) names.push('HT');
    if (has(1024)) names.push('FL');
    if (has(4096)) names.push('SO');
    if (has(8192)) names.push('AP');
    if (pf) names.push('PF');
    if (has(2097152)) names.push('RD');
    if (has(536870912)) names.push('V2');
    if (has(1073741824)) names.push('MR');
    if (has(32768)) names.push('4K');
    if (has(65536)) names.push('5K');
    if (has(131072)) names.push('6K');
    if (has(262144)) names.push('7K');
    if (has(524288)) names.push('8K');
    if (has(16777216)) names.push('9K');
    if (has(67108864)) names.push('1K');
    if (has(268435456)) names.push('2K');
    if (has(134217728)) names.push('3K');
    return names.length ? names.join(' ') : 'NM';
  }

  function formatScore(value) {
    return Math.round(finiteNumber(value, 0)).toString().replace(/\B(?=(\d{3})+(?!\d))/g, ',');
  }

  function formatAccuracy(value) {
    return finiteNumber(value, 0).toFixed(2) + '%';
  }

  function formatShortDate(ms) {
    var n = finiteNumber(ms, 0);
    if (n <= 0) return '';
    var d = new Date(n);
    if (isNaN(d.getTime())) return '';
    function pad(v) { return v < 10 ? '0' + v : '' + v; }
    return pad(d.getMonth() + 1) + '-' + pad(d.getDate());
  }

  function colorForGhost(key) {
    var text = String(key || '');
    var hash = 0;
    for (var i = 0; i < text.length; i++) hash = ((hash << 5) - hash + text.charCodeAt(i)) | 0;
    hash = Math.abs(hash);
    return GHOST_COLORS[hash % GHOST_COLORS.length];
  }

  function ghostMatchesCurrent(ghost, current, now) {
    if (!ghost || !current) return false;
    if (finiteNumber(ghost.score, -1) !== finiteNumber(current.score, -2)) return false;
    if (finiteNumber(ghost.maxCombo, -1) !== finiteNumber(current.comboMax, -2)) return false;
    if ((finiteNumber(ghost.mods, 0) >>> 0) !== (finiteNumber(current.mods, 0) >>> 0)) return false;
    var a = ghost.hits || {};
    var b = current.hits || {};
    var keys = ['geki', '300', 'katu', '100', '50', '0'];
    for (var i = 0; i < keys.length; i++) {
      if (finiteNumber(a[keys[i]], -1) !== finiteNumber(b[keys[i]], -2)) return false;
    }
    var playedAt = finiteNumber(ghost.playedAtMs, 0);
    return playedAt > 0 && now >= playedAt - 120000 && now - playedAt <= 20 * 60 * 1000;
  }

  function removeCurrentGhost(ghosts, current, now, seenGhostIds) {
    var matchIndex = -1;
    var bestTime = -Infinity;
    for (var i = 0; i < ghosts.length; i++) {
      if (seenGhostIds && seenGhostIds.has(ghosts[i].id)) continue;
      if (ghostMatchesCurrent(ghosts[i], current, now)) {
        var t = finiteNumber(ghosts[i].playedAtMs, 0);
        if (matchIndex < 0 || t > bestTime) {
          matchIndex = i;
          bestTime = t;
        }
      }
    }
    if (matchIndex < 0) return ghosts.slice();
    var copy = ghosts.slice();
    copy.splice(matchIndex, 1);
    return copy;
  }

  function progressAtTime(ghost, live, fallback) {
    var times = ghost.judgementTimesMs;
    if (!Number.isFinite(live) || !Array.isArray(times) || !Array.isArray(ghost.scoreCurve) ||
        times.length !== ghost.scoreCurve.length) return fallback;
    // Index zero is the pre-play value. Find the last settled judgement,
    // including every event in a chord, without assuming forward playback.
    var low = 1, high = times.length;
    while (low < high) {
      var mid = Math.floor((low + high) / 2);
      if (times[mid] <= live) low = mid + 1;
      else high = mid;
    }
    return low - 1;
  }

  function ghostScoreAt(ghost, progress) {
    var curve = ghost && Array.isArray(ghost.scoreCurve) ? ghost.scoreCurve : [];
    if (!curve.length) return finiteNumber(ghost && ghost.score, 0);
    var index = Math.max(0, Math.min(curve.length - 1, Math.round(finiteNumber(progress, 0))));
    return finiteNumber(curve[index], finiteNumber(ghost.score, 0));
  }

  function ghostAccuracyAt(ghost, progress) {
    // Use running accuracy when available. Legacy and replayless ghosts only
    // have a meaningful final accuracy.
    var curve = ghost && Array.isArray(ghost.accuracyCurve) ? ghost.accuracyCurve : [];
    if (!curve.length || ghost.curveType === 'linear') return finiteNumber(ghost && ghost.accuracy, 0);
    var index = Math.max(0, Math.min(curve.length - 1, Math.round(finiteNumber(progress, 0))));
    return finiteNumber(curve[index], finiteNumber(ghost && ghost.accuracy, 0));
  }

  function compareParticipants(a, b) {
    var scoreDiff = finiteNumber(b.score, 0) - finiteNumber(a.score, 0);
    if (scoreDiff) return scoreDiff;
    // On a tie, keep the existing ghost above the live run, like an MP room tie.
    if (a.isCurrent !== b.isCurrent) return a.isCurrent ? 1 : -1;
    var finalDiff = finiteNumber(b.finalScore, 0) - finiteNumber(a.finalScore, 0);
    if (finalDiff) return finalDiff;
    return finiteNumber(b.playedAtMs, 0) - finiteNumber(a.playedAtMs, 0);
  }

  function buildViewModel(rawConfig, data, ghostState, nowInput) {
    var config = Object.assign({}, DEFAULT_SETTINGS, rawConfig || {});
    config.visibleRows = clampInt(config.visibleRows, MIN_VISIBLE_ROWS, MAX_VISIBLE_ROWS, DEFAULT_VISIBLE_ROWS);
    config.showDate = config.showDate !== false;
    var ghostCount = config.visibleRows - 1;
    var now = finiteNumber(nowInput, Date.now());

    if (!data || !data.state) return null;
    var stateNumber = finiteNumber(data.state.number, -1);
    if (stateNumber !== PLAY_STATE && stateNumber !== RESULT_STATE) return null;

    var beatmap = data.beatmap || {};
    if (!beatmap.mode || finiteNumber(beatmap.mode.number, -1) !== MANIA_MODE) return null;
    var md5 = normalizeMd5(beatmap.checksum);
    if (!md5) return null;

    var isResult = stateNumber === RESULT_STATE;
    var play = data.play || {};
    var results = data.resultsScreen || {};
    if (isResult && finiteNumber(results.score, 0) <= 0) return null;

    var hits = normalizeHits(isResult ? results.hits : play.hits);
    var judged = sumJudged(hits);
    var totalNotes = finiteNumber(ghostState && ghostState.totalNotes, 0);
    if (totalNotes <= 0 && beatmap.stats && beatmap.stats.objects) {
      totalNotes = finiteNumber(beatmap.stats.objects.total, 0);
    }
    if (totalNotes <= 0) {
      var ghostsForNotes = ghostState && Array.isArray(ghostState.ghosts) ? ghostState.ghosts : [];
      for (var n = 0; n < ghostsForNotes.length; n++) {
        totalNotes = Math.max(totalNotes, finiteNumber(ghostsForNotes[n].notes, 0));
      }
    }
    totalNotes = Math.max(totalNotes, judged);
    var progress = isResult ? totalNotes : Math.min(totalNotes, Math.max(0, judged));

    var mods = finiteNumber(isResult
      ? (results.mods && results.mods.number)
      : (play.mods && play.mods.number), 0) >>> 0;
    var liveAccuracy = finiteNumber(play.accuracy, NaN);
    if (!Number.isFinite(liveAccuracy)) liveAccuracy = accuracyFromHits(hits, mods);
    var accuracy = isResult ? finiteNumber(results.accuracy, 0) : liveAccuracy;
    if (!isResult && accuracy === 0 && judged > 0) accuracy = accuracyFromHits(hits, mods);
    var score = isResult ? finiteNumber(results.score, 0) : finiteNumber(play.score, 0);
    var comboMax = isResult ? finiteNumber(results.maxCombo, 0) : finiteNumber(play.combo && play.combo.max, 0);

    var current = {
      key: 'current',
      isCurrent: true,
      score: score,
      finalScore: score,
      accuracy: accuracy,
      comboMax: comboMax,
      mods: mods,
      hits: hits,
      playedAtMs: now
    };

    var ghosts = ghostState && Array.isArray(ghostState.ghosts) ? ghostState.ghosts.slice() : [];
    if (isResult) ghosts = removeCurrentGhost(ghosts, current, now, ghostState && ghostState.seenGhostIds);
    ghosts.sort(function (a, b) {
      var byScore = finiteNumber(b.score, 0) - finiteNumber(a.score, 0);
      if (byScore) return byScore;
      return finiteNumber(b.playedAtMs, 0) - finiteNumber(a.playedAtMs, 0);
    });
    ghosts = ghosts.slice(0, ghostCount);

    var participants = [];
    participants.push({
      key: 'current',
      isCurrent: true,
      score: score,
      finalScore: score,
      isResult: isResult,
      accuracy: accuracy,
      scoreText: formatScore(score),
      metricText: formatAccuracy(accuracy),
      badgeText: 'YOU',
      metaText: modsToName(mods),
      color: CURRENT_COLOR,
      playedAtMs: now
    });

    var live = ghostState && ghostState.progressMode === 'beatmapTime' && beatmap.time
      ? beatmap.time.live : undefined;
    for (var i = 0; i < ghosts.length; i++) {
      var ghost = ghosts[i];
      var index = isResult ? Number.MAX_SAFE_INTEGER : progressAtTime(ghost, live, progress);
      var liveScore = ghostScoreAt(ghost, index);
      var liveGhostAccuracy = ghostAccuracyAt(ghost, index);
      var meta = ghost.modsName || modsToName(ghost.mods);
      if (config.showDate) {
        var date = formatShortDate(ghost.playedAtMs);
        if (date) meta += (meta ? ' · ' : '') + date;
      }
      participants.push({
        key: 'g:' + finiteNumber(ghost.playedAtMs, 0) + ':' + finiteNumber(ghost.score, 0) + ':' + String(ghost.player || ''),
        isCurrent: false,
        score: liveScore,
        finalScore: finiteNumber(ghost.score, 0),
        isResult: false,
        accuracy: liveGhostAccuracy,
        scoreText: formatScore(liveScore),
        metricText: formatAccuracy(liveGhostAccuracy),
        badgeText: 'GHOST',
        metaText: meta,
        color: colorForGhost(ghost.playedAtMs + ':' + ghost.score + ':' + ghost.player),
        playedAtMs: finiteNumber(ghost.playedAtMs, 0)
      });
    }

    participants.sort(compareParticipants);
    var currentIndex = -1;
    for (var p = 0; p < participants.length; p++) {
      participants[p].rankText = '#' + (p + 1);
      participants[p].top = ROW_OFFSET + p * ROW_PITCH;
      if (participants[p].isCurrent) currentIndex = p;
    }

    return {
      visible: true,
      md5: md5,
      isResult: isResult,
      stateNumber: stateNumber,
      items: participants,
      currentIndex: currentIndex,
      visibleRows: config.visibleRows,
      ghostCount: ghostCount,
      progress: progress,
      totalNotes: totalNotes,
      historyError: ghostState && ghostState.error ? String(ghostState.error) : '',
      historyLoaded: !!(ghostState && ghostState.loaded)
    };
  }

  return {
    DEFAULT_SETTINGS: DEFAULT_SETTINGS,
    MANIA_MODE: MANIA_MODE,
    PLAY_STATE: PLAY_STATE,
    RESULT_STATE: RESULT_STATE,
    ROW_PITCH: ROW_PITCH,
    ROW_OFFSET: ROW_OFFSET,
    DEFAULT_VISIBLE_ROWS: DEFAULT_VISIBLE_ROWS,
    MIN_VISIBLE_ROWS: MIN_VISIBLE_ROWS,
    MAX_VISIBLE_ROWS: MAX_VISIBLE_ROWS,
    GHOST_COLORS: GHOST_COLORS,
    finiteNumber: finiteNumber,
    clampInt: clampInt,
    normalizeMd5: normalizeMd5,
    sumJudged: sumJudged,
    accuracyFromHits: accuracyFromHits,
    modsToName: modsToName,
    formatScore: formatScore,
    formatAccuracy: formatAccuracy,
    formatShortDate: formatShortDate,
    colorForGhost: colorForGhost,
    ghostMatchesCurrent: ghostMatchesCurrent,
    buildViewModel: buildViewModel
  };
});
