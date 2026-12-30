"""Run with python tests/server_test.py [dotnet] path/to/GhostMpServer.exe."""
import hashlib
import json
import lzma
import math
from pathlib import Path
import socket
from struct import pack
import subprocess
import sys
import tempfile
import time
import unittest
from urllib.request import urlopen

COMMAND = sys.argv[1:]


class GhostHistory(unittest.TestCase):
    def test_refresh_and_replay_cache(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / 'Songs').mkdir()
            (root / 'Data/r').mkdir(parents=True)
            chart = (b'[General]\nMode:3\n[Difficulty]\nCircleSize:4\nOverallDifficulty:8\n'
                     b'[HitObjects]\n64,192,1000,1,0\n64,192,2000,1,0\n')
            (root / 'Songs/test.osu').write_bytes(chart)
            checksum = hashlib.md5(chart).hexdigest()
            key = b'\x0b\x20' + checksum.encode()
            ticks = 638900000000000000
            score = (pack('<Bi', 3, 20250107) + key + b'\x00\x00' +
                     pack('<6HiH?iBq', 1, 0, 0, 1, 0, 0, 900000, 2, True, 0, 0, ticks))
            db = root / 'scores.db'
            db.write_bytes(pack('<ii', 20250107, 1) + key + pack('<i', 1) + score + pack('<iq', -1, 0))
            with socket.socket() as sock:
                sock.bind(('127.0.0.1', 0))
                port = sock.getsockname()[1]
            proc = subprocess.Popen(COMMAND + ['--osu-dir', directory, '--port', str(port)])
            try:
                def query(window, md5=checksum, miss=150):
                    url = (f'http://127.0.0.1:{port}/api/ghosts?osu=test.osu'
                           f'&md5={md5}&hw={window},40,60,80,100,{miss}')
                    with urlopen(url, timeout=3) as response:
                        return json.load(response)

                for attempt in range(60):
                    try:
                        first = query(15)
                        break
                    except OSError:
                        if proc.poll() is not None or attempt == 59:
                            raise
                        time.sleep(.05)
                self.assertEqual(first['ghosts'][0]['curveType'], 'linear')
                fallback = first['ghosts'][0]
                self.assertEqual(fallback['accuracyCurve'], [fallback['accuracy']] * 3)
                frames = b'1020|1|0|0,100|0|0|0,880|1|0|0,'
                # Known-size LZMA1 stream without an end marker, like stable.
                data = bytes.fromhex(
                    "5d000080001f0000000000000000188c02921df276afb56e74d4859f4d14695e0f2b0a53c000")
                self.assertEqual(lzma.decompress(data, format=lzma.FORMAT_ALONE), frames)
                replay = root / 'Data/r' / f'{checksum}-{ticks - 504911232000000000}.osr'
                # Invalid input must not cache a fabricated replay curve.
                bad_clock = bytes.fromhex('5d000080001e0000000000000000271845c7fdae4aad2f8acf4b77451c1e05dbb8753089cc00')
                bad_frame = bytes.fromhex('5d000080001d0000000000000000188c02921df276afb56e74d4857712bf99965819afe880')
                no_play = bytes.fromhex('5d000080001a0000000000000000181f02435103b4005557d853ab048d6523603c588e15e1ad43179ad2')
                for window, (case, header, payload) in enumerate([
                    ('truncated', score, data[:-1]),
                    ('wrong mode', b'\x00' + score[1:], data),
                    ('wrong map', score.replace(checksum.encode(), b'0' * 32), data),
                    ('non-finite clock', score, bad_clock),
                    ('bad frame', score, bad_frame),
                    ('missing play frames', score, no_play),
                ], 10):
                    with self.subTest(case=case):
                        length = len(data) if case == 'truncated' else len(payload)
                        replay.write_bytes(header + pack('<i', length) + payload)
                        self.assertEqual(query(window)['ghosts'][0]['curveType'], 'linear')
                replay.write_bytes(score + pack('<i', len(data)) + data)
                narrow = query(15)['ghosts'][0]
                self.assertEqual(narrow['curveType'], 'replay')
                self.assertEqual(narrow['accuracyCurve'], [0, 100, 100])
                wide = query(25)['ghosts'][0]
                self.assertNotEqual(narrow['scoreCurve'][1], wide['scoreCurve'][1])
                self.assertEqual(query(15)['ghosts'][0], narrow)
                with self.subTest(case='non-finite explicit window'):
                    self.assertEqual(query(15, miss='Infinity')['windows']['miss'], 164)

                for copies, (name, broken) in enumerate((
                    ('empty beatmap', chart.split(b'[HitObjects]')[0]),
                    ('non-finite OD', chart.replace(b'Difficulty:8', b'Difficulty:NaN')),
                    ('missing hold end', chart.replace(b'1000,1,0', b'1000,128,0')),
                ), 2):
                    with self.subTest(case=name):
                        digest = hashlib.md5(broken).hexdigest()
                        (root / 'Songs/test.osu').write_bytes(broken)
                        db.write_bytes((pack('<ii', 20250107, 1) + key + pack('<i', copies) +
                                        (score + pack('<iq', -1, 0)) * copies).replace(checksum.encode(), digest.encode()))
                        self.assertFalse(query(15, digest)['ok'])
                (root / 'Songs/test.osu').write_bytes(chart)
                db.write_bytes(pack('<ii', 20250107, 1) + key + pack('<i', 1) + score + pack('<iq', -1, 0))
                self.assertEqual(query(25)['ghosts'], [wide])
                db.write_bytes(b'incomplete')
                self.assertEqual(query(25)['ghosts'], [wide])
                self.assertFalse(query(25, '0' * 32)['ok'])
                db.write_bytes(pack('<ii', 20250107, 0))
                self.assertEqual(query(25)['ghosts'], [])

                def simulate(objects, frames, stream, mods, first_weight=None, max_combo=3,
                             curve="scoreCurve", key_count=4, inferred=False, missing=False, timed=False, od=8,
                             linear=False):
                    nonlocal ticks
                    ticks += len(mods) + 100
                    chart = (b'[General]\nMode:3\n[Difficulty]\nCircleSize:%d\nOverallDifficulty:%d\n'
                             b'[HitObjects]\n' % (key_count, od) + objects)
                    (root / 'Songs/test.osu').write_bytes(chart)
                    digest = hashlib.md5(chart).hexdigest()
                    marker = b'\x0b\x20' + digest.encode()
                    records = []
                    data = bytes.fromhex(stream)
                    self.assertEqual(lzma.decompress(data, format=lzma.FORMAT_ALONE), frames)
                    for i, mod in enumerate(mods):
                        stamp = ticks + i
                        header = (pack('<Bi', 3, 20250107) + marker + b'\x00\x00' +
                                  pack('<6HiH?iBq', 1, 0, 0, 2, 0, 0, 900000, max_combo, True, mod, 0, stamp))
                        records.append(header + pack('<iq', -1, 0))
                        path = root / 'Data/r' / f'{digest}-{stamp - 504911232000000000}.osr'
                        if not missing:
                            path.write_bytes(header + pack('<i', len(data)) + data)
                    db.write_bytes(pack('<ii', 20250107, 1) + marker + pack('<i', len(records)) + b''.join(records))
                    url = f'http://127.0.0.1:{port}/api/ghosts?osu=test.osu&md5={digest}'
                    with urlopen(url, timeout=3) as response:
                        payload = json.load(response)
                    self.assertTrue(payload['ok'], payload.get('error'))
                    ghosts = payload['ghosts']
                    self.assertEqual(len(ghosts), len(mods))
                    for ghost in ghosts:
                        estimated = linear or (ghost['mods'] & (1 << 21) and not inferred)
                        self.assertEqual(ghost['curveType'], 'linear' if estimated else 'replay')
                        self.assertEqual(len(ghost['scoreCurve']), len(ghost['accuracyCurve']))
                        self.assertEqual(ghost['scoreCurve'][-1], 900000)
                        if ghost['mods'] & (1 << 21):
                            self.assertIn('RD', ghost['modsName'].split())
                            self.assertEqual(ghost.get('retryable', False), missing)
                    for ghost in ghosts:
                        self.assertEqual(ghost['accuracyCurve'][-1], ghost['accuracy'])
                    if first_weight is not None:
                        # The synthetic database reports 100% even when the replay
                        # misses note two. Later errors must not rescale earlier ACC.
                        self.assertEqual(ghosts[0]['accuracyCurve'][1:3],
                                         [round(first_weight / 3, 2), round(first_weight / 6, 2)])
                    if timed:
                        for g in ghosts:
                            self.assertNotIn('judgementTimesMs', g)
                        with urlopen(url + '&progressMode=beatmapTime', timeout=3) as response:
                            payload = json.load(response)
                        self.assertTrue(payload['ok'], payload.get('error'))
                        self.assertEqual(len(payload['ghosts']), len(mods))
                        self.assertEqual(payload.get('progressMode'), 'beatmapTime')
                        self.assertEqual(payload['totalNotes'], len(objects.splitlines()))
                        with urlopen(url, timeout=3) as response:
                            self.assertEqual(json.load(response)['ghosts'], ghosts)
                        for g in payload['ghosts']:
                            times = g['judgementTimesMs']
                            self.assertEqual(times, sorted(times))
                            self.assertEqual(len(times), len(g['scoreCurve']))
                            self.assertEqual(len(times), len(g['accuracyCurve']))
                            self.assertEqual(g['scoreCurve'][-1], 900000)
                        return {g['mods']: g for g in payload['ghosts']}
                    return {g['mods']: g[curve] for g in ghosts}

                v2 = 1 << 29
                with self.subTest(case='reversed hold keeps V1 and V2 history visible'):
                    reversed_hold = (b'64,192,1000,1,0\n192,192,1500,128,0,500:0:0:0:0:\n'
                                     b'64,192,2000,1,0\n')
                    history = simulate(reversed_hold, frames, data.hex(), [0, v2], timed=True, linear=True)
                    self.assertEqual(history[0]['judgementTimesMs'], [0, 1000, 1500, 2000])
                    self.assertEqual(history[v2]['judgementTimesMs'], [0, 1000, 1500, 1500, 2000])
                    for ghost in history.values():
                        self.assertEqual(ghost['curveType'], 'linear')

                # After the first tap is hit early, an extra press before its start
                # must not consume the next tap. V2 retains its own press matching.
                taps = b'64,192,1000,1,0\n64,192,1100,1,0\n64,192,2000,1,0\n'
                crowded = simulate(taps,
                                b'950|1|0|0,5|0|0|0,25|1|0|0,10|0|0|0,110|1|0|0,100|0|0|0,800|1|0|0,',
                                "5d000080004200000000000000001c8d424841d669c95245c1d0261879e717242833a5e09d46d6f0f30682f6a639a75300",
                                [0, v2], curve='accuracyCurve')
                with self.subTest(case='extra tap'):
                    self.assertEqual(crowded[0][1:3], [66.67, 83.33])
                self.assertEqual(crowded[v2][1:3], [65.57, 40.98])

                # An early press held through the head is valid. A very late
                # release is judged with the same error as one at the MEH limit.
                ln = b'64,192,1000,128,0,1500:0:0:0:0:\n64,192,2000,1,0\n'
                early_head = simulate(ln,
                                b'890|1|0|0,610|0|0|0,500|1|0|0,',
                                "5d000080001e00000000000000001c0e4247f98b7ae5b60974575a3d57a95c1fb71d169880",
                                [0], curve='accuracyCurve')
                self.assertEqual(early_head[0][1], 16.67)
                overhold = simulate(ln,
                                b'1000|1|0|0,900|0|0|0,100|1|0|0,',
                                "5d000080001f0000000000000000188c300f8313fcca676f3f7b6c4c163e9c88dcd40000",
                                [0], curve='accuracyCurve')
                with self.subTest(case='late release'):
                    self.assertEqual(overhold[0][1], 66.67)

                # OD 8 gives a 103 ms late OK deadline. With a 25 ms head
                # error, releasing exactly there earns GOOD. One ms later
                # the hold has already expired and earns OK.
                with self.subTest(case='V1 hold expires after the late OK boundary'):
                    boundary = []
                    for end in (1397, 1396):
                        chart = b'64,192,1035,128,0,%d:0:0:0:0:\n64,192,2000,1,0\n' % end
                        curve = simulate(chart, b'1060|1|0|0,440|0|0|0,500|1|0|0,',
                                         "5d000080001f0000000000000000188c0324e2b3658782cbd979aae489f0d64fa4273a963400",
                                         [0], curve='accuracyCurve')[0]
                        boundary.append(curve[1])
                    self.assertEqual(boundary, [66.67, 33.33])

                # Identical input (14 ms late, 20 ms late, exact) with six different mods.
                curves = simulate(b'64,192,1000,1,0\n64,192,2000,1,0\n64,192,3000,1,0\n',
                                  b'1014|1|0|0,100|0|0|0,906|1|0|0,100|0|0|0,880|1|0|0,',
                                  "5d00008000330000000000000000188c026c365b686feae757086b8718a39d56a4c0ce0a959e277c790000",
                                  [0, 256, 64, 576, 16, 2])
                self.assertEqual(curves[64], [0, 300000, 600000, 900000])
                self.assertEqual(curves[576], curves[64])
                self.assertEqual(curves[2], curves[64])
                self.assertEqual(curves[16], curves[256])
                self.assertLess(curves[256][1], curves[64][1])
                self.assertGreater(curves[0][1], curves[64][1])

                with self.subTest(case='V2 OD9 MAX includes 15 ms but excludes 16 ms'):
                    boundary = simulate(b'64,192,999,1,0\n64,192,2004,1,0\n64,192,3000,1,0\n',
                                        b'1014|1|0|0,100|0|0|0,906|1|0|0,100|0|0|0,880|1|0|0,',
                                        "5d00008000330000000000000000188c026c365b686feae757086b8718a39d56a4c0ce0a959e277c790000",
                                        [v2], curve='accuracyCurve', od=9)
                    self.assertEqual(boundary[v2][1:3], [100, 99.18])

                # Mirror flips the lanes. Three notes are too sparse to infer Random.
                lanes = b'64,192,1000,1,0\n192,192,2000,1,0\n64,192,3000,1,0\n'
                normal = simulate(lanes, b'1014|1|0|0,100|0|0|0,906|2|0|0,100|0|0|0,880|1|0|0,',
                                  "5d00008000330000000000000000188c026c365b686feae757086b8718a39d56a4c448bf121618c3b811da319300",
                                  [0, 1 << 21, (1 << 30) | (1 << 21)])
                mirror = simulate(lanes, b'1014|8|0|0,100|0|0|0,906|4|0|0,100|0|0|0,880|8|0|0,',
                                  "5d00008000330000000000000000188c026c365b95534ac8316505b4885cdee6e6c850643990f097448573913000",
                                  [1 << 30])
                self.assertEqual(mirror[1 << 30], normal[0])
                self.assertNotEqual(normal[0], [0, 300000, 600000, 900000])
                self.assertEqual(normal[1 << 21], [0, 300000, 600000, 900000])
                self.assertEqual(normal[(1 << 30) | (1 << 21)], normal[1 << 21])

                # One distinctive pattern per column. Random + Mirror is a single
                # observed permutation, so flipping the result again would be wrong.
                rd = 1 << 21
                rd_mr = rd | (1 << 30)
                pattern = b''.join(b'%d,192,%d,1,0\n' % (64 + i % 4 * 128, 1000 + i * 250)
                                   for i in range(40))

                def presses(masks):
                    return b''.join(b'%d|%d|0|0,' % (1060 if i == 0 else 190 if i == 1 else 250,
                                                     masks[i % len(masks)]) for i in range(40))

                normal_stream = '5d00008000910100000000000000188c0324e2b3658782cbd9797d0ad4f4746fa675f122bb99c2f5c8a7930fa26aa57800'
                shuffled_stream = '5d00008000910100000000000000188c0324e2b36c5b22c0730db5bea911fd28f0cc127efaf0bb31e31068be981b485800'
                shuffled_frames = presses([2, 8, 1, 4])
                original = simulate(pattern, presses([1, 2, 4, 8]), normal_stream, [0])[0]
                with self.subTest(case='Random and Random + Mirror'):
                    shuffled = simulate(pattern, shuffled_frames, shuffled_stream, [rd, rd_mr], inferred=True)
                    self.assertEqual(shuffled[rd], original)
                    self.assertEqual(shuffled[rd_mr], original)
                with self.subTest(case='Random replay not yet available'):
                    simulate(pattern, shuffled_frames, shuffled_stream, [rd], missing=True)
                simulate(pattern, shuffled_frames, shuffled_stream, [rd], key_count=5)
                simulate(pattern, shuffled_frames, shuffled_stream, [rd | v2])
                # Chords with identical times on all columns have no unique assignment.
                symmetric = b''.join(b'%d,192,%d,1,0\n' % (64 + i % 4 * 128, 1000 + i // 4 * 250)
                                     for i in range(40))
                simulate(symmetric, shuffled_frames, shuffled_stream, [rd])

                # A late release costs points. The press at 2098 belongs to 2101,
                # since the preceding note is already past its late OK boundary.
                hold = b'64,192,1000,128,0,1500:0:0:0:0:\n64,192,2000,1,0\n64,192,2101,1,0\n'
                curve = simulate(hold,
                                 b'1000|1|0|0,565|0|0|0,533|1|0|0,',
                                 "5d000080001f0000000000000000188c300f8313fcca676f3f0e2376820c7076e528f793a000",
                                 [256], first_weight=300)[256]
                self.assertEqual(curve[1], round(900000 * 620 / (620 + 320 + 32 * math.sqrt(2))))
                self.assertEqual(curve[1], curve[2])
                self.assertLess(curve[2], curve[3])
                self.assertEqual(curve[3], 900000)

                # Breaking the hold without recovering misses. Re-grabbing it
                # can salvage a MEH, but must never score as a clean release.
                dropped = simulate(hold, b'1000|1|0|0,100|0|0|0,998|1|0|0,',
                                   "5d000080001f0000000000000000188c300f8313fcca676f514dcbeaa066aba017b600820000",
                                   [256], first_weight=0)[256]
                rescued = simulate(hold, b'1000|1|0|0,100|0|0|0,300|1|0|0,100|0|0|0,598|1|0|0,',
                                   "5d00008000330000000000000000188c300f8313fcca676f514dcbeaa0655e635966edc92c3983e600",
                                   [256], first_weight=50)[256]
                self.assertEqual(dropped, [0, 0, 0, 900000])
                self.assertGreater(rescued[1], 0)
                self.assertLess(rescued[1], curve[1])
                late = simulate(hold, b'1181|1|0|0,319|0|0|0,598|1|0|0,',
                                "5d000080001f000000000000000018e0dc62807cf27dbd7167fc79ac05e9ac9ee52c64f7d9c000",
                                [256], first_weight=50)[256]
                self.assertEqual(late, rescued)

                # A key still down when the replay ends was held until its last frame.
                ending = b'64,192,1000,128,0,1500:0:0:0:0:\n192,192,1500,1,0\n'
                released = simulate(ending, b'1000|1|0|0,500|2|0|0,',
                                    "5d00008000150000000000000000188c300f8313fcca676f3f18306d0a2e670000",
                                    [0], max_combo=2)[0]
                held = simulate(ending, b'1000|1|0|0,500|3|0|0,',
                                "5d00008000150000000000000000188c300f8313fcca676f3f18306d3f81670000",
                                [0], max_combo=2)[0]
                overheld = simulate(ending, b'1000|1|0|0,500|3|0|0,500|3|0|0,',
                                    "5d000080001f0000000000000000188c300f8313fcca676f3f18306d411580c000",
                                    [0], max_combo=2)[0]
                self.assertEqual(released, [0, 450000, 900000])
                self.assertEqual(held, released)
                self.assertNotEqual(overheld, released)

                # A GOOD in lane 2 reduces the bonus while lane 1 is held.
                # Only the later tap crosses 384 combo before it is scored.
                overlap = (b'64,192,1000,128,0,39500:0:0:0:0:\n192,192,39000,1,0\n'
                           b'192,192,%d,1,0\n')
                before = simulate(overlap % 39200, b'1000|1|0|0,38050|3|0|0,30|1|0|0,120|3|0|0,300|0|0|0,',
                                  "5d00008000340000000000000000188c300f8313fcca676f3edb571c1b487724a69b48a54fc4ae3308581a522000",
                                  [0], max_combo=388)[0]
                after = simulate(overlap % 39400, b'1000|1|0|0,38050|3|0|0,30|1|0|0,320|3|0|0,100|0|0|0,',
                                 "5d00008000340000000000000000188c300f8313fcca676f3edb571c1b487724a6a05e8b76e80aaca4d01d43b2c0",
                                 [0], max_combo=388)[0]
                good = 200 + 16 * math.sqrt(92)
                self.assertEqual(len(after), 4)
                self.assertEqual(after[1], round(900000 * good / (good + 2 * 640)))
                self.assertEqual(before[1], round(900000 * good / (good + 320 + 32 * math.sqrt(94) + 640)))
                self.assertLess(before[2], after[2])

                # A missed tail at combo 383 must not restore the bonus.
                missed = simulate(b'64,192,1000,128,0,39500:0:0:0:0:\n192,192,1000,128,0,39200:0:0:0:0:\n'
                                  b'320,192,39350,1,0\n', b'1000|1|0|0,38350|5|0|0,150|0|0|0,',
                                  "5d00008000210000000000000000188c300f8313fcca676f3edb612f25f807f3a4293a04140d95f000",
                                  [0], max_combo=387)[0]
                low_bonus = 320 + 32 * math.sqrt(2)
                self.assertEqual(missed[2], round(900000 * low_bonus / (low_bonus + 640)))

                early = simulate(hold, b'1000|1|0|0,100|0|0|0,998|1|0|0,',
                                 "5d000080001f0000000000000000188c300f8313fcca676f514dcbeaa066aba017b600820000",
                                 [v2])[v2]
                clean = simulate(hold, b'1000|1|0|0,500|0|0|0,598|1|0|0,',
                                 "5d000080001f0000000000000000188c300f8313fcca676f3f1830c026e65edab47b860000",
                                 [v2])[v2]
                # A good head still contributes after a dropped tail.
                with self.subTest(case='V2 dropped tail'):
                    self.assertGreater(early[1], 0)
                    self.assertGreater(clean[1], early[1])

                # Each LN contributes two grades, but only its tail emits a point.
                cases = [
                    ('good head, late tail',
                                b'1000|1|0|0,590|0|0|0,410|1|0|0,',
                                "5d000080001f0000000000000000188c300f8313fcca676f3f0e4e01b5c8bf8300e87c4b00", 82.79),
                    ('poor head, good tail',
                                b'1060|1|0|0,440|0|0|0,500|1|0|0,',
                                "5d000080001f0000000000000000188c0324e2b3658782cbd979aae489f0d64fa4273a963400", 82.79),
                    ('missed head, recovered tail',
                                b'1181|1|0|0,319|0|0|0,500|1|0|0,',
                                "5d000080001f000000000000000018e0dc62807cf27dbd7167fc79ac05e9ac9e4b021d6d614000", 50.00),
                    ('complete miss',
                                b'2000|1|0|0,',
                                "5d000080000b0000000000000000190c300f831400a793bea2274000", 0),
                    ('broken and re-grabbed',
                                b'1000|1|0|0,100|0|0|0,100|1|0|0,300|0|0|0,500|1|0|0,',
                                "5d00008000330000000000000000188c300f8313fcca676f3eb177f7fbee82a8692279d492a400", 58.20),
                ]
                for name, frames, data, expected in cases:
                    with self.subTest(case=name):
                        acc = simulate(ln, frames, data, [v2], curve='accuracyCurve')[v2]
                        self.assertEqual(len(acc), 3)
                        self.assertEqual(acc[1], expected)

                # V2 is 200k combo plus 800k accuracy. Combo portions use log4 with
                # a 0.5 floor. MAX and 300 count alike there but not in accuracy.
                def v2_score(judgements, total):
                    combo = portion = weight = best = 0
                    points = []
                    for i in range(1, total + 1):
                        best += 300 * max(.5, min(math.log(400, 4), math.log(i, 4)))
                    for count, (value, broken) in enumerate(judgements, 1):
                        combo = 0 if value == 0 or broken else combo
                        weight += value
                        if value:
                            combo += 1
                            portion += min(value, 300) * max(.5, min(math.log(400, 4), math.log(combo, 4)))
                        acc = weight / (305 * count)
                        points.append(200000 * portion / best + 800000 * acc ** (2 + 2 * acc) * count / total)
                    return [0] + [round(900000 * x / points[-1]) for x in points]

                with self.subTest(case='V2 score, broken hold resets combo'):
                    _, frames, stream, _ = cases[4]
                    points = simulate(ln, frames, stream, [v2], timed=True)[v2]['scoreCurve']
                    self.assertEqual(points, v2_score([(305, False), (50, True), (305, False)], 3))

                # OD 8 has a 127 ms MEH window. One ms farther out, an
                # early release breaks combo even inside the scaled tail OK.
                for end, grade in ((1627, 100), (1628, 50)):
                    with self.subTest(case='V2 early release', end=end):
                        chart = ln.replace(b'1500:', str(end).encode() + b':')
                        result = simulate(chart, b'1000|1|0|0,500|0|0|0,500|1|0|0,',
                                          "5d000080001f0000000000000000188c300f8313fcca676f3f1830c0279399de900000",
                                          [v2], timed=True)[v2]
                        self.assertEqual(result['accuracyCurve'][2], round((305 + grade) / 6.1, 2))
                        self.assertEqual(result['scoreCurve'],
                                         v2_score([(305, False), (grade, grade == 50), (305, False)], 3))

                # The head times out at +103 ms. The release still counts
                # independently when the press arrives within the MEH window.
                with self.subTest(case='V2 missed head on a short hold'):
                    short = ln.replace(b'1500:', b'1100:')
                    result = simulate(short, b'1110|1|0|0,20|0|0|0,870|1|0|0,',
                                      "5d000080001e000000000000000018e8080f8313fa856fbac30221c0d9641d5217fcec00",
                                      [v2], timed=True)[v2]
                    self.assertEqual(result['judgementTimesMs'], [0, 1103, 1130, 2000])
                    self.assertEqual(result['accuracyCurve'][1:3], [0, 49.18])

                # Released at 1100, re-grabbed at 1300. The two intervening
                # taps start a new combo which survives the recovered tail.
                with self.subTest(case='V2 combo breaks on release only once'):
                    interleaved = ln + b'192,192,1150,1,0\n192,192,1250,1,0\n'
                    result = simulate(interleaved, b'1000|1|0|0,100|0|0|0,50|2|0|0,50|0|0|0,50|2|0|0,50|1|0|0,200|0|0|0,500|1|0|0,',
                                      "5d000080004d0000000000000000188c300f8313fcca676f514dcbeaa065cef8b2b9b843dbcd87e7787b1e21e420",
                                      [v2], timed=True)[v2]
                    self.assertEqual(result['scoreCurve'], v2_score([
                        (305, False), (305, True), (305, False), (50, False), (305, False)], 5))

                with self.subTest(case='V2 score can fall on a miss'):
                    points = simulate(taps,
                                      b'950|1|0|0,5|0|0|0,25|1|0|0,10|0|0|0,110|1|0|0,100|0|0|0,800|1|0|0,',
                                      "5d000080004200000000000000001c8d424841d669c95245c1d0261879e717242833a5e09d46d6f0f30682f6a639a75300",
                                      [v2])[v2]
                    self.assertLess(points[2], points[1])

                with self.subTest(case='opt-in clock, mixed V1/V2 and linear estimates'):
                    _, frames, stream, _ = cases[1]
                    timed = simulate(ln, frames, stream, [0, v2, rd, rd | v2, 64, 256], timed=True)
                    for mod in (0, rd, 64, 256):
                        self.assertEqual(timed[mod]['judgementTimesMs'], [0, 1500, 2000])
                    self.assertEqual(timed[rd | v2]['judgementTimesMs'], [0, 1000, 1500, 2000])
                    self.assertEqual(timed[v2]['judgementTimesMs'], [0, 1060, 1500, 2000])
                    self.assertEqual(timed[v2]['accuracyCurve'][1:3], [65.57, 82.79])

                # Simultaneous tails settle left to right. Both heads count
                # before the first tail, then the broken right LN earns a 50.
                together = (b'64,192,1000,128,0,1500:0:0:0:0:\n'
                            b'192,192,1000,128,0,1500:0:0:0:0:\n64,192,2000,1,0\n')
                acc = simulate(together,
                                b'1000|3|0|0,100|1|0|0,100|3|0|0,300|0|0|0,500|1|0|0,',
                                "5d00008000330000000000000000188c300f8333fcca50512460f24ca68cce8be286a5b2f819d16ae800",
                                [v2], curve='accuracyCurve')[v2]
                with self.subTest(case='V2 simultaneous tails'):
                    self.assertEqual(acc[1:3], [100, 79.10])
            finally:
                proc.terminate()
                proc.wait(timeout=5)


if __name__ == '__main__':
    unittest.main(argv=sys.argv[:1])
