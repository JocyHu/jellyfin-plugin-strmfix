# StrmLocalPathFix

让 Jellyfin 重新把 `.strm` 里指向**本地绝对路径**的目标当作真实媒体源暴露出来 —— 不修改 `.strm` 文件一个字节。

Jellyfin 10.11.7+ / 13.x 出于安全修复 [GHSA-j2hf-x4q5-47j3](https://github.com/jellyfin/jellyfin/security/advisories/GHSA-j2hf-x4q5-47j3) 主动丢弃 `.strm` 中指向本地磁盘的绝对路径（只接受 `http` / `https` / `rtsp` / `rtp`）。本插件用 Lib.Harmony 2.4.3 在运行时给 `ProbeProvider.FetchShortcutInfo`（Prefix）与 `BaseItem.GetVersionInfo`（Postfix）打补丁，把这些路径重新按 `MediaProtocol.File` 暴露成可用媒体源。

## 通过插件存储库安装

控制台 → **插件** → **存储库**，新增一个存储库，URL 填：

```
https://raw.githubusercontent.com/JocyHu/jellyfin-plugin-strmfix/main/manifest.json
```

然后在 **目录** 里找到 `StrmLocalPathFix` 安装，重启 Jellyfin。

## 手动安装

发布包（zip）里只有 3 个文件，全部放进 `<plugins>/StrmLocalPathFix/`（`<plugins>` 即 Jellyfin 插件目录，常见位置如 `/path/to/plugins/`）：

```
StrmLocalPathFix.dll
0Harmony.dll
meta.json
```

**目录与文件的属主必须是运行 Jellyfin 的那个用户**（例如 `jellyfin:jellyfin`），否则 Jellyfin 启动时无法回写 `meta.json`，会直接启动失败：

```bash
chown -R jellyfin:jellyfin /path/to/plugins/StrmLocalPathFix
chmod 755 /path/to/plugins/StrmLocalPathFix
chmod 644 /path/to/plugins/StrmLocalPathFix/*
```

> 不要额外拷入 `StrmLocalPathFix.deps.json`、`.pdb`、`.xml` —— 它们会让插件主机把 `0Harmony.dll` 解析进插件的 collectible 加载上下文，导致补丁静默失效。

## 配置

配置文件：`<plugins>/configurations/StrmLocalPathFix.xml`

```xml
<?xml version="1.0" encoding="utf-8"?>
<PluginConfiguration xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
  <Enabled>true</Enabled>
  <VerboseLogging>false</VerboseLogging>
  <AllowedPathPrefixes>
    <string>/volume2/CloudNAS</string>
  </AllowedPathPrefixes>
</PluginConfiguration>
```

| 配置项 | 默认值 | 说明 |
| --- | --- | --- |
| `Enabled` | `true` | 总开关。`false` 时两处补丁全部透传，行为完全等同于原生 Jellyfin。 |
| `VerboseLogging` | `false` | 逐条打印被接受的映射，排障用，平时关闭。 |
| `AllowedPathPrefixes` | `/volume2/CloudNAS` | 允许 `.strm` 指向的目录树，每个前缀一个 `<string>` 元素。空/缺失时回落到默认值，**永远不会变成放行一切**；按目录边界匹配（`/volume2/CloudNAS` 不匹配 `/volume2/CloudNASevil`）；先 `Path.GetFullPath()` 规范化（解析 `..`）再比对前缀。 |

## 安全边界

本插件主动重开了一个上游已关闭的攻击面：`.strm` 首行会被拼进 `ffprobe` / `ffmpeg` 命令行，也能通过 `?static=true` 直接下发，因此可用于任意文件读、任意文件写与参数注入。

收敛入口只有 `PathPolicy.Classify()` 一个，**顺序本身就是安全设计**：

1. 空值 → 拒绝。
2. **禁字符检查先于一切 URL 判定** → 拒绝双引号、单引号、反引号、`$`、`&`、`|`、`;`、`<`、`>` 共 9 个字符，外加所有控制字符。必须放在前面，否则 `http://host/a" -o "/tmp/x` 会因「以 http 开头」被当成合法远程 URL 放行。
3. 上游支持的 4 个 scheme（`http` / `https` / `rtsp` / `rtp`）→ 交回**未打补丁的原实现**，与原生行为完全一致。
4. 其它任何 `://` → 拒绝。
5. 必须是绝对路径 → 否则拒绝。
6. `Path.GetFullPath` 规范化 → 失败则拒绝；规范化之后**再做一次**禁字符检查。
7. 目录边界前缀校验 → 不在 `AllowedPathPrefixes` 内则拒绝。

拒绝时统一打 Warning，日志值转义控制字符并截断到 200 字符，防止伪造日志行。

**使用约束：** 媒体库目录只能给可信账号写（能写 `.strm` 的人等价于能让 Jellyfin 读/下发该进程可读的任意文件并触发 `ffprobe`）；`AllowedPathPrefixes` 保持最小集合，不要写成 `/`；不要在媒体库目录可被不可信用户写入或多租户的环境使用。白名单只约束**路径范围**，不约束**写入者身份**。

## 已知限制

1. **仅支持 Jellyfin 13.x。** 补丁目标是私有实现细节，插件在 `StartAsync` 里先做运行时版本闸门，主版本不等于 13 就直接 DEGRADED，**连 Harmony 都不加载**。`meta.json` 的 `targetAbi` 只是**下限**，Jellyfin 不会因 ABI 不匹配拒绝加载；升级到 14+ 必须重新构建插件。
2. **只支持本地绝对路径，以及上游本来就支持的 `http` / `https` / `rtsp` / `rtp`。** 其它 scheme（`file://`、`ftp://`、`udp://`、`rtmp://`、`smb://` 等）一律拒绝。
3. **`0Harmony.dll` 必须随安装包一起分发。** `meta.json` 的 `assemblies` 只列 `StrmLocalPathFix.dll`：上游 `PluginLoadContext` 是 collectible ALC，Harmony 在其中无法工作（`NotSupportedException: Resolving to a collectible assembly is not supported`）。插件由 `HarmonyBootstrap.EnsureLoaded()` 通过 `AssemblyLoadContext.Default.LoadFromAssemblyPath` 从插件目录自行加载它 —— 所以它不在 `assemblies` 里，但**必须与主 DLL 同目录**。缺了它插件只会 DEGRADED，不会让服务器起不来。
4. **上游改方法签名会 DEGRADED，而非静默失效。** 两处补丁任一装不上就 `UnpatchAll` 全撤，服务器回到完全原生状态并只打一行 `STRMFIX DEGRADED:`，绝不留下「Prefix 装了、Postfix 没装」的半补丁状态。
5. `.strm` 只读第一条有效行（跳过空行与 `#` 注释）；只处理 `Video` 不处理 `Audio`；`Bitrate` 不重算、`SupportsDirectStream` 置 `true`、`MediaStreams` 可能为空（受上游 `EnableRemoteContentProbe` 闸门约束），均不影响 DirectPlay。

## 如何确认生效

**1. 启动日志**（重启后 30 秒内）：

```
STRMFIX ACTIVE: "active: both patches installed"
```

看到 `STRMFIX DEGRADED:` 则是没生效（站点已退回原生行为）。

**2. 插件配置接口**（需要 API 密钥：控制台 → 仪表盘 → API 密钥）：

```bash
curl -s -H 'Authorization: MediaBrowser Token="<token>"' \
  'http://<jellyfin-host>:8096/Plugins/9b0f4a52-1c6d-4f7e-9a3b-2d8c5e71b4a6/Configuration'
# {"Enabled":true,"VerboseLogging":false,"AllowedPathPrefixes":["/volume2/CloudNAS"],
#  "IsHealthy":true,"HealthStatus":"active: both patches installed"}
```

`IsHealthy` 为 `true` 即两处补丁都装上了。

**3. 播放信息接口**（唯一权威判据）：

```bash
curl -s -H 'Authorization: MediaBrowser Token="<token>"' \
  'http://<jellyfin-host>:8096/Items/<item-id>/PlaybackInfo' | python3 -m json.tool
```

`MediaSources[0]` 里应看到 `"Protocol": "File"`、`"Path"` 是真实的 mp4 绝对路径（而不是 `.strm` 路径）、`"Container": "mp4"`。

## License

[MIT](LICENSE) © 2026 JocyHu

运行时依赖 [Lib.Harmony](https://github.com/pardeike/Harmony) 2.4.3（MIT，© Andreas Pardeike），详见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
