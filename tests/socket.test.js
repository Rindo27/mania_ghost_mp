const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const logic = require('../logic.js');

test('disconnect hides the board even if a late response arrives, then reloads on reconnect', async () => {
  const element = () => ({
    style: { setProperty() {} }, classList: { toggle() {} }, dataset: {},
    appendChild() {}, remove() {}
  });
  const section = element();
  const requests = [];
  let socket, resize, idle;
  const page = {
    document: { documentElement: element(), getElementById: () => section, createElement: element },
    location: { protocol: 'http:', host: 'localhost', search: '' },
    URLSearchParams, console, GhostMpLogic: logic,
    addEventListener(_, fn) { resize = fn; },
    ReconnectingWebSocket: function () { socket = this; },
    fetch(url) {
      if (url.startsWith('./setting')) return Promise.resolve({ ok: true, json: () => ({}) });
      assert.doesNotMatch(url, /[?&]hw=/);
      return new Promise(resolve => requests.push(resolve));
    },
    setTimeout(fn, delay) {
      if (delay === 3000) idle = fn;
      else setImmediate(fn);
      return fn;
    },
    clearTimeout(fn) { if (fn === idle) idle = null; }
  };
  page.window = page;
  vm.runInNewContext(fs.readFileSync(require.resolve('../index.js'), 'utf8'), page);
  const tick = () => new Promise(resolve => setImmediate(resolve));
  await tick();
  function play() {
    socket.onmessage({ data: JSON.stringify({
      state: { number: 2 }, beatmap: { mode: { number: 3 }, checksum: 'a'.repeat(32),
        stats: { hitWindow: { perfect: 16, great: 40, good: 73, ok: 103, meh: 127, miss: 164 } } },
      directPath: { beatmapFile: 'test.osu' }
    }) });
  }
  play();
  await tick();
  assert.equal(section.style.opacity, '1');
  socket.onclose();
  requests[0]({ ok: true, json: () => ({ ok: true, ghosts: [] }) });
  resize();
  await tick();
  assert.equal(section.style.opacity, '0');
  play();
  await tick();
  assert.equal(requests.length, 2);
  assert.equal(section.style.opacity, '1');
  idle();
  requests[1]({ ok: true, json: () => ({ ok: true, ghosts: [] }) });
  await tick();
  assert.equal(section.style.opacity, '0');
  play();
  await tick();
  assert.equal(requests.length, 3);
  assert.equal(section.style.opacity, '1');
});

test('linear fallback curves are refetched a limited number of times during play', async () => {
  const element = () => ({
    style: { setProperty() {} }, classList: { toggle() {} }, dataset: {},
    appendChild() {}, remove() {}
  });
  let socket, now = 100000, requests = 0, respond, lastUrl, lastGhostScore;
  const linear = { id: 'a', curveType: 'linear', score: 900000, accuracy: 99, scoreCurve: [0, 900000], accuracyCurve: [99, 99] };
  const replay = { ...linear, curveType: 'replay' };
  const page = {
    document: { documentElement: element(), getElementById: element, createElement: element },
    location: { protocol: 'http:', host: 'localhost', search: '' },
    URLSearchParams, console,
    GhostMpLogic: { ...logic, buildViewModel(...args) {
      const view = logic.buildViewModel(...args);
      lastGhostScore = view?.items.find(item => !item.isCurrent)?.score;
      return view;
    } },
    Date: class extends Date { static now() { return now; } },
    addEventListener() {},
    ReconnectingWebSocket: function () { socket = this; },
    fetch(url) {
      if (url.startsWith('./setting')) return Promise.resolve({ ok: true, json: () => ({}) });
      requests++;
      lastUrl = url;
      return respond();
    },
    setTimeout(fn, delay) { if (delay !== 3000) setImmediate(fn); return fn; },
    clearTimeout() {}
  };
  page.window = page;
  vm.runInNewContext(fs.readFileSync(require.resolve('../index.js'), 'utf8'), page);
  const settle = async () => { for (let i = 0; i < 4; i++) await new Promise(setImmediate); };
  const answer = ghost => () => Promise.resolve({ ok: true, json: () => ({ ok: true, ghosts: [ghost], total: 1, totalNotes: 1 }) });
  const at = async (elapsed, state = 2, checksum = 'a', live, mods = 0) => {
    now += elapsed;
    socket.onmessage({ data: JSON.stringify({
      state: { number: state }, beatmap: { mode: { number: 3 }, checksum: checksum.repeat(32), time: { live } },
      play: { mods: { number: mods } },
      directPath: { beatmapFile: 'test.osu' }, resultsScreen: { score: 1 }
    }) });
    await settle();
    return requests;
  };
  await settle();

  // Permanently missing replay: three retries, then stop.
  respond = answer(linear);
  assert.equal(await at(0), 1);
  assert.equal(await at(1900), 1);
  assert.equal(await at(100), 2);
  assert.equal(await at(4900), 2);
  respond = () => Promise.reject(new Error('offline')); // must not discard loaded history
  assert.equal(await at(100), 3);
  respond = answer(linear);
  assert.equal(await at(9900), 3);
  assert.equal(await at(100), 4);
  assert.equal(await at(60000), 4);

  // Recovered replay: no more requests.
  assert.equal(await at(0, 2, 'b'), 5);
  respond = answer(replay);
  assert.equal(await at(2000, 2, 'b'), 6);
  assert.equal(await at(60000, 2, 'b'), 6);

  // Ambiguous Random replays (including legacy estimates) cannot be improved by retrying.
  respond = answer({ ...linear, mods: 2097152 });
  assert.equal(await at(0, 2, 'd'), 7);
  assert.equal(await at(60000, 2, 'd'), 7);

  // A missing Random file can still appear during play.
  respond = answer({ ...linear, mods: 2097152, retryable: true });
  assert.equal(await at(0, 2, 'e'), 8);
  respond = answer({ ...replay, mods: 2097152 });
  assert.equal(await at(2000, 2, 'e'), 9);
  assert.equal(await at(60000, 2, 'e'), 9);

  // Result scores are already exact.
  respond = answer(linear);
  assert.equal(await at(0, 2, 'c'), 10);
  assert.equal(await at(60000, 7, 'c'), 10);

  // Old helpers ignore unknown parameters. Do not retry on a missing response marker.
  respond = answer(replay);
  const v2 = 1 << 29;
  assert.equal(await at(0, 2, 'a', null, v2), 11);
  assert.doesNotMatch(lastUrl, /progressMode/);
  assert.equal(await at(0, 2, 'a', 0, v2), 12);
  assert.match(lastUrl, /&progressMode=beatmapTime/);
  assert.equal(await at(0, 2, 'a', 2100, v2), 12);
  assert.equal(await at(0, 2, 'a', 2100, 0), 13);
  assert.doesNotMatch(lastUrl, /progressMode/);

  // The first playing packet can still carry the song-select preview clock.
  await at(0, 5);
  respond = () => Promise.resolve({ ok: true, json: () => ({
    ok: true, progressMode: 'beatmapTime', totalNotes: 1,
    ghosts: [{ ...replay, judgementTimesMs: [0, 1000] }]
  }) });
  await at(0, 2, 'a', 90000, v2);
  assert.equal(lastGhostScore, 0);
  await at(100, 2, 'a', -800, v2);
  assert.equal(lastGhostScore, 0);
  await at(100, 2, 'a', 1100, v2);
  assert.equal(lastGhostScore, 900000);
});
