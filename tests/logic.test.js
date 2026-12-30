const assert = require('node:assert/strict');
const Logic = require('../logic.js');

let passed = 0;
function test(name, fn) {
  fn();
  passed++;
  console.log('ok ' + passed + ' - ' + name);
}

const MD5 = 'e689e90f1fd427e2693f275cdad8d78b';
const now = 1790000000000;

test('Random is labelled on its own and alongside Mirror', () => {
  assert.equal(Logic.modsToName(1 << 21), 'RD');
  assert.equal(Logic.modsToName((1 << 21) | (1 << 30)), 'RD MR');
});

function hits(overrides) {
  return Object.assign({ geki: 0, '300': 0, katu: 0, '100': 0, '50': 0, '0': 0 }, overrides || {});
}

function allPerfect(count) {
  return hits({ geki: count });
}

function linearCurve(finalScore, total, factor) {
  const arr = [];
  for (let i = 0; i <= total; i++) arr.push(Math.round(finalScore * i / total));
  arr[total] = finalScore;
  return arr;
}

function ghost(score, playedAtMs, extra) {
  return Object.assign({
    player: '>><<',
    score: score,
    accuracy: 98.0,
    maxCombo: 10,
    notes: 10,
    mods: 0,
    modsName: 'NM',
    playedAtMs: playedAtMs,
    playedAt: new Date(playedAtMs).toISOString(),
    hits: allPerfect(10),
    scoreCurve: linearCurve(score, 10),
    accuracyCurve: linearCurve(100, 10)
  }, extra || {});
}

function beatmap(overrides) {
  return Object.assign({
    mode: { number: 3, name: 'mania' },
    checksum: MD5,
    stats: { objects: { total: 10 } }
  }, overrides || {});
}

function liveData(judged, score) {
  return {
    state: { number: 2, name: 'play' },
    beatmap: beatmap(),
    play: {
      playerName: 'Player',
      score: score,
      accuracy: 98.0,
      failed: false,
      hits: allPerfect(judged),
      combo: { current: judged, max: judged },
      mods: { number: 0 }
    },
    profile: { name: 'Player' },
    resultsScreen: { playerName: '', score: 0, hits: hits(), mods: { number: 0 } }
  };
}

function resultData(score, hitCounts) {
  const h = hitCounts || allPerfect(10);
  return {
    state: { number: 7, name: 'resultScreen' },
    beatmap: beatmap(),
    play: liveData(10, 10).play,
    profile: { name: 'Player' },
    resultsScreen: {
      playerName: 'Player',
      score: score,
      accuracy: 98.0,
      maxCombo: 10,
      hits: h,
      mods: { number: 0 }
    }
  };
}

function ghostState(ghosts, extra) {
  return Object.assign({
    key: MD5 + '|map.osu|',
    ghosts: ghosts,
    totalNotes: 10,
    total: ghosts.length,
    loaded: true,
    error: '',
    loading: false
  }, extra || {});
}

test('ghosts rise with judged progress and the live player re-ranks', () => {
  const ghosts = [
    ghost(1000, now - 30000),
    ghost(800, now - 20000),
    ghost(600, now - 10000)
  ];
  const state = ghostState(ghosts);
  const early = Logic.buildViewModel({}, liveData(5, 450), state, now);
  assert.deepEqual(early.items.map((i) => i.score), [500, 450, 400, 300]);
  assert.deepEqual(early.items.map((i) => i.rankText), ['#1', '#2', '#3', '#4']);
  assert.equal(early.currentIndex, 1);
  assert.equal(early.items[1].badgeText, 'YOU');
  assert.equal(early.items[0].badgeText, 'GHOST');
  assert.equal(early.progress, 5);

  const late = Logic.buildViewModel({}, liveData(8, 900), state, now);
  assert.deepEqual(late.items.map((i) => i.score), [900, 800, 640, 480]);
  assert.equal(late.currentIndex, 0);
  assert.equal(late.items[0].rankText, '#1');
});

