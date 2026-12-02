# 验证：怎么确认装对了

本页是**判据清单**。每一节给出一条断言、一条命令、一个期望输出。全部通过 = 插件在这个库上确实生效。

先记住一个优先级：**`PlaybackInfo` 是唯一权威判据**。插件列表、仪表盘数字、库列表都可能来自缓存或 `meta.json`，都不能用来判断补丁是否生效。

准备三个变量（认证姿势见 §0）：

```bash
BASE='http://127.0.0.1:8096'
TOKEN='<控制台 → 仪表盘 → API 密钥 → 新建>'
AUTH="Authorization: MediaBrowser Token=\"$TOKEN\""
```

---

## 0. 认证方式（先解决 401）

这个构建上只有两种写法能用：

| 写法 | 结果 |
| --- | --- |
| `-H "Authorization: MediaBrowser Token=\"$TOKEN\""` | ✅ |
| `?ApiKey=$TOKEN`（**大小写严格**） | ✅ |
| `-H "X-Emby-Token: $TOKEN"` | ❌ 401 |
| `?api_key=$TOKEN` | ❌ 401 |
| `-H "Authorization: Bearer $TOKEN"` | ❌ 401 |

先自检一次：

```bash
curl -s -o /dev/null -w '%{http_code}\n' -H "$AUTH" "$BASE/System/Info"
# → 200 表示认证姿势对了
```

> `GET /System/Info/Public` 不需要认证，用它测连通性；`GET /System/Info` 需要认证，用它测 token。

---

## 1. 日志三行（最快、最直接）

```bash
LOG=$(ls -t /var/log/jellyfin/jellyfin*.log | head -1)   # 容器部署是 /config/log/log_*.log
grep -F 'STRMFIX' "$LOG" | tail -20
```

一次成功的启动，`STRMFIX` 相关输出应当是这 5 行（顺序固定）：

```
[INF] STRMFIX server version: 13.0.0.0 (jellyfin)
[INF] STRMFIX bootstrap: 0Harmony loaded in a non-collectible context
[INF] STRMFIX patched: ProbeProvider.FetchShortcutInfo
[INF] STRMFIX patched: BaseItem.GetVersionInfo
[INF] STRMFIX ACTIVE: active: both patches installed
```

三行关键断言的判据：

