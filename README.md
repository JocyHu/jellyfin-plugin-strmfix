# StrmLocalPathFix

让 Jellyfin 重新把 `.strm` 里指向**本地绝对路径**的目标当作真实媒体源暴露出来 —— 不修改 `.strm` 文件一个字节。

Jellyfin 10.11.7+ / 13.x 出于安全修复 [GHSA-j2hf-x4q5-47j3](https://github.com/jellyfin/jellyfin/security/advisories/GHSA-j2hf-x4q5-47j3) 主动丢弃 `.strm` 中指向本地磁盘的绝对路径（只接受 `http` / `https` / `rtsp` / `rtp`）。本插件用 Lib.Harmony 2.4.3 在运行时给 `FFProbeVideoInfo.GetMediaInfo`（Prefix，修复陈旧的 `IsShortcut=false`）、`ProbeProvider.FetchShortcutInfo`（Prefix）与 `BaseItem.GetVersionInfo`（Postfix）打补丁，把这些路径重新按 `MediaProtocol.File` 暴露成可用媒体源。

## 文档

| 文档 | 讲什么 | 什么时候看 |
| --- | --- | --- |
| [部署](docs/deploy.md) | 前置条件、编译、安装、**属主必须是运行 Jellyfin 的用户**、重启验证 | 第一次装，或者升级/重装 |
| [排障](docs/troubleshooting.md) | 症状 → 排查 → 处置。覆盖 `DEGRADED`、上游警告仍在、`meta.json` 权限导致启动失败、`0Harmony` 未加载、旧版本号、配置不生效、`Container=strm` | 装了但"没效果"，或者站点起不来 |
| [验证](docs/verification.md) | 日志三行、`/Plugins`、配置页、`PlaybackInfo` 断言字段、Range 应得 206 | 装完想知道到底生效没有 |
| [回滚](docs/rollback.md) | 回滚到原生、降级到旧版本、完全卸载与清理配置 | 要退回去，或者不再用了 |

先看这一页的 **如何确认生效** 一节，三分钟能判断个大概；要逐项验证再进 [docs/verification.md](docs/verification.md)。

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

## 不要与其它 strm 补丁插件同时启用

本插件靠 Harmony 在运行期改写三个上游方法：`FFProbeVideoInfo.GetMediaInfo`、`ProbeProvider.FetchShortcutInfo` 与 `BaseItem.GetVersionInfo`。**任何**其它做同一件事的插件（把 `.strm` 首行接成本地路径、改写 `GetVersionInfo` 让 DirectPlay 成立）都会和它抢同一组补丁点：

- Harmony 的补丁链顺序取决于各插件的加载顺序，而加载顺序不是稳定契约（取决于插件目录扫描顺序、`meta.json` 的 `targetAbi`、以及各自 `StartAsync` 的完成时序）。两边各自挂在同一个方法上的 Prefix 谁先返回 `false`（短路）不确定，结果可能是「一半条目生效、一半不生效」，也可能是两者互相覆盖后回到 `strm`。
- 两者各自都会在 `StartAsync` 里 `UnpatchAll` 自己的补丁，但 `UnpatchAll` 只撤自己那一份；卸载其中一个插件后，另一个的补丁链可能停在「以为还装着」的状态，只有重启才恢复。

实例：**JellySTRMprobe**（`JellySTRMprobe_1.2.0.0`，同一作者的早期探针实现）补的就是这组方法。它在插件目录里**处于 `Disabled` 状态也仍然需要确认**：`Disabled` 只表示 Jellyfin 不启用它（不跑它的 `IHostedService`，因此当前不装补丁），**目录和 `meta.json` 都还在**——重新启用、或某次升级/重装流程重新认领了那份 `meta.json`，补丁就会装上；而你无法从插件列表看出它过去是否曾经启用过、当年那份补丁有没有撤干净。

处置：**只留一个**。确认方式与卸载步骤见 [troubleshooting.md §12](docs/troubleshooting.md#12-与其它-strm-补丁插件共存)。

## 配置界面

插件实现了 Jellyfin 的 `IHasWebPages`，所以配置页和其它官方插件一样内嵌在仪表盘里，**不需要额外部署任何静态文件**。

打开方式：

**控制台 → 插件 → 我的插件 → StrmLocalPathFix → 设置**

（等价直链：`http://<jellyfin-host>:8096/web/ConfigurationPage?name=StrmLocalPathFix`，需要已登录的管理员会话。）

页面内容：

| 区域 | 说明 |
| --- | --- |
| **运行状态** | 只读。绿色「正常」表示全部补丁都装上了；红色「未生效」时右侧给出具体原因（版本不支持、`0Harmony.dll` 缺失、上游签名变动等）。这两个值由服务端计算，页面上改不了，也不会被写回配置文件。 |
| **启用补丁** | 对应 `Enabled`。关闭后全部补丁透传，行为完全等同于原生 Jellyfin。 |
| **修复旧库 additional parts** | 对应 `RepairStaleShortcutItems`，默认开启。修复迁移后 `IsShortcut` 停在 `false` 的 `.strm` 条目（典型是 CD2/CD3 等 additional parts，播放到的是 `.strm` 文本而不是视频）。关闭后回到旧行为：只处理本来就带该标记的条目。 |
| **要求目标文件已存在** | 对应 `RequireExistingTarget`，**默认关闭**。关闭时只要路径通过安全检查就直接发布，不等目标文件出现；开启则恢复 1.4.0.0 及更早版本的旧行为（目标不存在就不发布，条目退回 `.strm`）。详见下一节。 |
| **详细日志** | 对应 `VerboseLogging`。开启后逐条打印被接受的路径映射，排障用。 |
| **允许的本地路径前缀** | 对应 `AllowedPathPrefixes`，一行一个目录。**留空表示允许任意本地路径**（此时唯一的范围约束是扩展名白名单）。 |
| **额外允许的扩展名** | 对应 `ExtraAllowedExtensions`，一行一个，不含点，`m2ts` / `.m2ts` / `*.m2ts` 等价。 |

各字段的完整语义、默认值与安全含义见下一节 **配置**。

改完点「保存」，**需要重启 Jellyfin** 才会重新装载补丁（补丁在 `IHostedService.StartAsync` 里一次性安装，运行期不会热重载）。多行文本框里的空行会被忽略，每行首尾空白会被裁掉。

配置页与直接编辑 XML 完全等价，两者读写同一份 `<plugins>/configurations/StrmLocalPathFix.xml`。

## 配置

配置文件：`<plugins>/configurations/StrmLocalPathFix.xml`

```xml
<?xml version="1.0" encoding="utf-8"?>
<PluginConfiguration xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
  <Enabled>true</Enabled>
  <RepairStaleShortcutItems>true</RepairStaleShortcutItems>
  <VerboseLogging>false</VerboseLogging>
  <AllowedPathPrefixes />
  <ExtraAllowedExtensions />
  <RequireExistingTarget>false</RequireExistingTarget>
</PluginConfiguration>
```

| 配置项 | 默认值 | 说明 |
| --- | --- | --- |
| `Enabled` | `true` | 总开关。`false` 时全部补丁透传，行为完全等同于原生 Jellyfin。 |
| `RepairStaleShortcutItems` | `true` | 修复陈旧 `IsShortcut=false` 的 `.strm` 条目（迁移后 CD2/CD3 等 additional parts 播不了的根因）。开启时在探测前补上标记，让条目拿到真实的分辨率、码率与时长；关闭后回到旧行为，只处理本来就带该标记的条目。 |
| `VerboseLogging` | `false` | 逐条打印被接受的映射，排障用，平时关闭。 |
| `AllowedPathPrefixes` | 空（不限制目录） | **可选的收窄手段**。留空表示允许任意本地路径；填了则只接受这些目录树下的目标，每个前缀一个 `<string>` 元素。按目录边界匹配（`/mnt/media` 不匹配 `/mnt/mediaevil`）；先 `Path.GetFullPath()` 规范化（解析 `..`）再比对前缀。填 `/` 表示全盘根（等价于不限制）；空白项会被丢弃并打 Warning，不会把范围闸悄悄关掉。 |
| `ExtraAllowedExtensions` | 空 | 追加媒体扩展名，大小写不敏感，`m2ts` / `.m2ts` / `*.m2ts` 三种写法等价。内置白名单见下。 |
| `RequireExistingTarget` | `false` | 是否要求目标文件此刻**已存在**。默认 `false`：只要路径通过安全检查就发布，`Size` 拿得到就填、拿不到就保持上游原值。设为 `true` 恢复 1.4.0.0 及更早版本的旧行为——目标不存在就不发布，条目退回 `.strm`。**这不是安全开关**：扩展名白名单、`AllowedPathPrefixes`、符号链接解析在任何取值下都照常生效。 |

内置媒体扩展名白名单（第 6 道闸，始终生效）：

- 视频：`mp4` `mkv` `ts` `m2ts` `mpg` `mpeg` `avi` `wmv` `mov` `flv` `webm` `m4v` `rmvb` `rm` `3gp` `ogv` `asf` `vob` `iso`
- 音频：`mp3` `flac` `aac` `m4a` `ogg` `wav` `opus` `wma`

### 关于 `RequireExistingTarget`（v1.5.0.0 起默认关闭）

1.4.0.0 及更早版本在发布前会先 `File.Exists` 一次：目标不可见就不发布，媒体源退回 `.strm`。这在**云盘 FUSE 挂载**（CloudFS / clouddrive2 / rclone 等）上会踩坑——新入库的文件落盘后，目录项还要过几秒到几分钟才对内核可见，这期间条目会被判成「目标不存在」，UI 显示 `.strm` 路径、`Size` 是 `.strm` 文本的字节数、流信息为空，播放直接失败；等文件真正可见后，还要靠下一次 `PlaybackInfo` 触发重探测才自愈。

v1.5.0.0 起默认**解析即发布**：只要路径通过安全检查就写进媒体源，存在性不再参与决策。代价很直接——如果目标**真的**缺失（路径写错、文件被删），UI 里看到的是那个真实路径而不是 `.strm`，播放时才失败，而不是提前暴露「文件不在」。需要旧行为时把 `RequireExistingTarget` 设为 `true`。

`Size` 也改成尽力而为：`FileInfo.Length` 成功就填真实字节数，失败（文件还没可见、权限不足、路径是个目录）就**保持上游原值**而不是写 `0`——`0` 会被部分客户端当成空文件。这种情况下 `VerboseLogging` 的日志会显示 `(unknown bytes)`，其余字段（`Path` / `Protocol` / `Container` / `SupportsDirectStream` / `VideoType`）照常发布。

## 安全边界

本插件主动重开了一个上游已关闭的攻击面：`.strm` 首行会被拼进 `ffprobe` / `ffmpeg` 命令行，也能通过 `?static=true` 直接下发，因此可用于任意文件读、任意文件写与参数注入。

收敛入口只有 `PathPolicy.Classify()` 一个，**顺序本身就是安全设计**：

1. 空值 → 拒绝。
2. **禁字符检查先于一切 URL 判定** → 本地道拒绝双引号、单引号、反引号、`$`、`&`、`|`、`;`、`<`、`>` 共 9 个字符，外加所有控制字符；远程道只用窄集（`"`、反引号、`$` + 控制字符）。必须放在前面，否则 `http://host/a" -o "/tmp/x` 会因「以 http 开头」被当成合法远程 URL 放行。两条道的完整差异见下表。
3. 上游支持的 4 个 scheme（`http` / `https` / `rtsp` / `rtp`）→ 交回**未打补丁的原实现**，媒体源的构造方式与原生 Jellyfin 完全相同。**但入口检查不因此放宽**：第 2 道闸对远程道用的是更窄的禁字符集（见下表），被它拒掉的远程 URL 在原生 Jellyfin 里是会被接受的，这是本插件有意加严的部分。
4. 其它任何 `://` → 拒绝。
5. 必须是绝对路径 → 否则拒绝。
6. `Path.GetFullPath` 规范化 → 失败则拒绝；规范化之后**再做一次**禁字符检查。
7. **媒体扩展名白名单** → 非白名单后缀（`.txt`、`.json`、`.pem`、无后缀……）一律拒绝并打 `STRMFIX: rejected non-media extension`。这是默认放行任意本地路径时唯一始终生效的范围约束。
8. 目录边界前缀校验 → **仅在 `AllowedPathPrefixes` 非空时生效**；不在范围内则拒绝。
9. **符号链接解析** → 本地目标若是符号链接，解析到最终目标后再做第 2、6、7、8 道闸的复查；链接本身不构成绕过通道（见下表 `链接` 行）。**硬链接不在此列**——它不是重解析点，无法从路径上识别，见「已知限制」第 7 条。

### `Classify` 分道决策表

`Classify()` 先判断「这一行属于哪条道」，再套用该道的规则。两条道**不是**同一套字符规则，这是改动时最容易踩空的地方：

| | 远程道 | 本地道 | 直接拒绝 |
| --- | --- | --- | --- |
| **进入条件** | 第 2 道闸（远程窄集）通过，且 scheme ∈ `http` `https` `rtsp` `rtp` | 第 2 道闸（本地严集）通过，无 scheme，且为绝对路径 | 其余全部 |
| **字符** | 拒 `"` 反引号 `$` + 所有控制字符；**放行** `'` `&` `\|` `;` `<` `>` | 拒 `"` `'` 反引号 `$` `&` `\|` `;` `<` `>` 共 9 个 + 所有控制字符 | 含上述任一字符的本地路径 |
| **扩展名** | 不检查（远程 URL 的 path 后缀无意义，`?X-Amz-Signature=…` 之类查询串更不可靠） | 必须在白名单内（含 `ExtraAllowedExtensions`） | 非白名单后缀，如 `/etc/shadow`、`/x.txt` |
| **前缀** | 不适用（`AllowedPathPrefixes` 只约束本地目标） | `AllowedPathPrefixes` 为空 → 任意；非空 → 必须落在某个前缀的目录边界内 | 落在所有前缀之外 |
| **链接** | 不适用 | 解析到最终目标后重新走字符 / 扩展名 / 前缀；悬空链接、循环、同一路径中需逐层解析的链接分量 ≥ 8 个 → 拒绝。**单条链的深度不受限**（一次解析到末端，40 跳也放行） | 解析失败或目标不合规 |
| **scheme** | 上述 4 个 | 无 scheme | `file://` `ftp://` `udp://` `rtmp://` `smb://` 等其它任何 `://` |

远程道之所以能用更窄的字符集，是因为这些值最终进的是 ffmpeg 的 URL 参数位而非文件系统路径：`'`、`&`、`|`、`;`、`<`、`>` 在引号内是惰性的，而 `"`、反引号、`$` 与换行在任何 shell / 命令行拼接语境下都仍然危险。**代价**是少数在原生 Jellyfin 下能用的远程 URL（例如路径里带 `$` 的）在这里会被拒；这属于有意的取舍，不是 bug。需要这类 URL 时，请把 `.strm` 指向一个本地代理。

拒绝时统一打 Warning，日志值转义控制字符并截断到 200 字符，防止伪造日志行。

**使用约束：** 媒体库目录只能给可信账号写（能写 `.strm` 的人等价于能让 Jellyfin 读/下发该进程可读的任意文件并触发 `ffprobe`）；默认策略允许任意本地路径，靠**扩展名白名单**把可下发的目标收敛到媒体文件，路径范围请按需用 `AllowedPathPrefixes` 收窄；不要在媒体库目录可被不可信用户写入或多租户的环境使用。白名单只约束**路径范围与文件类型**，不约束**写入者身份**。

## 已知限制

1. **仅支持 Jellyfin 13.x。** 补丁目标是私有实现细节，插件在 `StartAsync` 里先做运行时版本闸门，主版本不等于 13 就直接 DEGRADED，**连 Harmony 都不加载**。`meta.json` 的 `targetAbi` 只是**下限**，Jellyfin 不会因 ABI 不匹配拒绝加载；升级到 14+ 必须重新构建插件。
2. **只支持本地绝对路径，以及上游本来就支持的 `http` / `https` / `rtsp` / `rtp`。** 其它 scheme（`file://`、`ftp://`、`udp://`、`rtmp://`、`smb://` 等）一律拒绝。
3. **`0Harmony.dll` 必须随安装包一起分发。** `meta.json` 的 `assemblies` 只列 `StrmLocalPathFix.dll`：上游 `PluginLoadContext` 是 collectible ALC，Harmony 在其中无法工作（`NotSupportedException: Resolving to a collectible assembly is not supported`）。插件由 `HarmonyBootstrap.EnsureLoaded()` 通过 `AssemblyLoadContext.Default.LoadFromAssemblyPath` 从插件目录自行加载它 —— 所以它不在 `assemblies` 里，但**必须与主 DLL 同目录**。缺了它插件只会 DEGRADED，不会让服务器起不来。
4. **上游改方法签名会 DEGRADED，而非静默失效。** 任一补丁装不上就 `UnpatchAll` 全撤，服务器回到完全原生状态并只打一行 `STRMFIX DEGRADED:`，绝不留下「Prefix 装了、Postfix 没装」的半补丁状态。
5. `.strm` 只读第一条有效行（跳过空行与 `#` 注释）；只处理 `Video` 不处理 `Audio`；`Bitrate` 不重算、`SupportsDirectStream` 置 `true`、`MediaStreams` 可能为空（受上游 `EnableRemoteContentProbe` 闸门约束），均不影响 DirectPlay。
6. **仓库的 git 历史保留早期开发阶段的示例路径。** 当前工作树已全部脱敏为文档化的示例路径（`/mnt/media`、`/media/library`、`EXAMPLE-001`、`192.0.2.10` 等），但历史提交中仍可看到提交者本机的目录结构。历史未被改写是有意选择；代码本身不包含任何凭据，仓库里出现的路径都是开发期的本地路径。若你需要引用本仓库，请以当前工作树为准。
7. **硬链接不做解析，其安全性依赖文件系统权限。** 第 9 道闸解析的是**符号链接**：实现上逐段读 `FileInfo.LinkTarget`，而硬链接不是重解析点，`LinkTarget` 对它返回 `null`——因此一个名为 `movie.mp4` 的硬链接指向哪份 inode，从路径上根本看不出来，`Classify` 会判成 `LocalFile` 并照常放行。实测（Windows，`CreateHardLinkW`）确认：对 `media\movie.mp4` 与 `secret.txt` 建硬链后 `LinkTarget` 为 `null`、`Classify` 返回 `LocalFile`、且能读到 `secret.txt` 的内容。

   这不构成插件侧的绕过通道，因为**造硬链接本身就需要目标文件的读权限 + 媒体目录的写权限**，而这套权限组合已经等价于「能读那个文件」。真正兜底的是文件系统与内核策略，不是本插件：

   - Linux 上 `fs.protected_hardlinks=1`（Debian/Ubuntu 默认）禁止对**不属于自己**且不可写的文件建硬链，直接掐掉了「低权限用户硬链到别人的 secret」这条路；
   - 硬链接不能跨文件系统，媒体库与敏感目录若不在同一个 mount 上（例如媒体在 `/mnt/media`、系统盘在 `/`），链接根本建不出来；
   - 文件权限位跟着 inode 走：硬链不会让 `0600` 的文件变得可读。

   换句话说，能造出这种硬链的账号，本来就能直接读那个文件——**该防的是「媒体库目录不要给不可信账号写权限」**（见上文 **使用约束**），而不是指望路径策略识别硬链接。用 `AllowedPathPrefixes` 收窄范围对硬链同样无效：硬链的路径就在范围内，只是内容来自别处。

8. **默认不校验目标是否存在，`Size` 是尽力而为的值。** 见上文 [`RequireExistingTarget`](#关于-requireexistingtargetv1500-起默认关闭)。目标缺失时条目仍会发布真实路径，UI 里显示的也是真实路径（不是 `.strm`），失败发生在播放而不是探测阶段；`FileInfo.Length` 拿不到时 `Size` 保持上游原值（通常是 `null`，即「未知」），不会写 `0`。要恢复「不存在就不发布」请把 `RequireExistingTarget` 设为 `true`。

## 关于 v1.2.0.0 及更早版本

`v1.2.0.0` 及其之前的版本是开发阶段的产物，与你当前看到的这份源码有两点差异，请在使用或引用旧版本前知悉：

1. **旧版本的默认配置与路径策略不同。** 1.2.0.0 把路径范围写死为作者自己的一个局域网共享目录（以 `AllowedPathPrefixes` 的默认值形式出现），目标不在该目录下就会被静默丢弃；1.3.0.0 改为「默认允许任意本地绝对路径 + 媒体扩展名白名单」，`AllowedPathPrefixes` 变成可选的收窄手段。因此旧版本在别人的环境里通常表现为「装了但没效果」。
2. **旧版本的源码与文档中包含示例占位符式的本机路径。** 这些字符串是开发期作者本机的目录结构与局域网地址，不含任何凭据、令牌或密钥，也不是可以指向任何真实服务的有效地址。它们停留在历史提交里（本项目有意不改写历史）；当前工作树与 1.3.0.0 的发布包已经全部替换为文档化的示例值（如 `/mnt/media`、`/media/library`、`EXAMPLE-001`、`192.0.2.10`）。

因此：**请使用 1.3.0.0 或更新版本**，插件存储库 URL 与手动安装方式见上文。如果你要引用本仓库的源码，请以当前工作树的 `main` 为准，不要以旧标签的内容为准。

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
# {"Enabled":true,"VerboseLogging":false,"AllowedPathPrefixes":[],"ExtraAllowedExtensions":[],
#  "IsHealthy":true,"HealthStatus":"active: both patches installed"}
```

`IsHealthy` 为 `true` 即全部补丁都装上了。

**3. 播放信息接口**（唯一权威判据）：

```bash
curl -s -H 'Authorization: MediaBrowser Token="<token>"' \
  'http://<jellyfin-host>:8096/Items/<item-id>/PlaybackInfo' | python3 -m json.tool
```

`MediaSources[0]` 里应看到 `"Protocol": "File"`、`"Path"` 是真实的 mp4 绝对路径（而不是 `.strm` 路径）、`"Container": "mp4"`。

## License

[MIT](LICENSE) © 2026 JocyHu

运行时依赖 [Lib.Harmony](https://github.com/pardeike/Harmony) 2.4.3（MIT，© Andreas Pardeike），详见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