test('ghost accuracy follows the reconstructed curve by progress and falls back to the recorded value', () => {
  const curve = [0, 100, 100, 90, 80, 60, 60, 70, 70, 80, 95.38];
  const running = ghost(1000, now - 30000, { accuracy: 95.38, accuracyCurve: curve });
  const mid = Logic.buildViewModel({}, liveData(5, 300), ghostState([running]), now);
  assert.equal(mid.items[0].metricText, '60.00%');
  const end = Logic.buildViewModel({}, liveData(10, 900), ghostState([running]), now);
  assert.equal(end.items[0].metricText, '95.38%');

  const legacy = ghost(1000, now - 30000, { accuracy: 95.38, accuracyCurve: [] });
  const fallback = Logic.buildViewModel({}, liveData(5, 300), ghostState([legacy]), now);
  assert.equal(fallback.items[0].metricText, '95.38%');

  const linear = ghost(1000, now - 30000, { curveType: 'linear', accuracy: 95.38, accuracyCurve: curve });
  const replayless = Logic.buildViewModel({}, liveData(5, 300), ghostState([linear]), now);
  assert.equal(replayless.items[0].metricText, '95.38%');
});

test('V2 uses each ghost clock through chords, pauses, seeks and speed changes', () => {
  const data = liveData(4, 5);
  const v2 = ghost(900, now, {
    mods: 1 << 29, judgementTimesMs: [0, 1000, 1500, 1500, 2000],
    scoreCurve: [0, 100, 300, 600, 900], accuracyCurve: [0, 100, 80, 90, 95]
  });
  const v1 = ghost(800, now, {
    judgementTimesMs: [0, 1500, 2000], scoreCurve: [0, 400, 800], accuracyCurve: [0, 80, 97]
  });
  const linear = ghost(700, now, { ...v1, curveType: 'linear', score: 700, scoreCurve: [0, 350, 700] });
  const state = ghostState([v2, v1, linear], { totalNotes: 2, progressMode: 'beatmapTime' });
  function scores(live, speedMod = 0) {
    data.beatmap.time = { live };
    data.play.mods.number = (1 << 29) | speedMod;
    const items = Logic.buildViewModel({}, data, state, now).items.filter(i => !i.isCurrent);
    return items.map(i => [i.score, i.metricText]);
  }
  assert.deepEqual(scores(1000, 64), [[100, '100.00%'], [0, '0.00%'], [0, '98.00%']]);
  const chord = [[600, '90.00%'], [400, '80.00%'], [350, '98.00%']];
  assert.deepEqual(scores(1500, 256), chord);
  assert.deepEqual(scores(1500), chord);
  assert.equal(scores(2100)[0][0], 900);
  assert.equal(scores(1499)[0][0], 100);
  assert.equal(scores(-100)[0][0], 0);
  const result = Logic.buildViewModel({}, resultData(1, allPerfect(2)), state, now);
  assert.equal(result.items[0].score, 900);
  for (const invalid of [null, undefined, NaN, '1000']) assert.equal(scores(invalid)[0][0], 900);
  state.progressMode = undefined;
  assert.equal(scores(1000)[0][0], 900);
});

test('live rank falls when the player falls behind a ghost again', () => {
  const state = ghostState([ghost(1000, now - 30000), ghost(800, now - 20000)]);
  const view = Logic.buildViewModel({}, liveData(8, 650), state, now);
  assert.deepEqual(view.items.map((i) => i.score), [800, 650, 640]);
  assert.equal(view.currentIndex, 1);
});

test('default viewport is eight rows: seven ghosts plus the player', () => {
  const ghosts = [];
  for (let i = 0; i < 12; i++) ghosts.push(ghost(2000 - i * 50, now - 100000 - i * 1000));
  const view = Logic.buildViewModel({}, liveData(5, 300), ghostState(ghosts), now);
  assert.equal(view.visibleRows, 8);
  assert.equal(view.ghostCount, 7);
  assert.equal(view.items.length, 8);
  assert.equal(view.items.filter((i) => i.badgeText === 'GHOST').length, 7);
  assert.equal(view.items.filter((i) => i.badgeText === 'YOU').length, 1);
});

