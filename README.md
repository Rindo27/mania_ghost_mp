# Ghost MP — 本地 osu!mania「过去的自己」多人对战 / Local osu!mania "Past-Self" Multiplayer

一个基于 [2222zz/osu-custom-overlay](https://github.com/2222zz/osu-custom-overlay) 中 `mania_simple_leaderboard_qhd` 修改而来的 tosu 本地 overlay：把同一张谱面的历史成绩变成 ghost player，和它们像 osu!mania Multiplayer（MP）一样实时比分数、比排名。对手只有本机的历史成绩，不需要 osu! APIv1 key，也不需要 UID。

A tosu local overlay modified from `mania_simple_leaderboard_qhd` in [2222zz/osu-custom-overlay](https://github.com/2222zz/osu-custom-overlay). It turns your history scores on the same beatmap into ghost players and races your current run against them in real time, just like an osu!mania Multiplayer (MP) room. Opponents are local scores only — no osu! APIv1 key or UID required.

**只读取本机的 `scores.db`、`.osr` 回放和 `.osu` 谱面，只能和本地成绩进行 MP 式对战。**

**No APIv1 key, no UID, no internet, no real MP room; it only reads local `scores.db`, `.osr` replays and `.osu` beatmaps, and only races against local scores.**

![Ghost MP QHD 预览 / Ghost MP QHD preview](docs/preview.png)



## Ghost 服务说明 / The Ghost service

`server/GhostMpServer.exe` 是 Ghost MP 的本地历史/回放服务（C#，.NET Framework 4.8，只监听本机回环地址 `127.0.0.1:24052`）：

- 读取 `scores.db` 中同一谱面的全部本机历史成绩；
- 解析 `.osu` 音符与 `Data\r` 中的 `.osr` 回放，为每条历史成绩生成涨分曲线；
- 通过 HTTP 提供 `/api/health` 与幽灵曲线接口，overlay 通过 `helperUrl`（默认 `http://127.0.0.1:24052`）请求；

## 使用 / Usage

### 1. 保持 Ghost 服务运行 / Keep the Ghost service running

双击 `start-ghost-server.bat` 启动（也可以把它的快捷方式放进当前用户的启动文件夹 `shell:startup`，登录时自动启动）；如果进程被手动关闭，再次双击即可：


## 排查 / Troubleshooting

| 现象               | 处理                                                                               |
| ---------------- | -------------------------------------------------------------------------------- |
| 列表完全不出现          | 确认正在 osu!mania 游玩/结算；确认 tosu `127.0.0.1:24050` 和 Ghost 服务 `127.0.0.1:24052` 都在运行 |
| 只有 YOU，没有 GHOST  | 这张图在本机 `scores.db` 里还没有历史成绩，或查看 `ghost-server.log`；当前服务仅能读取本机已有本地成绩              |
| YOU 行有 `OFFLINE` | Ghost 服务未启动/端口不对；打开 `/api/health` 检查，或双击 `start-ghost-server.bat`                |
| 幽灵分数末点不对         | 末点来自数据库最终分并强制归一化，正常应与历史最终分完全一致；若不对请查看日志并反馈                                       |
| 幽灵曲线有警告/落回线性     | `ghost-server.log` 中会显示 `replay fallback`；可能回放文件缺失、损坏或新版 `.osr` 结构变化             |
| 历史服务启动无响应        | 查看 `server/ghost-server.log`；端口占用或 `scores.db` 版本低于 `20250107`                   |

| Symptom                             | What to do                                                                                                                                                |
| ----------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------- |
| List does not appear at all         | Make sure you are playing / on the results screen in osu!mania; make sure both tosu `127.0.0.1:24050` and the Ghost service `127.0.0.1:24052` are running |
| Only YOU, no GHOST                  | This beatmap has no local history in `scores.db` yet, or check `ghost-server.log`; the service can only read existing local scores                        |
| `OFFLINE` on the YOU row            | Ghost service not running / wrong port; open `/api/health` to check, or double-click `start-ghost-server.bat`                                             |
| Ghost final score looks wrong       | The end point is forced to the recorded final score and normalized, so it should match the history final score exactly; if not, check the log and report  |
| Warnings / fallback to linear curve | `ghost-server.log` shows `replay fallback`; the replay file may be missing, corrupt, or the `.osr` format may have changed                                |
| History service unresponsive        | Check `server/ghost-server.log`; port conflict or `scores.db` version below `20250107`                                                                    |

##

## 致谢 / Credits

- 参考插件与原始 QHD 排行榜视觉/素材：[2222zz/osu-custom-overlay](https://github.com/2222zz/osu-custom-overlay) 中的 `mania_simple_leaderboard_qhd`（作者 2ky / [@s2skky](https://twitter.com/s2skky)）。Ghost MP 只沿用了其中仍在使用的字体和星形背景（`fonts/`、`parts/`）以及部分布局尺寸；前端逻辑、C# 服务、回放重建和测试均为新写。
- Reference plugin and original QHD leaderboard visuals/assets: `mania_simple_leaderboard_qhd` in [2222zz/osu-custom-overlay](https://github.com/2222zz/osu-custom-overlay) (made by 2ky / [@s2skky](https://twitter.com/s2skky)). Ghost MP reuses only the fonts and star backgrounds still in use (`fonts/`, `parts/`) and some layout dimensions; the frontend logic, C# service, replay reconstruction and tests are newly written.
- 实时数据：tosu v2 API。/ Live data: tosu v2 API.
- LZMA 解压：SharpCompress（MIT，详见 `THIRD-PARTY-NOTICES.txt`）。/ LZMA decompression: SharpCompress (MIT, see `THIRD-PARTY-NOTICES.txt`).
- AI 辅助开发：DeepSeek。/ AI-assisted development: DeepSeek.
- `.osu`/`.osr`/mania ScoreV1 计分规则为公开格式与社区资料；本插件的重建仅用于本地娱乐性幽灵对战，不提交成绩、不联网。/ `.osu`/`.osr` and mania ScoreV1 scoring rules are public formats and community knowledge; reconstruction here is only for local, entertainment-style ghost racing — no scores are submitted, no internet is used.
