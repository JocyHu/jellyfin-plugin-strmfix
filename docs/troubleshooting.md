# 排障：StrmLocalPathFix 没生效

本插件只有一个失败信号可 grep：**`STRMFIX DEGRADED:`**（Error 级别，行内自带原因）。健康信号是 **`STRMFIX ACTIVE:`**。

但要先记住一个语义：**`DEGRADED` 的意思是「补丁一个都没装上，服务器已完全回到原生状态」**，不会出现「只打了一半」的中间态——`StrmFixPatcher` 任一失败就 `UnpatchAll` 全撤，然后只打一行错误。所以这行日志出现时，不要去找"哪个补丁没生效"，答案是「三个都没生效」。

目录：

1. [30 秒巡检](#1-30-秒巡检)
2. [症状对照表](#2-症状对照表)
3. [`STRMFIX DEGRADED`：补丁全部回滚](#3-strmfix-degraded补丁全部回滚)
4. [上游 `non-remote .strm path` 警告仍出现](#4-上游-non-remote-strm-path-警告仍出现)
5. [`meta.json` 权限导致启动 FTL](#5-metajson-权限导致启动-ftl)
6. [`0Harmony` 未加载（collectible 加载上下文）](#6-0harmony-未加载collectible-加载上下文)
7. [插件显示旧版本号](#7-插件显示旧版本号)
8. [配置不生效](#8-配置不生效)
9. [PlaybackInfo 返回 `Container=strm`](#9-playbackinfo-返回-containerstrm)
10. [其它常见现象](#10-其它常见现象)
11. [收集证据](#11-收集证据)
12. [与其它 strm 补丁插件共存](#12-与其它-strm-补丁插件共存)

---

## 1. 30 秒巡检

先把日志路径找对。**日志文件按日期命名，没有 `jellyfin.log` 软链**，`grep /var/log/jellyfin/jellyfin.log` 会 `No such file or directory`：

```bash
# 包安装（Debian/Ubuntu）：/var/log/jellyfin/jellyfinYYYYMMDD.log
# 容器安装：/config/log/log_YYYYMMDD.log
LOG=$(ls -t /var/log/jellyfin/jellyfin*.log | head -1)
echo "$LOG"

# 本次启动的补丁状态（看最后 20 行就够）
grep -F 'STRMFIX' "$LOG" | tail -20

# 两个计数器（历史累计，不区分哪次启动）
grep -cF 'STRMFIX ACTIVE'   "$LOG"    # 有重启就 >1，正常
grep -cF 'STRMFIX DEGRADED' "$LOG"    # 本次部署后新增的才要处理
```

> `grep -c` 是**历史累计**的。判断当前状态用最新一段启动日志（从最近的 `Loaded plugin:` 往后看），或直接读接口：`"IsHealthy": true` 才是当前真实状态。

三件事按这个顺序确认，能定位 90% 的问题：

1. 服务器起来了吗？→ `systemctl is-active jellyfin`
2. 插件执行到补丁了吗？→ 日志里有没有 `STRMFIX ACTIVE`
3. 这一条 `.strm` 为什么没被接受？→ 单条 `PlaybackInfo` + 拒绝日志

---

## 2. 症状对照表

| 症状 | 最可能的原因 | 跳到 |
| --- | --- | --- |
| 站点 **503**，`is-active` 卡在 `activating`/`failed` | 插件目录属主是 `root:root`，`meta.json` 写不进去 | [§5](#5-metajson-权限导致启动-ftl) |
| 日志有 `STRMFIX DEGRADED:` | 版本闸门拒绝 / Harmony 加载失败 / 补丁目标找不到 | [§3](#3-strmfix-degraded补丁全部回滚) |
| 插件显示 `Active`，但**没有** `STRMFIX ACTIVE` | `0Harmony.dll` 被拖进 collectible 加载上下文 | [§6](#6-0harmony-未加载collectible-加载上下文) |
| 上游 `Ignoring invalid or non-remote .strm path` 还在刷 | 补丁没装上，或该条目不是 shortcut / 首行被策略拒绝 | [§4](#4-上游-non-remote-strm-path-警告仍出现) |
| 面板版本号比实际装的新版本旧 | 旧目录 / 旧 DLL 没清干净 | [§7](#7-插件显示旧版本号) |
| 改了前缀或扩展名，行为没变 | 配置需要**重启**才重载；或旧 `<AllowedPathPrefixes>` 还在 XML 里 | [§8](#8-配置不生效) |
| `PlaybackInfo` 返回 `Protocol=strm` / `Container=strm` | 该条目没被补丁覆盖（区分本地/远程） | [§9](#9-playbackinfo-返回-containerstrm) |
| 新入库文件显示 `.strm`、`Size` 68、0 条流，几分钟后自己好了 | 云盘 FUSE 挂载的目录缓存延迟（1.5.0.0 起不再触发） | [§4.7](#47-新入库文件短暂不可见fuseclouddrive2-目录缓存) |
| `curl` 一律 **401** | 用了 `X-Emby-Token` 头 | [§10](#10-其它常见现象) |
| `curl` **400** | 短 id / 非法 `UserId` 参数 | [§10](#10-其它常见现象) |
| 站点列表一片 `strm`，但单条 `PlaybackInfo` 正常 | 列表走 DB 缓存 | [§10](#10-其它常见现象) |
| 一半条目生效、一半不生效；或装了本插件后**反而**回到 `strm` | 另一个 strm 补丁插件同时启用，Harmony 补丁顺序不确定 | [§12](#12-与其它-strm-补丁插件共存) |

---

## 3. `STRMFIX DEGRADED`：补丁全部回滚

### 3.1 先读原因

`DEGRADED` 行的冒号后面就是原因，四种形态，处置完全不同：

```
STRMFIX DEGRADED: patches rolled back, plugin inactive: unsupported server version 14.0.0.0 (from jellyfin; this build supports 13.x)
STRMFIX DEGRADED: patches rolled back, plugin inactive: unsupported server version unknown (server assembly not found)
STRMFIX DEGRADED: patches rolled back, plugin inactive: 0Harmony could not be loaded into a non-collectible context (not loaded)
STRMFIX DEGRADED: patches rolled back, plugin inactive: FFProbeVideoInfo.GetMediaInfo could not be patched
STRMFIX DEGRADED: patches rolled back, plugin inactive: ProbeProvider.FetchShortcutInfo could not be patched
STRMFIX DEGRADED: patches rolled back, plugin inactive: BaseItem.GetVersionInfo could not be patched
STRMFIX DEGRADED: patches rolled back, plugin inactive: <StartAsync 中抛出的异常信息>
```

在这行之前通常还有一行更具体的 `STRMFIX FAILED:`，它才说明补丁为什么装不上：

```
STRMFIX FAILED: FFProbeVideoInfo.GetMediaInfo: TargetMethod() returned null
STRMFIX FAILED: ProbeProvider.FetchShortcutInfo: TargetMethod() returned null
STRMFIX FAILED: BaseItem.GetVersionInfo: Harmony patched 0 methods
```

### 3.2 版本闸门拒绝

版本闸门：`ServerVersion.SupportedMajor` 是 13，主版本不等于 13 就**连 Harmony 都不加载**，直接返回。

- `from jellyfin` / `from Emby.Server.Implementations` / `from Jellyfin.Server.Implementations` 是版本来源程序集，正常。
- `unknown (server assembly not found)` = 四个候选程序集一个都没找到。极罕见，通常意味着插件被加载到了一个看不到服务器程序集的环境（例如被别的宿主误加载）。

处置：

- 跑的是 14.x 或更新 → 换成对应主版本的插件构建，或把 Jellyfin 留在 13.x。**不要改 `meta.json` 的 `targetAbi` 试图绕过**——`targetAbi` 只是下限声明，真正的拦截在代码里。
- 确认版本：`curl -s http://127.0.0.1:8096/System/Info/Public | jq -r .Version`。

### 3.3 补丁目标找不到

说明上游把被补丁的私有方法改名了、改签名了，或者根本不是 13.x 的这版实现：

| 日志里的目标 | 实际打的方法 |
| --- | --- |
| `FFProbeVideoInfo.GetMediaInfo` | `private Task<MediaSourceInfo> GetMediaInfo(Video video, CancellationToken cancellationToken)` |
| `ProbeProvider.FetchShortcutInfo` | `private void FetchShortcutInfo(BaseItem item)` |
| `BaseItem.GetVersionInfo` | `private MediaSourceInfo GetVersionInfo(bool, BaseItem, MediaSourceType, string)` |

处置：抓对应的 Jellyfin 版本源码，确认这三个方法还在、签名没变；不在就说明这个 Jellyfin 版本超出了插件的支持范围，需要重新构建插件（改 `TargetMethod()`），而不是改配置。

### 3.4 `0Harmony could not be loaded ...`

跳到 [§6](#6-0harmony-未加载collectible-加载上下文)。

### 3.5 重要：`DEGRADED` 不会让服务器起不来

补丁失败被完整吞掉，服务器继续以**完全原生**行为运行（本地路径 `.strm` 依旧不可播）。所以症状常常是「站点好好的，但 `.strm` 播不了」——先去日志找这一行，别在播放链路里绕。

---

## 4. 上游 `non-remote .strm path` 警告仍出现

上游原版文案（`ProbeProvider` 里打的 Warning）长这样：

```
[WRN] Ignoring invalid or non-remote .strm path in <...>.strm: <首行的值>
```

补丁生效时，**指向合法本地路径的 `.strm` 不该再出现这条警告**（Prefix 会在上游判定之前接管，并把上游实现整个跳过）。它还在刷，按这个顺序排除：

### 4.1 插件根本没装上

先看 [§3](#3-strmfix-degraded补丁全部回滚)。`DEGRADED` 时补丁已 `UnpatchAll`，行为就是原生，警告当然还在。

也要确认这行警告不是**装插件之前**的历史日志——用 `tail` 看最新一段，别用 `grep -c` 的全量计数。

### 4.2 这条条目不是 shortcut（最常见）

`ProbeProvider.FetchShortcutInfo` 的 Prefix 只在 `ProbeProvider.FetchVideoInfo` 的 `if (item.IsShortcut)` 分支里被调用，所以 `Data.IsShortcut=false` 的条目走不到它。从 v1.4 起这个缺口由 `FFProbeVideoInfo.GetMediaInfo` 的 Prefix 补上：`RepairStaleShortcutItems=true`（默认）时，它在探测前把 `.strm` 条目的 `IsShortcut` 就地补成 `true`，让条目拿到真实的分辨率、码率与时长，随后才进入 `FetchShortcutInfo`。

**仍然覆盖不到的情况**（这些才是「永远不会被补丁覆盖」的）：

- `RepairStaleShortcutItems=false`。此时回到 v1.3 的行为：只处理本来就带该标记的条目，陈旧的 `IsShortcut=false` 行原样透传。
- 条目根本不是 `.strm`（`Path` 不以 `.strm` 结尾）。补丁只认 `.strm`，别的扩展名一律交回上游。
- 首行被路径策略拒绝（见 4.3）。修复只负责补标记，不负责放行被拒的路径。

典型来源：

- 早期导入残留的「游离行」——`Type=Video`，但 `ParentId` / `TopParentId` 都是 `NULL`，不属于任何库。它们不进 `Recursive=true` 的库列表，元数据刷新时还会让 ffprobe 直接去探 `.strm` 文本，报 `ffprobe failed - streams and format are both null`。这类行的 `Path` 可能仍以 `.strm` 结尾，修复会补上标记，但因为没有所属库，条目本身不会出现在任何列表里——**这是库结构问题，不是插件缺陷**。
- 手工往库里塞了 `.strm` 但没触发重新推导。

处置：

1. 先确认开关：`curl -s -H "$AUTH" "$BASE/Plugins/9b0f4a52-1c6d-4f7e-9a3b-2d8c5e71b4a6/Configuration" | jq .RepairStaleShortcutItems`，应为 `true`。配置页对应「修复旧库 additional parts」复选框。
2. 确认条目 `Path` 以 `.strm` 结尾、且首行能通过路径策略（4.3）。
3. 仍不生效就对该条目做一次元数据刷新；再不行**从库里移除再重新扫描**。

> additional parts（CD1/CD2/CD3 这类同一影片的多个版本）是这条修复的主要受益者：它们以 `OwnerId` 挂在电影下、元数据刷新时只被**原地刷新**，而 `IsShortcut` 只在 `BaseVideoResolver.SetVideoType` 首次解析时赋值，所以迁移后它们会一直停在 `false`——表现就是「正片能播，CD2/CD3 播出来是 `.strm` 文本」。

### 4.3 首行被路径策略拒绝了

Prefix 在拒绝时会打自己的 Warning，就在上游那行之前/附近：

```
[WRN] STRMFIX: rejected unsafe strm line: <strm 文件>: <原因>: <转义后的值>
[WRN] STRMFIX: rejected non-media extension: <strm 文件>: <值>
```

`<原因>` 的取值与对应处置：

| 原因 | 含义 | 处置 |
| --- | --- | --- |
| `empty value` | 首行空 | 修 `.strm` |
| `forbidden character '"'`（或其它 8 个字符） | 本地道：含 `"` `'` `` ` `` `$` `&` `\|` `;` `<` `>` 之一；远程道只查 `"` `` ` `` `$` | 去掉这些字符——本地路径会被拼进 ffprobe 命令行。两条道的字符集不同，见 [README 的 `Classify` 分道决策表](../README.md#classify-分道决策表) |
| `control character U+000A`（十六进制码位） | 含控制字符 | 修 `.strm`（去掉不可见字符，注意 CRLF 之外的残留） |
| `unsupported URI scheme` | `file://` / `ftp://` / `udp://` / `rtmp://` / `smb://` 等 | 只支持本地绝对路径与 `http` / `https` / `rtsp` / `rtp` |
| `not an absolute local path` | 相对路径 | 写成绝对路径 |
| `not normalizable` | `Path.GetFullPath` 失败 | 检查路径本身 |
| `normalized value contains a forbidden character` | 规范化之后才出现的禁字符 | 检查 `..` 展开后的结果 |
| `outside AllowedPathPrefixes` | 目标不在配置的目录树内 | 见 [§8](#8-配置不生效) |
| `symbolic link: …` | 本地目标是符号链接，且解析后的真实目标没通过复查（`non-media extension` / `target outside AllowedPathPrefixes` / `target contains a forbidden character` / `unresolvable symbolic link` / `too many levels of links`） | 按冒号后的子原因处理；悬空链接要修链接目标本身。`too many levels of links` 指的是**同一路径里需要逐层解析的链接分量 ≥ 8 个**（7 个放行、第 8 个即拒），不是「链有多长」——单条链一次解析到末端，深度不受限。判定口径见 [README 的 `Classify` 分道决策表](../README.md#classify-分道决策表) `链接` 行 |

> `http` / `https` / `rtsp` / `rtp` 不算"被拒绝"——它们被判为 `Remote`，交回**未打补丁的上游实现**，媒体源的构造方式与原生 Jellyfin 完全相同，也不打拒绝日志。**但入口检查不是原生的**：远程道用的是更窄的禁字符集，只拒 `"`、反引号、`$` 与所有控制字符；`'` `&` `\|` `;` `<` `>` 在远程道放行（在本地道仍然拒绝）。被这条窄集拒掉的远程 URL 在原生 Jellyfin 里是能播的，这是本插件有意加严的部分，口径见 [README 的 `Classify` 分道决策表](../README.md#classify-分道决策表)。所以远程 `.strm` 出现上游警告属于异常（见 4.1）；出现 `STRMFIX: rejected unsafe strm line` 则是被这条窄集拦下了。

### 4.4 `.strm` 文件不存在 / 只有注释

**`.strm` 文件本身**不存在、或一行有效内容都没有（空文件、全是 `#` 注释）时，Prefix 会**故意透传**，交回上游按原样记录"文件缺失"。这类上游警告是**设计如此**，不是故障。检查：`ls -l <那个 .strm 文件>`、`cat -A <那个 .strm 文件> | head`。

注意这里说的是 `.strm` 文件，**不是它指向的目标**。目标文件在不在**默认不再参与决策**（v1.5.0.0 起 `RequireExistingTarget` 默认 `false`）：只要路径通过安全检查就发布，目标暂时不可见也能正常播放。若你把 `RequireExistingTarget` 设成了 `true`，才会恢复「目标不存在就不发布、条目退回 `.strm`」的旧行为——此时看到的 `.strm` 路径属于配置的预期结果，而不是故障。目标缺失时的现象与处置见 [4.7](#47-新入库文件短暂不可见fuseclouddrive2-目录缓存)。

### 4.5 配置里关了补丁

`Enabled=false` 时三处补丁都装上了但全部透传——注意此时 `IsHealthy` **仍然是 `true`**（补丁确实装上了），所以健康检查看不出来。查当前生效值：

```bash
curl -s -H "$AUTH" "$BASE/Plugins/9b0f4a52-1c6d-4f7e-9a3b-2d8c5e71b4a6/Configuration" \
  | jq '{Enabled,RepairStaleShortcutItems,VerboseLogging,AllowedPathPrefixes,ExtraAllowedExtensions,IsHealthy,HealthStatus}'
```

### 4.6 打开详细日志看每条判定

怀疑某一条时，把 `VerboseLogging` 打开（配置页「详细日志」或 XML 里 `<VerboseLogging>true</VerboseLogging>`），**重启**，再触发一次该条目的 `PlaybackInfo`。被接受的路径会打：

```
[INF] STRMFIX shortcut: <strm 文件> -> <本地绝对路径>
[INF] STRMFIX media source: <strm 文件> -> <本地绝对路径> (<字节数> bytes)
```

目标文件此刻不可见（`FileInfo.Length` 拿不到，典型是 FUSE 挂载还没刷新目录项）时，括号里会是 `unknown` 而不是字节数，**其余字段照常发布**：

```
[INF] STRMFIX media source: <strm 文件> -> <本地绝对路径> (unknown bytes)
```

这行是 `Debug` 级别的诊断（`VerboseLogging` 下才可见），说明路径已发布、`Size` 保持上游原值。若你想让它变成硬错误，把 `RequireExistingTarget` 设成 `true`。

远程条目会打：

```
[INF] STRMFIX shortcut (remote, handled by Jellyfin): <strm 文件> -> <值>
```

有 `shortcut:` 但没有 `media source:`，说明 Postfix 那一侧没走到（见 [§9](#9-playbackinfo-返回-containerstrm)）。两条都没有，说明 Prefix 根本没被调用（回到 4.1 / 4.2）。

### 4.7 新入库文件短暂不可见（FUSE/clouddrive2 目录缓存）

**现象。** 云盘挂载（CloudFS、clouddrive2、rclone mount 等）上刚入库的文件，宿主机上 `ls` 已经能看到，Jellyfin 侧却表现成「目标不存在」：条目在详情页显示 `.strm` 路径、`Size` 是 `.strm` 文本的字节数（常见 **68**）、`MediaStreams` 为空（**0 条流**），点播放直接失败。几分钟后（典型 3–5 分钟）自己又好了。

**根因。** 文件先落在云盘侧，挂载点上的目录项要对内核可见还得等一次缓存刷新。这期间 `File.Exists` / `FileInfo.Length` 都是「不存在」，但文件**确实在**，只是还没出现。

**结论：v1.5.0.0 起不用再等。** `RequireExistingTarget` 默认 `false`，插件**解析即发布**：路径通过安全检查就写进媒体源，文件出现之前 `Size` 只是「未知」（保持上游原值，不写 `0`），`Path` / `Protocol` / `Container` / `SupportsDirectStream` / `VideoType` 全部照常发布。文件一旦对内核可见，播放立刻就能走 DirectPlay，**不再依赖**「下次 `PlaybackInfo` 触发 FullRefresh 重探测」这个自愈路径。

**升级前留下的旧条目怎么办。** 1.4.0.0 及更早版本会把这类条目缓存成「目标不存在、退回 `.strm`」，升级后不会自动重算。触发一次即可刷新：

```bash
curl -s -H "$AUTH" "$BASE/Items/<itemId>/PlaybackInfo?StartTimeTicks=0" > /dev/null
```

或者对整库触发一次「刷新元数据 → 替换所有元数据」（较慢，但一次性）。确认生效：`MediaSources[0].Path` 变成真实路径、`Protocol` 为 `File`。

**要保留旧行为时**（例如你的存储是普通本地盘、就是希望缺失目标别发布），把 `RequireExistingTarget` 设成 `true`：目标不可见时条目会继续退回 `.strm`，等文件可见后靠下一次 `PlaybackInfo` 重探测自愈——也就是 1.4.0.0 的行为。

---

## 5. `meta.json` 权限导致启动 FTL

### 5.1 症状

- 站点 **503**，`systemctl is-active jellyfin` 是 `activating` 或 `failed`。
- 日志（`journalctl -u jellyfin -n 100` 或最新 `jellyfin*.log`）：

```
[ERR] Error creating "StrmLocalPathFix.Plugin"
System.UnauthorizedAccessException: Access to the path '<插件目录>/StrmLocalPathFix/meta.json' is denied.
 ---> System.IO.IOException: Permission denied
[FTL] Error while starting server
```

### 5.2 根因

Jellyfin 启动时会调用 `PluginManager.SaveManifest()` **重写插件的 `meta.json`**（补上 `status` / `autoUpdate` / `timestamp` 等）。目录或文件属主是 `root:root` 时，运行 Jellyfin 的用户没有写权限 → 插件实例化抛异常 → 异常冒到启动路径 → **整个服务器启动中止**。

注意严重性：这不是「插件不可用」，是「**站点起不来**」。所以别用「先 `cp` 成 root、再补 `chown`」这种两步操作，中间态被重启撞上就是一次事故。

### 5.3 处置

先确认真实的运行用户（容器部署常见 `PUID=0`，那就该是 `root:root`）：

```bash
ps -o user=,pid= -C jellyfin        # 宿主机 systemd 部署
docker exec <容器名> id              # 容器部署
```

然后按该用户改属主：

```bash
PLUGIN_DIR=/var/lib/jellyfin/plugins/StrmLocalPathFix
sudo chown -R jellyfin:jellyfin "$PLUGIN_DIR"
sudo chmod 755 "$PLUGIN_DIR"
sudo chmod 644 "$PLUGIN_DIR"/*
sudo systemctl restart jellyfin
```

没有 `sudo` 时走容器通道（`nsenter -t 1 -m` 之后**就是宿主根目录，路径不要加 `/host` 前缀**）：

```bash
docker run --rm --privileged --network=host --pid=host -v /:/host:rslave alpine:latest \
  nsenter -t 1 -m -- bash -c 'chown -R jellyfin:jellyfin /var/lib/jellyfin/plugins/StrmLocalPathFix && systemctl restart jellyfin'
```

Jellyfin 本身在容器里：

```bash
docker exec -u root <容器名> chown -R jellyfin:jellyfin /config/plugins/StrmLocalPathFix
docker restart <容器名>
```

### 5.4 确认修好了

```bash
stat -c '%U:%G %a %n' /var/lib/jellyfin/plugins/StrmLocalPathFix /var/lib/jellyfin/plugins/StrmLocalPathFix/*
```

期望目录 `jellyfin:jellyfin 755`、三个文件 `jellyfin:jellyfin 644`，并且重启后 **`meta.json` 的大小和 mtime 变了**——这是 Jellyfin 成功回写它的证据，也就是属主正确的证据。属主不对时这次回写会抛上面那个异常。

---

## 6. `0Harmony` 未加载（collectible 加载上下文）

### 6.1 症状

插件在面板里显示 `Active`，日志里也有 `Loaded plugin: StrmLocalPathFix <版本>`，但**没有 `STRMFIX ACTIVE`**。`DEGRADED` 行会写成：

```
STRMFIX DEGRADED: patches rolled back, plugin inactive: 0Harmony could not be loaded into a non-collectible context (loaded in a collectible context (patching will fail))
```

或者 bootstrap 那行直接暴露：

```
STRMFIX bootstrap: 0Harmony loaded in a collectible context (patching will fail)
STRMFIX bootstrap: 0Harmony not loaded
```

### 6.2 根因

Jellyfin 用 `PluginLoadContext` 加载插件，而这个上下文是 **`isCollectible: true`** 的。Harmony 在运行期生成 IL 时要用 `Assembly.GetType(string)` 按名字解析**自己的**类型，而 CLR 拒绝把名字解析到 collectible 程序集，于是抛：

```
NotSupportedException: Resolving to a collectible assembly is not supported
```

也就是说：**Harmony 不能活在插件的 collectible 上下文里**。插件的 `HarmonyBootstrap` 会把 `0Harmony.dll` 主动装进 `AssemblyLoadContext.Default`（非 collectible）；但如果 Jellyfin 已经先把 `0Harmony.dll` 装进了自己的 `PluginLoadContext`，那就来不及了。

触发条件只有两个：

1. **插件目录里存在 `StrmLocalPathFix.deps.json`** → 插件主机会用 `AssemblyDependencyResolver` 把 `0Harmony.dll` 解析进插件的 collectible 上下文。
2. **`meta.json` 的 `assemblies` 里列了 `0Harmony.dll`** → 等于让 Jellyfin 主动把它装进 `PluginLoadContext`。

### 6.3 处置

```bash
PLUGIN_DIR=/var/lib/jellyfin/plugins/StrmLocalPathFix
ls -la "$PLUGIN_DIR"
```

**必须恰好 3 个文件**：

```
StrmLocalPathFix.dll
0Harmony.dll
meta.json
```

按顺序做：

1. 删掉不该有的：`sudo rm -f "$PLUGIN_DIR"/{StrmLocalPathFix.deps.json,*.pdb,*.xml}`
2. 确认 `meta.json` 的 `assemblies` **只有主 DLL**：

   ```bash
   jq '.assemblies' "$PLUGIN_DIR/meta.json"
   # ["StrmLocalPathFix.dll"]      ← 正确
   # 绝对不能是 ["StrmLocalPathFix.dll", "0Harmony.dll"]
   ```

3. 确认 `0Harmony.dll` 与主 DLL **同目录**（`HarmonyBootstrap` 会先找同目录，再递归找下一层，但别依赖这个兜底）。
4. 确认 Harmony 版本 **≥ 2.4.2**。2.3.6 / 2.4.0 / 2.4.1 在 .NET 10 上会直接抛
   `System.PlatformNotSupportedException: CoreCLR version 10.0.x is not supported`（Harmony 内部 `PatchFunctions.UpdateWrapper`），补丁装不上。本项目固定用 `Lib.Harmony 2.4.3`。

   最可靠的核对方式是**直接和构建产物比哈希**，而不是去猜 DLL 里的版本号：

   ```bash
   md5sum "$PLUGIN_DIR/0Harmony.dll" ./out/0Harmony.dll    # 两值必须相同
   ```

   如果你手上的 `0Harmony.dll` 来源不明，用 release 包里的那一份覆盖它（`install -o jellyfin -g jellyfin -m 644`），别自己找 NuGet 上的旧版本。

5. 重启，期望：

   ```
   STRMFIX bootstrap: 0Harmony loaded in a non-collectible context
   ```

> `0Harmony.dll` **不在** `assemblies` 白名单里是**故意的**——它由插件自己加载。所以打发布包/迁移时必须记得把它和主 DLL 一起拷过去，缺了它插件只会 `DEGRADED`，不会让服务器起不来。

---

## 7. 插件显示旧版本号

### 7.1 症状

面板「我的插件」里版本号比刚装的新版本旧，或者 `/Plugins` 返回旧版本，但文件明明已经拷进去了。

### 7.2 三个真实原因

1. **旧目录没删干净。** 手动装过多个目录（`StrmLocalPathFix` / `StrmLocalPathFix-1.2` / 解压出的嵌套目录），Jellyfin 按目录扫描，旧的那份还在就还会被加载。
2. **三个文件不是同一次构建的。** 只换了 `StrmLocalPathFix.dll` 而 `meta.json` 还是旧的——面板列表读 `meta.json` 的 `version`，运行期版本读程序集版本，两者会打架。
3. **zip 解压多套了一层。** 变成 `<插件目录>/StrmLocalPathFix/StrmLocalPathFix/StrmLocalPathFix.dll`。

### 7.3 排查

```bash
PLUGINS=/var/lib/jellyfin/plugins

# 1) 有几个候选目录
ls -la "$PLUGINS" | grep -i strmfix

# 2) 每个目录里的东西
for d in "$PLUGINS"/*StrmLocal*; do echo "== $d"; ls -la "$d"; done

# 3) 版本号来自两处，都要对
jq -r '.version' "$PLUGINS"/StrmLocalPathFix/meta.json          # 期望 1.3.1.0
md5sum "$PLUGINS"/StrmLocalPathFix/StrmLocalPathFix.dll          # 与本地构建产物比对

# 4) 运行期到底加载了哪个版本（权威）
LOG=$(ls -t /var/log/jellyfin/jellyfin*.log | head -1)
grep -F 'Loaded plugin: StrmLocalPathFix' "$LOG" | tail -3
grep -F 'Loaded assembly StrmLocalPathFix,' "$LOG" | tail -3
```

`grep -F 'Loaded plugin:'` 打的那一行来自 Jellyfin 实际加载的程序集，是**唯一权威**的版本号来源；面板数字可能与它不一致。

### 7.4 处置

1. 只保留一个目录：删掉多余的，包括嵌套的那一层。
2. 三个文件**同一次构建**一起拷（`install` 覆盖即可），然后清场：

   ```bash
   sudo rm -f "$PLUGINS"/StrmLocalPathFix/{StrmLocalPathFix.deps.json,*.pdb,*.xml}
   sudo chown -R jellyfin:jellyfin "$PLUGINS"/StrmLocalPathFix
   ```

3. 重启，回到上面的第 4 步确认 `Loaded plugin:` 的版本。
4. 浏览器端面板如果还显示旧值，强制刷新（面板会缓存插件列表）。

> 判断文件是否被替换过，用 `md5sum` 比对构建产物，**不要用 mtime**——`meta.json` 每次启动都会被 Jellyfin 重写，mtime 永远是新的。

---

## 8. 配置不生效

### 8.1 先确认"生效值"到底是什么

面板和 XML 都可能是你以为的值，进程里跑的才是真的：

```bash
curl -s -H "$AUTH" "$BASE/Plugins/9b0f4a52-1c6d-4f7e-9a3b-2d8c5e71b4a6/Configuration" \
  | jq '{Enabled,VerboseLogging,AllowedPathPrefixes,ExtraAllowedExtensions,IsHealthy,HealthStatus}'
```

接口返回的是**当前进程持有的配置对象**。接口值和 XML 不一致 = 进程还没重载。

### 8.2 四个必查点

**① 改完必须重启。** 补丁在 `IHostedService.StartAsync` 里一次性安装，运行期不热重载；配置对象也只在启动时从 XML 读。改完点「保存」不等于生效，`systemctl restart jellyfin` 才生效。

**② 配置文件在插件目录之外。**

```
<插件目录>/configurations/StrmLocalPathFix.xml
```

删插件目录**不会**删掉它。所以"重装成 1.3.1.0 了但行为还是 1.2 的样子"，八成是这份 XML 里还留着 1.2 时写入的 `<AllowedPathPrefixes>` 元素。

```bash
cat /var/lib/jellyfin/plugins/configurations/StrmLocalPathFix.xml
```

**③ `AllowedPathPrefixes` 为空 ≠ 关闭。** 语义是反的，别搞混：

| 值 | 含义 |
| --- | --- |
| 空（默认） | **允许任意本地绝对路径**，唯一的范围约束是媒体扩展名白名单 |
| 填了 N 个前缀 | 只接受这 N 个目录树下的目标，**其余全部拒绝** |
| 填了 `/`（或 `//`、`\`、`C:\`） | **全盘根**，等价于「允许任意本地绝对路径」。1.3.0.0 会把它规范化成空串后静默拒绝一切，1.3.1.0 起按本意解释 |

填的时候注意四条：

- 每个前缀一个 `<string>` 元素，不是逗号分隔。
- 按**目录边界**匹配：`/media/library` **不**匹配 `/media/libraryevil`。
- 前缀先 `Path.GetFullPath()` 规范化（解析 `..`）再比对，所以写 `../` 或相对路径没意义，写绝对路径。
- **空白项会被丢弃并打 Warning**（`STRMFIX: ignored N empty AllowedPathPrefixes entry/entries`），不会把范围闸悄悄关掉。日志里出现这行就说明配置写错了，去修 XML。

```xml
<?xml version="1.0" encoding="utf-8"?>
<PluginConfiguration xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
  <Enabled>true</Enabled>
  <VerboseLogging>false</VerboseLogging>
  <AllowedPathPrefixes>
    <string>/media/library</string>
  </AllowedPathPrefixes>
  <ExtraAllowedExtensions>
    <string>m2ts</string>
  </ExtraAllowedExtensions>
</PluginConfiguration>
```

**④ `ExtraAllowedExtensions` 只加扩展名，不放松其它任何一道闸。** 它接受 `m2ts` / `.m2ts` / `*.m2ts` 三种写法（大小写不敏感），但目标仍然必须是绝对本地路径、不含禁字符、不是 URI。内置白名单已覆盖 ffmpeg 能 demux 的常见容器：

- 视频：`mp4` `mkv` `ts` `m2ts` `mpg` `mpeg` `avi` `wmv` `mov` `flv` `webm` `m4v` `rmvb` `rm` `3gp` `ogv` `asf` `vob` `iso`
- 音频：`mp3` `flac` `aac` `m4a` `ogg` `wav` `opus` `wma`

所以"加了扩展名还是不行"通常是**另一个**闸在拒：去日志找 `STRMFIX: rejected ...` 的具体原因（[§4.3](#43-首行被路径策略拒绝了)）。

### 8.3 别忘了 `Enabled`

`Enabled=false` 时补丁装上了但全部透传，`IsHealthy` 依然是 `true`。这是唯一一个"健康但不起作用"的配置项。

---

## 9. PlaybackInfo 返回 `Container=strm`

`GET /Items/{id}/PlaybackInfo` 的 `MediaSources[0]` 是**唯一权威判据**（列表接口读 DB 缓存，不能用来判断）。看到 `strm` 先分类：

### 9.1 远程 `.strm`（`http` / `https` / `rtsp` / `rtp`）——**正常，不是 bug**

补丁对 4 个远程 scheme **不做任何改写**，交回未打补丁的上游实现（入口仍先过远程道的窄字符集，见 [§4.3](#43-首行被路径策略拒绝了)），所以：

- `Protocol` 是 `Http`（不是 `File`），`IsRemote` 是 `true`；
- `Path` 与 `.strm` 首行**逐字节相同**；
- `Container` 是 `strm`，`Size` 是**`.strm` 文本本身的字节数**（几十字节）。

这是上游对远程 URL 的原生行为（不探测容器、不探测真实大小），与本插件无关。**不要**为远程条目断言 `Container != strm`。要区分"上游没探测"和"插件把这条拒了"：后者会留一行 `STRMFIX: rejected unsafe strm line`。

### 9.2 本地条目却返回 Protocol=strm

按顺序排查，命中即停：

| # | 检查 | 判据 | 处置 |
| --- | --- | --- | --- |
| 1 | 插件是不是 `DEGRADED` | 日志 `STRMFIX DEGRADED` | [§3](#3-strmfix-degraded补丁全部回滚) |
| 2 | `IsHealthy` | 接口 `"IsHealthy": false` | 同上 |
| 3 | `Enabled` | 接口 `"Enabled": false` | 改回 `true` + 重启 |
| 4 | 条目是不是 shortcut | `Data.IsShortcut=false` 且 `RepairStaleShortcutItems=false`；或 `Path` 不以 `.strm` 结尾；或是"游离行"（`ParentId`/`TopParentId` 为 `NULL`） | 见 [§4.2](#42-这条条目不是-shortcut最常见)；CD2/CD3 这类 additional parts 见 [§9.5](#95-additional-partscd2cd3播出来是-strm-文本) |
| 5 | 首行是否被拒 | 日志 `STRMFIX: rejected ...` | 按原因改，见 [§4.3](#43-首行被路径策略拒绝了) |
| 6 | 目标文件在不在 | `ls -l <真实路径>` | **v1.5.0.0 起目标不存在不会导致这条退回 `strm`**（见 [§4.7](#47-新入库文件短暂不可见fuseclouddrive2-目录缓存)），所以这里只用来解释"为什么播放失败"或"为什么 `Size` 是 unknown"，不再是 `Protocol=strm` 的原因。仅当 `RequireExistingTarget=true` 时，目标缺失才会让 Postfix 早退、条目回到 `strm`——那是配置的预期结果，改回 `false` 即可。悬空 `.strm`：补文件，或修 `.strm`。若日志是 `symbolic link: unresolvable symbolic link`，说明 `.strm` 指向的链接本身悬空——修链接目标，补文件没用 |
| 7 | 目标文件权限 | `sudo -u jellyfin stat -c%s <真实路径>` | 给 jellyfin 读权限（目录 `x`、文件 `r`） |
| 8 | 扩展名 | 见 [§8.2 ④](#82-四个必查点) | 加 `ExtraAllowedExtensions` |

两点容易忽略的行为：

- **Postfix 默认不看目标文件在不在**（v1.5.0.0 起）。只要路径通过安全检查就改写媒体源；目标暂时不可见时 `Size` 保持上游原值（日志里显示 `(unknown bytes)`），其余字段照常发布。文件被删/改名后条目仍然发布真实路径，**失败发生在播放阶段**——这是有意的取舍，见 [§4.7](#47-新入库文件短暂不可见fuseclouddrive2-目录缓存)。把 `RequireExistingTarget` 设为 `true` 才会回到"目标不存在就不改写"的旧行为。
- **`Protocol=File` 但 `Container` 还是 `strm`**：只可能出现在目标路径没有扩展名（或扩展名为空）的情况下——Postfix 只有在 `extension.Length > 1` 时才改写 `Container`。给文件加正常扩展名即可。

### 9.3 `POST /Items/{id}/Refresh` 不是修复手段

实测该接口**不会**修复数据库里持久化的 `ShortcutPath`（返回 `204` 但 DB 不变），对悬空条目还会刷出一堆 `ffprobe failed - streams and format are both null`。

真正生效的是 `PlaybackInfo` 自己——它走 `BaseItem.GetVersionInfo` 的**实时计算**路径，被 Postfix 改写后直接返回正确值，**不需要预刷新**。

（元数据刷新只对一件事有用：让 `IsShortcut` 重新推导，见 4.2 / 9.2 第 4 条。从 v1.4 起，`.strm` 条目的陈旧 `IsShortcut` 也会被 `FFProbeVideoInfo.GetMediaInfo` 的 Prefix 在探测前就地补上，所以多数情况下连这一步都不需要。）

### 9.4 `MediaStreams` 为空 / `ffprobe failed`

不影响的，别被带跑：

- `MediaStreams` 为空受上游 `EnableRemoteContentProbe` 闸门约束，**不影响** `Protocol` / `Path` / `Container` / `Size`，也不影响 DirectPlay（客户端自己解码）。
- `ffprobe failed - streams and format are both null` 主要来自 §4.2 的游离行——它们不是 shortcut，补丁覆盖不到。

### 9.5 additional parts（CD2/CD3）播出来是 `.strm` 文本

**症状**：同一部影片的正片能正常 DirectPlay，但 CD2 / CD3（Jellyfin 里的 "additional parts"）点开播放的是几行文本；`PlaybackInfo` 对它们返回 `Container=strm`、`MediaStreams` 为空、`Size` 只有几十字节。

**根因**：`IsShortcut` 只在 `BaseVideoResolver.SetVideoType` **首次**解析条目时赋值。additional parts 以 `OwnerId` 挂在电影下，元数据刷新走的是 `Video.RefreshMetadataForOwnedVideo`，对**已存在**的行只做原地刷新，不会再跑一次 `SetVideoType`。所以库迁移之后这些行的 `IsShortcut` 会一直停在 `false`——`ProbeProvider.FetchShortcutInfo` 的 Prefix 挂在 `if (item.IsShortcut)` 分支里，根本进不去。

**怎么确认补丁生效**（按顺序）：

```bash
BASE=http://127.0.0.1:8096
AUTH="Authorization: MediaBrowser Token=\"$TOKEN\""
GUID='9b0f4a52-1c6d-4f7e-9a3b-2d8c5e71b4a6'

# 1) 三处补丁都装上了（应恰好三行 STRMFIX patched:）
LOG=$(ls -t /var/log/jellyfin/jellyfin*.log | head -1)
grep -F 'STRMFIX patched:' "$LOG" | tail -3

# 2) 修复开关是开的（默认 true）
curl -s -H "$AUTH" "$BASE/Plugins/$GUID/Configuration" | jq .RepairStaleShortcutItems

# 3) 直接查 CD2 那一条（列表接口读的是 DB 缓存，不能用）
curl -s -H "$AUTH" "$BASE/Items/<CD2 的 item id>/PlaybackInfo" \
  | jq '.MediaSources[0] | {Protocol, VideoType, Container, Size, Path}'
```

期望：`RepairStaleShortcutItems=true`；`grep` 出 `FFProbeVideoInfo.GetMediaInfo` / `ProbeProvider.FetchShortcutInfo` / `BaseItem.GetVersionInfo` 三行；CD2 的 `Protocol=File`、`VideoType=VideoFile`、`Container` 是真实容器（如 `mp4`）、`Size` 等于 `stat -c%s` 的真实文件大小。

若 `RepairStaleShortcutItems=false`，把开关打开后**不需要重启**——补丁每次探测都重新读 `Plugin.Instance.Configuration`，改完直接再放一次 CD2 即可。仍不行按 [§4.2](#42-这条条目不是-shortcut最常见) 的三条排除。

> 打开详细日志后，修复成功的行会先打一条 `STRMFIX stale shortcut repaired: <strm 文件> -> <本地绝对路径>`，随后才是 `STRMFIX shortcut: ...`——这条是判断"修复到底有没有跑到这条上"最直接的证据。若首行被策略拒绝，则改打 `STRMFIX: stale .strm row rejected: <strm 文件>: <原因>: <值>`，按 [§4.3](#43-首行被路径策略拒绝了) 处置。

---

## 10. 其它常见现象

### 10.1 `curl` 一律 401

认证头写错了。这个构建上：

| 写法 | 结果 |
| --- | --- |
| `Authorization: MediaBrowser Token="<TOKEN>"` | ✅ |
| `?ApiKey=<TOKEN>`（**大小写严格**） | ✅ |
| `X-Emby-Token: <TOKEN>` | ❌ 401 |
| `?api_key=<TOKEN>` | ❌ 401 |
| `Authorization: Bearer <TOKEN>` | ❌ 401 |

```bash
TOKEN='<在控制台 → 仪表盘 → API 密钥里创建>'
BASE='http://127.0.0.1:8096'
AUTH="Authorization: MediaBrowser Token=\"$TOKEN\""
```

### 10.2 `curl` 400

- `PlaybackInfo` 的 `UserId` 传了非 GUID 值 → 去掉这个参数（带合法 GUID 或不带都返回 200）。
- `ItemId` 用了 8 位短 id → 必须完整 GUID：

  ```
  The value '2791A553' is not valid.
  ```

### 10.3 列表一片 `strm`，但单条正常

列表接口走 DB 里的陈旧 `ShortcutPath` 缓存，`PlaybackInfo` 才是实时计算。**列表不能作为判据。**

### 10.4 只有部分条目好

- `.strm` 只读**第一条**有效行（跳过空行与 `#` 注释），多行文件的其余行被忽略。
- 只处理 `Video`，不处理 `Audio`。

---

## 11. 收集证据

报问题（或贴到 issue 里）之前，把这几样的输出收齐，基本能直接定位：

```bash
PLUGIN_DIR=/var/lib/jellyfin/plugins/StrmLocalPathFix
LOG=$(ls -t /var/log/jellyfin/jellyfin*.log | head -1)

# 1) 版本与文件形态（必须恰好 3 个文件）
ls -la "$PLUGIN_DIR"
stat -c '%U:%G %a %n' "$PLUGIN_DIR" "$PLUGIN_DIR"/*
jq -c '{version, targetAbi, assemblies}' "$PLUGIN_DIR/meta.json"

# 2) 服务与服务器版本
systemctl is-active jellyfin
curl -s http://127.0.0.1:8096/System/Info/Public | jq -c '{Version, OperatingSystem}'

# 3) 补丁状态（最新一次启动）
grep -F 'STRMFIX' "$LOG" | tail -20

# 4) 拒绝日志（有没有被策略拦下）
grep -F 'STRMFIX: rejected' "$LOG" | tail -20

# 5) 生效配置
curl -s -H "$AUTH" "$BASE/Plugins/9b0f4a52-1c6d-4f7e-9a3b-2d8c5e71b4a6/Configuration" | jq -c .

# 6) 单条断言
curl -s -H "$AUTH" "$BASE/Items/<完整GUID>/PlaybackInfo" \
  | jq -c '.MediaSources[0] | {Path,Protocol,Container,IsRemote,Size,SupportsDirectStream,VideoType}'
```

贴之前把真实路径、内网地址、令牌替换成占位符——仓库自带 `.\tools\check-privacy.ps1` 可以自查（`exit 0` 才算干净）。

---

## 12. 与其它 strm 补丁插件共存

**结论：不要同时启用两个 strm 补丁插件。** 只留 `StrmLocalPathFix`。

### 12.1 为什么

本插件装的是三处 Harmony 补丁，目标是上游的**私有实现方法**：

| 补丁 | 目标方法 | 作用 |
| --- | --- | --- |
| Prefix | `FFProbeVideoInfo.GetMediaInfo(Video, CancellationToken)` | 探测前把 `.strm` 条目的 `IsShortcut` 补成 `true`（受 `RepairStaleShortcutItems` 控制），修陈旧行 |
| Prefix | `ProbeProvider.FetchShortcutInfo(BaseItem)` | 在判断「是不是远程 URL」之前接管，把本地绝对路径的首行接成 `ShortcutPath` |
| Postfix | `BaseItem.GetVersionInfo(...)` | 把 `MediaSources` 从 `strm` 改写成本地文件的真实容器/大小/路径 |

任何同类的 strm 补丁插件（把 `.strm` 首行接成本地路径、并让 DirectPlay 成立）都必须补在**同一组方法**上——上游没有别的可下手的点。于是：

- **顺序不确定。** Harmony 的补丁链按安装顺序执行，而安装顺序取决于插件目录扫描顺序、`meta.json` 的 `targetAbi`、以及各插件 `StartAsync` 的完成时序，都不是稳定契约。多个 Prefix 里只要有一个先返回 `false`（短路），后面的就不执行；谁先谁后决定了**哪一份实现生效**。
- **症状是「一半好一半坏」。** 表现为部分条目 `PlaybackInfo` 正常、部分仍返回 `Container=strm`，而且**换个时间重启可能换成另一批**。这类「不稳定」最容易被误判成「某些 `.strm` 文件写错了」。
- **`UnpatchAll` 只撤自己那一份。** 两个插件各自在 `StartAsync` 里 `UnpatchAll`，互不知情。卸载/禁用其中一个后，另一个的补丁链可能停在「以为还装着」的状态，只有**重启**才恢复。

### 12.2 实例：JellySTRMprobe

`JellySTRMprobe`（`JellySTRMprobe_1.2.0.0`）是同一作者早期的探针实现，补的正是这组方法。生产环境的插件目录下它**仍然存在**，处于 `Disabled` 状态。

`Disabled` 不等于「不影响」：

- `Disabled` 只是让 Jellyfin 不启动它的 `IHostedService`，**目录还在**；重新启用、或某个升级流程重新认领了那份 `meta.json`，补丁就会装上。
- 反过来，如果它是**先**装的、后来被禁用，它当年装上的补丁是否已经撤干净，取决于它自己有没有正确 `UnpatchAll`——旧版本未必有。

### 12.3 怎么查、怎么处置

```bash
PLUGINS=/path/to/plugins          # 常见为 /var/lib/jellyfin/plugins

# 1) 列出所有插件目录，找名字里带 strm / probe / shortcut 的
ls -1 "$PLUGINS"

# 2) 看它们的 meta.json（名字、版本、guid、是否 disabled 由 Jellyfin 的插件状态决定）
for d in "$PLUGINS"/*/; do
  [ -f "$d/meta.json" ] && jq -c '{name, version, guid}' "$d/meta.json"
done
```

```bash
# 3) 运行期确认到底装了哪些 Harmony 补丁：看启动日志里的插件加载与 STRMFIX 行
LOG=$(ls -t /var/log/jellyfin/jellyfin*.log | head -1)
grep -E 'Loaded plugin:|STRMFIX (ACTIVE|DEGRADED)' "$LOG" | tail -20
```

日志里出现 `Loaded plugin: JellySTRMprobe`（或任何第二个 strm 补丁插件）就是共存状态。

处置：

1. **停 Jellyfin**（`systemctl stop jellyfin`）。
2. 把另一个插件的目录**移出** `plugins/`（不要只靠控制台的 Disabled 开关；移走才能保证它不会被重新认领）。建议先 `mv` 到备份目录，别直接删。
3. 确认 `plugins/StrmLocalPathFix/` 仍是恰好 3 个文件（`StrmLocalPathFix.dll`、`0Harmony.dll`、`meta.json`），属主是运行 Jellyfin 的用户。
4. **启动 Jellyfin**，按 [verification.md](verification.md) 重跑一遍：必须看到 `STRMFIX ACTIVE: active: both patches installed`，且 `PlaybackInfo` 抽样全部 `Protocol=File`。
5. 若此前「一半好一半坏」，这一步之后应当**全部**变好；仍然坏的那些按 [§4](#4-上游-non-remote-strm-path-警告仍出现) / [§9.2](#92-本地条目却返回-protocolstrm) 单独查——那才是文件本身或库结构的问题。