test('visibleRows is clamped to the supported 6-10 range', () => {
  const ghosts = [ghost(1000, now - 1000)];
  const low = Logic.buildViewModel({ visibleRows: 2 }, liveData(5, 200), ghostState(ghosts), now);
  assert.equal(low.visibleRows, 6);
  const high = Logic.buildViewModel({ visibleRows: 99 }, liveData(5, 200), ghostState(ghosts), now);
  assert.equal(high.visibleRows, 10);
});

test('finished run already written to scores.db is not duplicated as a ghost', () => {
  const current = ghost(650, now - 2000, { player: 'Player' });
  const state = ghostState([ghost(1000, now - 30000), current]);
  const view = Logic.buildViewModel({}, resultData(650), state, now);
  assert.deepEqual(view.items.map((i) => i.score), [1000, 650]);
  assert.deepEqual(view.items.map((i) => i.badgeText), ['GHOST', 'YOU']);
  assert.equal(view.items[1].rankText, '#2');
  assert.equal(view.isResult, true);
});

test('an identical score already seen during play remains on the result table', () => {
  const state = ghostState([ghost(650, now - 300000, { id: 'old' })], { seenGhostIds: new Set(['old']) });
  const view = Logic.buildViewModel({}, resultData(650), state, now);
  assert.deepEqual(view.items.map(i => i.badgeText), ['GHOST', 'YOU']);
});

test('a refresh can contain both the old score and the newly written result', () => {
  const state = ghostState([
    ghost(650, now - 300000, { id: 'old' }), ghost(650, now - 1000, { id: 'new' })
  ], { seenGhostIds: new Set(['old']) });
  const view = Logic.buildViewModel({}, resultData(650), state, now);
  assert.equal(view.items.length, 2);
  assert.equal(view.items[0].playedAtMs, now - 300000);
});

test('result table uses the real final result and ghost endpoints', () => {
  const state = ghostState([ghost(1000, now - 30000), ghost(600, now - 20000)]);
  const view = Logic.buildViewModel({}, resultData(750), state, now);
  assert.deepEqual(view.items.map((i) => i.score), [1000, 750, 600]);
  assert.equal(view.progress, 10);
  assert.equal(view.currentIndex, 1);
});

test('helper offline still shows the live player row', () => {
  const view = Logic.buildViewModel({}, liveData(5, 450), ghostState([], { loaded: false, error: 'connect failed' }), now);
  assert.equal(view.items.length, 1);
  assert.equal(view.items[0].badgeText, 'YOU');
  assert.equal(view.items[0].score, 450);
  assert.equal(view.historyError, 'connect failed');
});

test('non-mania and menu states hide the overlay', () => {
  const menu = liveData(0, 0);
  menu.state = { number: 0, name: 'menu' };
  assert.equal(Logic.buildViewModel({}, menu, null, now), null);
  const std = liveData(5, 100);
  std.beatmap = beatmap({ mode: { number: 0, name: 'osu' } });
  assert.equal(Logic.buildViewModel({}, std, null, now), null);
});

test('ScoreV1/V2 accuracy weights match tosu', () => {
  const h = { geki: 1089, '300': 644, katu: 189, '100': 21, '50': 3, '0': 33 };
  assert.equal(Logic.accuracyFromHits(h, 0).toFixed(2), '94.32');
  assert.equal(Logic.accuracyFromHits(h, 536870912).toFixed(2), '93.67');
});

test('ghost colors are stable for the same history record', () => {
  const a = Logic.colorForGhost('123:456:Player');
  const b = Logic.colorForGhost('123:456:Player');
  assert.equal(a, b);
  assert.match(a, /^#[0-9a-f]{6}$/i);
});

console.log('\n' + passed + ' ghost logic tests passed.');