| 断言 | 期望 | 不满足时 |
| --- | --- | --- |
| `STRMFIX server version:` | 出现，且版本以 `13.` 开头 | 主版本不是 13 → 插件拒绝打补丁，见 [troubleshooting.md §3.2](troubleshooting.md#32-版本闸门拒绝) |
| `STRMFIX bootstrap:` | 后面紧跟 `0Harmony loaded in a non-collectible context` | 出现 `collectible context` 或 `not loaded` → [troubleshooting.md §6](troubleshooting.md#6-0harmony-未加载collectible-加载上下文) |
| `STRMFIX ACTIVE:` | 存在，且 `active: both patches installed` | 出现 `STRMFIX DEGRADED:` → [troubleshooting.md §3](troubleshooting.md#3-strmfix-degraded补丁全部回滚) |

用 systemd 的话等价：

```bash
sudo journalctl -u jellyfin --since '5 min ago' --no-pager | grep -F 'STRMFIX'
```

**计数器口径的坑**：`grep -c` 数的是**整个文件的历史累计**，重启过几次就累计几次，不区分哪次启动。

```bash
grep -cF 'STRMFIX ACTIVE'   "$LOG"   # 重启 3 次就是 3，正常
grep -cF 'STRMFIX DEGRADED' "$LOG"   # 只要曾经出现过就 >0，不代表当前有问题
```

判断**当前**状态，只数最近一次启动之后的行：先从最近的 `Loaded plugin:` 处开始截取，或者干脆用 §2 的 `IsHealthy`。

---

## 2. `GET /Plugins`（插件在位）

```bash
curl -s -H "$AUTH" "$BASE/Plugins" \
  | jq -r '.[] | select(.Id=="9b0f4a521c6d4f7e9a3b2d8c5e71b4a6") | "\(.Name) \(.Version) \(.Status)"'
```

期望：

```
StrmLocalPathFix 1.3.1.0 Active
```

- `Id` 用**无连字符**形式（`9b0f4a521c6d4f7e9a3b2d8c5e71b4a6`）；带连字符的形式只在 URL 路径里用。
- `Status` 是 `Active` 只代表 Jellyfin 认了这个插件，**不代表补丁装上了**——用 `IsHealthy` 判断。
- `Version` 来自 `meta.json`。想确认运行期真实加载的版本：

  ```bash
  grep -F 'Loaded plugin: StrmLocalPathFix' "$LOG" | tail -1
  ```

  两者不一致 → 旧文件没清干净，见 [troubleshooting.md §7](troubleshooting.md#7-插件显示旧版本号)。

---

## 3. `GET /Plugins/{guid}/Configuration`（补丁健康）

```bash
curl -s -H "$AUTH" "$BASE/Plugins/9b0f4a52-1c6d-4f7e-9a3b-2d8c5e71b4a6/Configuration" \
  | jq '{Enabled, VerboseLogging, AllowedPathPrefixes, ExtraAllowedExtensions, IsHealthy, HealthStatus}'
```

健康时的期望输出：

```json
{
  "Enabled": true,
  "VerboseLogging": false,
  "AllowedPathPrefixes": [],
  "ExtraAllowedExtensions": [],
  "IsHealthy": true,
  "HealthStatus": "active: both patches installed"
}
```

断言：

| 字段 | 期望 | 说明 |
| --- | --- | --- |
| `IsHealthy` | `true` | 两处补丁都装上了 |
| `HealthStatus` | `"active: both patches installed"` | 与 `STRMFIX ACTIVE:` 日志行同源 |
| `Enabled` | `true` | `false` 时补丁装上但全部透传，**`IsHealthy` 依然是 `true`** |
| `AllowedPathPrefixes` | 按你的策略 | **空数组 = 允许任意本地路径**，不是"禁止"；填 `/` 表示全盘根，也是"任意"，与空数组等价 |

`IsHealthy` / `HealthStatus` 是只读运行时状态（`[XmlIgnore]`），不会被写进配置文件，也不能通过 API 改。它们由服务端计算，是除日志之外**最可靠的补丁状态来源**。

---

## 4. `GET /web/ConfigurationPage?name=StrmLocalPathFix`（配置页在位）

插件实现了 `IHasWebPages`，页面以**内嵌资源**形式提供，不需要额外部署静态文件。这条断言证明"内嵌资源名与主 DLL 里的资源对得上"。

```bash
# 必须是已登录的管理员会话，用 API key 走不通（这个是 web 页面，不是 API）
curl -s -o /dev/null -w '%{http_code}\n' \
  "$BASE/web/ConfigurationPage?name=StrmLocalPathFix"
```

期望：`200`。

- `404` → 内嵌资源没打进 DLL，或 DLL 不是这个构建。
- `302` → 未登录，浏览器里先登录再访问。

浏览器等价路径：**控制台 → 插件 → 我的插件 → StrmLocalPathFix → 设置**。

页面里「运行状态」区域的绿色「正常」等价于 `IsHealthy: true`；红色「未生效」时右侧给出的原因与 `HealthStatus` 文本相同。

---

## 5. `GET /Items/{id}/PlaybackInfo`（唯一权威判据）

### 5.1 单条断言

```bash
ITEM='<完整 GUID>'      # 必须 32 位完整 GUID，短 id 会 400

curl -s -H "$AUTH" "$BASE/Items/$ITEM/PlaybackInfo" \
  | jq '.MediaSources[0] | {Path, Protocol, Container, IsRemote, Size, SupportsDirectStream, VideoType}'
```

本地路径 `.strm` 生效时的期望：

```json
{
  "Path": "/media/library/Example Studio/EXAMPLE-001/EXAMPLE-001.mp4",
  "Protocol": "File",
  "Container": "mp4",
  "IsRemote": false,
  "Size": 1264160456,
  "SupportsDirectStream": true,
  "VideoType": "VideoFile"
}
```

逐字段断言：

| 字段 | 断言 | 含义 |
| --- | --- | --- |
| `Protocol` | `== "File"` | 补丁生效的核心证据。原生行为是 `"strm"` |
| `Path` | 是**真实媒体文件**的绝对路径 | 不是 `.strm` 文件的路径 |
| `Container` | 是真实容器（`mp4`/`mkv`/…），不是 `strm` | Postfix 按扩展名改写 |
| `IsRemote` | `false` | 本地文件 |
| `Size` | `== stat` 出来的真实字节数（§5.2） | 不是 `.strm` 文本的字节数 |
| `SupportsDirectStream` | `true` | Postfix 置位 |
| `VideoType` | `"VideoFile"` | 不是 `"Placeholder"` |

### 5.2 `Size` 必须与磁盘真实字节数相等

这是最容易发现"看起来对、其实不对"的断言：

```bash
REAL=$(curl -s -H "$AUTH" "$BASE/Items/$ITEM/PlaybackInfo" | jq -r '.MediaSources[0].Path')
curl -s -H "$AUTH" "$BASE/Items/$ITEM/PlaybackInfo" | jq -r '.MediaSources[0].Size'
stat -c%s "$REAL"
```

两个数字必须相等。不相等说明 `Path` 指的文件不是你以为了的那个（常见于符号链接指向别处、或路径里有多余的转义）。注意 1.3.1.0 起本地符号链接会被解析：`Path` 报的是**解析后的真实目标**，而不是 `.strm` 里写的那个链接路径，所以拿 `.strm` 首行去 `stat` 也可能对不上——以接口返回的 `Path` 为准。

### 5.3 两个 API 陷阱

- **`ItemId` 必须完整 GUID。** 传 8 位短 id 返回 **400**：

  ```
  The value '2791A553' is not valid.
  ```

- **`UserId` 参数最好省略。** 带**合法** GUID 或不带都返回 200；带非 GUID 值（如 `UserId=deadbeef`）会 **400**。

### 5.4 批量抽样（推荐 10–30 条）

单条通过不代表全库通过。抽一批条目跑同样的断言：

```bash
for ITEM in <GUID1> <GUID2> <GUID3>; do
  curl -s -H "$AUTH" "$BASE/Items/$ITEM/PlaybackInfo" \
    | jq -r --arg id "$ITEM" '
        .MediaSources[0] as $m
        | [$id, $m.Protocol, $m.Container, ($m.Size|tostring), $m.Path] | @tsv'
done
```

判据：每行都是 `File` + 真实容器 + 正数字节数 + 真实路径。**任何一行出现 `strm` 就单独查那一条**（见 [troubleshooting.md §9.2](troubleshooting.md#92-本地条目却返回-protocolstrm)）。

抽样时务必要覆盖：

- 至少一个**本地路径** `.strm`（这是本插件的作用对象）；
- 至少一个**远程 `http`/`https`** `.strm`（验证远程没被破坏，见 §6）；
- 最好覆盖不同顶级目录，确认没有目录级策略差异。

---

## 6. 远程 `.strm` 回归（确认没破坏原生行为）

这条**必须做**——插件的安全边界之一就是"远程媒体源仍由上游原实现构造"。

```bash
for ITEM in <远程条目 GUID1> <远程条目 GUID2>; do
  curl -s -H "$AUTH" "$BASE/Items/$ITEM/PlaybackInfo" \
    | jq -c '.MediaSources[0] | {Protocol, IsRemote, Container, Size, Path}'
done
```

远程条目的**正确**期望（与本地条目相反）：

```json
{"Protocol":"Http","IsRemote":true,"Container":"strm","Size":65,"Path":"http://192.0.2.10:8080/Example%20Studio/EXAMPLE-001/EXAMPLE-001.mp4"}
```

| 字段 | 断言 |
| --- | --- |
| `Protocol` | `"Http"` |
| `IsRemote` | `true` |
| `Path` | 与 `.strm` **首行逐字节相同** |
| `Container` | `"strm"`（**这是正常的**，不要断言它不等于 `strm`） |
| `Size` | `.strm` 文本本身的字节数（几十字节），不是媒体大小 |

> 上游对远程 URL **不探测容器、不探测真实大小**，`Container=strm` / `Size=<文本字节数>` 是原生行为，与插件无关。补丁对远程分支不做任何改写，默认也不打日志（只有打开 `VerboseLogging` 才会多一行 `STRMFIX shortcut (remote, handled by Jellyfin)`）。把这一条写进断言，是为了防止有人"顺手修一下"而破坏远程播放。
>
> 但**入口检查不是原生的**：远程道用的是更窄的禁字符集（只拒 `"`、反引号、`$` 与所有控制字符），`'` `&` `\|` `;` `<` `>` 在这里放行。所以一个在原生 Jellyfin 下能播、但路径里带 `"`、反引号或 `$` 的远程 URL，在本插件下会被拒，日志留一行 `STRMFIX: rejected unsafe strm line`。这是有意的加严，不是回归；完整口径见 [README 的 `Classify` 分道决策表](../README.md#classify-分道决策表)。

---

## 7. Range 请求应得 206

`PlaybackInfo` 说 `Protocol=File` 只证明元数据对了；能拖动进度条才是真的能播。

```bash
ITEM='<完整 GUID>'
SIZE=$(curl -s -H "$AUTH" "$BASE/Items/$ITEM/PlaybackInfo" | jq -r '.MediaSources[0].Size')

curl -s -o /dev/null -D- \
  -H 'Range: bytes=0-1023' \
  "$BASE/Videos/$ITEM/stream?static=true&ApiKey=$TOKEN"
```

期望响应头：

```
HTTP/1.1 206 Partial Content
Content-Length: 1024
Content-Type: video/mp4
Accept-Ranges: bytes
Content-Range: bytes 0-1023/<SIZE>
```

三条断言：

1. 状态码 **`206`**（不是 `200`，也不是 `416`）。
2. `Content-Length: 1024`（请求了 1024 字节就返回 1024 字节）。
3. `Content-Range` 里的总长 **等于** §5.1 的 `Size`。

> 这里用 `?ApiKey=` 而不是 `Authorization` 头，是因为 `<video>` 标签发出的 Range 请求带不了自定义头——客户端能播，靠的就是这条通道。

再补一条 `416` 的合理性检查（目标文件小于 1 KiB 时会这样，多见于测试用小文件）：

```bash
curl -s -o /dev/null -w '%{http_code}\n' -H 'Range: bytes=999999999-' \
  "$BASE/Videos/$ITEM/stream?static=true&ApiKey=$TOKEN"
# → 416 说明 Range 语义正确（不是文件坏了）
```

---

## 8. 一次跑完的最小验收脚本

把上面所有断言串起来，通过就打印 `OK`：

```bash
#!/usr/bin/env bash
set -uo pipefail
BASE='http://127.0.0.1:8096'
TOKEN="${JELLYFIN_TOKEN:?先 export JELLYFIN_TOKEN}"
AUTH="Authorization: MediaBrowser Token=\"$TOKEN\""
GUID='9b0f4a52-1c6d-4f7e-9a3b-2d8c5e71b4a6'
ITEM="${1:?用法: ./accept.sh <item-guid>}"
fail=0

chk() { if [ "$2" = "$3" ]; then echo "OK   $1 = $2"; else echo "FAIL $1: 期望 $3，实得 $2"; fail=1; fi; }

# 1) 插件健康
J=$(curl -s -H "$AUTH" "$BASE/Plugins/$GUID/Configuration")
chk IsHealthy "$(echo "$J" | jq -r .IsHealthy)" true
chk HealthStatus "$(echo "$J" | jq -r .HealthStatus)" "active: both patches installed"

# 2) 单条 PlaybackInfo
P=$(curl -s -H "$AUTH" "$BASE/Items/$ITEM/PlaybackInfo")
chk Protocol "$(echo "$P" | jq -r '.MediaSources[0].Protocol')" File
chk IsRemote "$(echo "$P" | jq -r '.MediaSources[0].IsRemote')" false
chk VideoType "$(echo "$P" | jq -r '.MediaSources[0].VideoType')" VideoFile
chk SupportsDirectStream "$(echo "$P" | jq -r '.MediaSources[0].SupportsDirectStream')" true

SIZE=$(echo "$P" | jq -r '.MediaSources[0].Size')
REALPATH=$(echo "$P" | jq -r '.MediaSources[0].Path')
chk Size "$SIZE" "$(stat -c%s "$REALPATH")"

# 3) Range 206
CODE=$(curl -s -o /dev/null -w '%{http_code}' -H 'Range: bytes=0-1023' \
        "$BASE/Videos/$ITEM/stream?static=true&ApiKey=$TOKEN")
chk Range "$CODE" 206

[ "$fail" -eq 0 ] && echo '==> ACCEPT: PASS' || echo '==> ACCEPT: FAIL'
exit "$fail"
```

---

## 9. 判定总结表

| 检查项 | 通过条件 | 失败含义 |
| --- | --- | --- |
| 日志 `STRMFIX server version:` | 出现，版本 `13.x` | 版本闸门可能拒绝 |
| 日志 `STRMFIX bootstrap:` | `0Harmony loaded in a non-collectible context` | Harmony 加载上下文不对 |
| 日志 `STRMFIX ACTIVE:` | `active: both patches installed` | 补丁没装上 |
| `GET /Plugins` | `StrmLocalPathFix <版本> Active` | 插件没被 Jellyfin 认领 |
| `GET /Plugins/{guid}/Configuration` | `IsHealthy: true` | 补丁状态异常 |
| `GET /web/ConfigurationPage?name=StrmLocalPathFix` | `200`（管理员会话） | 内嵌页面缺失 |
| `PlaybackInfo` 本地条目 | `Protocol=File`、`Path` 真实、`Container=mp4`、`Size == stat` | 该条目未被补丁覆盖 |
| `PlaybackInfo` 远程条目 | `Protocol=Http`、`IsRemote=true`、`Path` == 首行 | 远程被破坏了 |
| Range 请求 | `206` + `Content-Range` 总长 == `Size` | 播不了 / 拖不动 |

任何一项失败，按 [troubleshooting.md](troubleshooting.md) 的对应章节排查。回滚见 [rollback.md](rollback.md)。
