# 部署 StrmLocalPathFix

读完这一页你会得到一个装好的插件：Jellyfin 重启后，指向**本地绝对路径**的 `.strm` 重新变回可 DirectPlay 的媒体源。

装完必须看到这一行才算成功：

```
STRMFIX ACTIVE: active: both patches installed
```

看到 `STRMFIX DEGRADED:` 就是没装上，去 [troubleshooting.md](troubleshooting.md)。装上了想知道怎么逐项验证，看 [verification.md](verification.md)。

---

## 1. 前置条件

| 条件 | 怎么查 | 期望值 |
| --- | --- | --- |
| Jellyfin **13.x** | `curl -s http://127.0.0.1:8096/System/Info/Public \| jq -r .Version` | `13.0.0` 或其它 `13.x` |
| 自带 .NET 10 运行时 | `jq -r '.runtimeOptions.frameworks[].version' /usr/lib/jellyfin/jellyfin.runtimeconfig.json` | `10.0.x` |
| 能停/启动 Jellyfin | `systemctl is-active jellyfin` | `active` |
| 能写插件目录 | `ls -ld /var/lib/jellyfin/plugins` | 属主是运行 Jellyfin 的用户 |
| 仅编译时需要：.NET SDK | `dotnet --version` | `10.0.x` |

三条容易踩的前提：

1. **只支持 13.x。** 插件在 `StartAsync` 里有运行时版本闸门（主版本必须等于 13），取不到版本或主版本不是 13 就一个补丁都不打，直接 `DEGRADED`。`meta.json` 里的 `targetAbi: 13.0.0` 只是**下限**声明——Jellyfin 不会因为 ABI 不匹配而拒绝加载插件，真正的拦截在代码里。
2. **不需要单独安装 .NET 运行时。** 插件目标是 `net10.0`，Jellyfin 13 自带同线运行时（`Microsoft.NETCore.App` / `Microsoft.AspNetCore.App` 10.0.x）。共享框架类型（`ILogger`、`IHostedService`）由服务器的共享框架提供，插件包里不带。
3. **`.NET SDK` 只用于编译，生产机上不需要。** 想在生产机上直接编译，见 §3.3 的 Docker 方式。

---

## 2. 安装方式

### 2.1 插件存储库（推荐）

控制台 → **插件** → **存储库** → 新增，URL 填：

```
https://raw.githubusercontent.com/JocyHu/jellyfin-plugin-strmfix/main/manifest.json
```

然后在 **目录** 里找到 `StrmLocalPathFix` 点安装，**重启 Jellyfin**。

这种方式 Jellyfin 自己解包、自己设属主，不会出现下面 §4 的权限问题。

### 2.2 手动安装（发布包 zip）

发布包 `StrmLocalPathFix_<版本>.zip` 里只有 3 个文件：

```
StrmLocalPathFix.dll
0Harmony.dll
meta.json
```

解压后**只把这 3 个**放进插件目录，然后跳到 §4 设属主、§5 重启。

> 发布包里**不含** `.pdb`。`build.ps1` 默认以 `DebugType=none` 构建，既避免把构建机路径写进 CodeView 目录，也避免调试符号被误拷进插件目录。本地需要调试时才用 `.\build.ps1 -EmitDebugSymbols`，那个 `.pdb` 只留本机，**永远不要部署**。

> 不要顺手把 `StrmLocalPathFix.deps.json`、`.pdb`、`.xml` 也拷进去。`deps.json` 会让插件主机把 `0Harmony.dll` 解析进插件的 **collectible** 加载上下文，Harmony 在其中无法工作，补丁**静默失效**——插件显示 `Active`、日志没有明显报错，但 `.strm` 依旧解析不出来。详见 [troubleshooting.md §6](troubleshooting.md#6-0harmony-未加载collectible-加载上下文)。

---

## 3. 从源码编译

### 3.1 一次性准备：Jellyfin 参考程序集 `jfbin/`

`jfbin/` 被 `.gitignore` 忽略，新克隆的仓库里是空的。从**跑着 Jellyfin 13 的那台机器**上拷 5 个 DLL 过来：

```bash
scp <user>@<jellyfin-host>:/usr/lib/jellyfin/bin/MediaBrowser.Controller.dll \
                            /usr/lib/jellyfin/bin/MediaBrowser.Providers.dll \
                            /usr/lib/jellyfin/bin/MediaBrowser.Model.dll \
                            /usr/lib/jellyfin/bin/Emby.Server.Implementations.dll \
                            /usr/lib/jellyfin/bin/MediaBrowser.Common.dll \
                            ./jfbin/
```

只要这 5 个。不要 `.pdb` / `.xml` / `.deps.json`，也永远不要提交它们——仓库不分发 Jellyfin 官方二进制。

这 5 个引用都是 `<Private>false</Private>`：编译期引用、运行期由服务器的插件加载上下文提供。**一旦被打包进插件目录，就会和服务器里的类型身份冲突**，插件必然加载失败。

### 3.2 Windows

```powershell
.\build.ps1                                      # Release -> .\out
.\build.ps1 -Configuration Debug -Out out-dbg    # 换配置 / 换输出目录
```

`build.ps1` 会先检查 `jfbin\` 里 5 个 DLL 是否齐全（缺一个就立刻退出），然后逐个打印产物的大小与 MD5，最后断言 `StrmLocalPathFix.dll` 与 `0Harmony.dll` 都产出了。

`dotnet` 不在 `PATH` 里也能用——脚本会回退到 `$env:ProgramFiles\dotnet\dotnet.exe`。手动执行等价命令：

```powershell
& "$env:ProgramFiles\dotnet\dotnet.exe" build .\src4\StrmLocalPathFix.csproj `
    --configuration Release -o out -p:CopyLocalLockFileAssemblies=true
```

### 3.3 Linux（或任何装了 Docker 的机器）

仓库自带 `build.sh`，它在 `mcr.microsoft.com/dotnet/sdk:10.0` 容器里跑 `dotnet publish`，并把 `/usr/lib/jellyfin/bin` **只读**挂进去当参考程序集：

```bash
bash build.sh --src ./src4 --out ./out
```

不想用脚本，等价命令是：

```bash
docker run --rm \
  -v "$PWD/src4":/src \
  -v "/usr/lib/jellyfin/bin":/jfbin:ro \
  -v "$PWD/out":/out \
  -w /src \
  mcr.microsoft.com/dotnet/sdk:10.0 \
  dotnet publish -c Release -o /out
```

产物是 5 个文件：

| 文件 | 部署时要吗 | 说明 |
| --- | --- | --- |
| `StrmLocalPathFix.dll` | ✅ | 插件本体 |
| `0Harmony.dll` | ✅ | 运行时依赖，**必须与主 DLL 同目录** |
| `meta.json` | ✅ | 不参与编译，来自 `src4/meta.json` |
| `StrmLocalPathFix.deps.json` | ❌ | 拷进去会让 `0Harmony` 进 collectible 上下文 |
| `StrmLocalPathFix.pdb` / `.xml` | ❌ | 调试符号 / XML 文档，生产机不需要 |

挑出要部署的 3 个：

```bash
mkdir -p ./deploy3
cp ./out/StrmLocalPathFix.dll ./out/0Harmony.dll ./src4/meta.json ./deploy3/
ls -l ./deploy3/          # 恰好 3 个文件
```

---

## 4. 放进插件目录（属主是这一步的全部重点）

插件目录（下文记作 `<插件目录>`，Debian/Ubuntu 包安装默认是 `/var/lib/jellyfin/plugins`，容器部署通常是 `/config/plugins`）：

```
<插件目录>/StrmLocalPathFix/
├── StrmLocalPathFix.dll
├── 0Harmony.dll
└── meta.json
```

### 4.1 为什么不能 `cp` 完再 `chown root:root`

**目录与文件的属主必须是运行 Jellyfin 的那个用户**（通常是 `jellyfin:jellyfin`）。

原因：Jellyfin 启动时会通过 `PluginManager.SaveManifest()` **回写插件的 `meta.json`**。属主是 `root:root` 且目录 755 时，`jellyfin` 用户没有写权限，插件实例化抛异常，整个服务器启动中止：

```
[ERR] Error creating "StrmLocalPathFix.Plugin"
System.UnauthorizedAccessException: Access to the path '<插件目录>/StrmLocalPathFix/meta.json' is denied.
 ---> System.IO.IOException: Permission denied
[FTL] Error while starting server
```

注意这不是「插件不可用」而是**整个站点起不来**（HTTP 一路 503，直到你把属主改对）。所以别用「先 `cp` 成 root、再补 `chown`」这种两步操作，中间态一旦被重启撞上就是事故。

### 4.2 正确做法：`install` 一步到位

`install -o -g -m` 在拷贝的同时设定属主与权限，不存在中间态：

```bash
sudo mkdir -p /var/lib/jellyfin/plugins/StrmLocalPathFix
sudo chmod 755 /var/lib/jellyfin/plugins/StrmLocalPathFix

sudo install -o jellyfin -g jellyfin -m 644 ./deploy3/StrmLocalPathFix.dll /var/lib/jellyfin/plugins/StrmLocalPathFix/
sudo install -o jellyfin -g jellyfin -m 644 ./deploy3/0Harmony.dll         /var/lib/jellyfin/plugins/StrmLocalPathFix/
sudo install -o jellyfin -g jellyfin -m 644 ./deploy3/meta.json            /var/lib/jellyfin/plugins/StrmLocalPathFix/

# 幂等清场：万一混进了不该有的文件，rm -f 对不存在的文件不报错
sudo rm -f /var/lib/jellyfin/plugins/StrmLocalPathFix/{StrmLocalPathFix.deps.json,*.pdb,*.xml}
```

### 4.3 没有 sudo 时：容器通道

如果当前账号没有 `sudo` 但有 `docker` 执行权限，可以进宿主的 mount namespace 执行同样的命令：

```bash
docker run --rm --privileged --network=host --pid=host -v /:/host:rslave alpine:latest \
  nsenter -t 1 -m -- bash -c '
    mkdir -p /var/lib/jellyfin/plugins/StrmLocalPathFix &&
    chmod 755 /var/lib/jellyfin/plugins/StrmLocalPathFix &&
    install -o jellyfin -g jellyfin -m 644 /tmp/deploy3/StrmLocalPathFix.dll /var/lib/jellyfin/plugins/StrmLocalPathFix/ &&
    install -o jellyfin -g jellyfin -m 644 /tmp/deploy3/0Harmony.dll         /var/lib/jellyfin/plugins/StrmLocalPathFix/ &&
    install -o jellyfin -g jellyfin -m 644 /tmp/deploy3/meta.json            /var/lib/jellyfin/plugins/StrmLocalPathFix/ &&
    rm -f /var/lib/jellyfin/plugins/StrmLocalPathFix/{StrmLocalPathFix.deps.json,*.pdb,*.xml}'
```

两个必须知道的细节：

1. **`nsenter -t 1 -m` 之后看到的就是宿主根目录，路径不要再加 `/host` 前缀。** `-v /:/host` 只影响容器自身的视角；一旦进了 init 进程的 mount namespace，`/var/lib/...` 就是宿主的 `/var/lib/...`。加了 `/host` 会 `No such file or directory`。
2. `alpine:latest` 自带 `install`、`chmod`、`rm`、`stat`，不需要额外装包。
3. 这里的源路径（`/tmp/deploy3/...`）是**宿主路径**，所以编译产物要先放到宿主上能被容器 `-v /:/host` 看到的位置。如果嫌麻烦，把产物直接塞进容器的 stdin 或用 `docker cp` 中转都可以。

### 4.4 Jellyfin 本身跑在容器里

那就完全不需要 `nsenter`，直接进 Jellyfin 容器即可（容器内通常是 root，插件目录是挂载出来的 volume）：

```bash
docker cp ./deploy3/StrmLocalPathFix.dll <容器名>:/config/plugins/StrmLocalPathFix/
docker cp ./deploy3/0Harmony.dll         <容器名>:/config/plugins/StrmLocalPathFix/
docker cp ./deploy3/meta.json            <容器名>:/config/plugins/StrmLocalPathFix/
docker exec -u root <容器名> chown -R jellyfin:jellyfin /config/plugins/StrmLocalPathFix
docker exec -u root <容器名> chmod 755 /config/plugins/StrmLocalPathFix
docker exec -u root <容器名> chmod 644 /config/plugins/StrmLocalPathFix/*
docker restart <容器名>
```

### 4.5 属主自检

```bash
stat -c '%U:%G %a %n' /var/lib/jellyfin/plugins/StrmLocalPathFix
stat -c '%U:%G %a %n' /var/lib/jellyfin/plugins/StrmLocalPathFix/*
```

期望：目录 `jellyfin:jellyfin 755`，三个文件 `jellyfin:jellyfin 644`。

> `meta.json` 的**大小和 mtime 会在 Jellyfin 启动后被改写**（Jellyfin 往里补 `status` / `autoUpdate` / `timestamp`）。这不是问题，反而是属主正确的证据——属主不对时这次改写会抛 `UnauthorizedAccessException` 让服务器起不来。

---

## 5. 重启并确认加载

```bash
sudo systemctl restart jellyfin

# 等到 /System/Info/Public 返回 200（通常 15–30 秒）
for i in $(seq 1 60); do
  code=$(curl -s -o /dev/null -w '%{http_code}' --max-time 2 http://127.0.0.1:8096/System/Info/Public || true)
  [ "$code" = "200" ] && { echo "up after ${i}s"; break; }
  sleep 1
done
```

看日志（**注意日志文件按日期命名，没有 `jellyfin.log` 软链**）：

```bash
LOG=$(ls -t /var/log/jellyfin/jellyfin*.log | head -1)
grep -F 'STRMFIX' "$LOG"
```

期望 6 行：

```
[INF] STRMFIX server version: 13.0.0.0 (jellyfin)
[INF] STRMFIX bootstrap: 0Harmony loaded in a non-collectible context
[INF] STRMFIX patched: FFProbeVideoInfo.GetMediaInfo
[INF] STRMFIX patched: ProbeProvider.FetchShortcutInfo
[INF] STRMFIX patched: BaseItem.GetVersionInfo
[INF] STRMFIX ACTIVE: active: both patches installed
```

用 systemd 的话 `journalctl` 等价：

```bash
sudo journalctl -u jellyfin --since '5 min ago' --no-pager | grep -F 'STRMFIX'
```

计数器口径：

```bash
grep -cF 'STRMFIX ACTIVE'   "$LOG"    # 本次启动应为 1（历史累计会随重启累加）
grep -cF 'STRMFIX DEGRADED' "$LOG"    # 应为 0
```

> 这两个计数是**历史累计**的，不区分哪次启动。判断当前状态请用最新一段启动日志，或直接看 §6 的 `IsHealthy`。

---

## 6. 装完先做这三件事

1. **插件在位**：`GET /Plugins` 里有 `StrmLocalPathFix`，版本与你装的一致，`Status` 为 `Active`。
2. **补丁健康**：`GET /Plugins/<guid>/Configuration` 里 `"IsHealthy": true`。
3. **单条播放**：挑一条本地路径的 `.strm`，`GET /Items/<item-id>/PlaybackInfo` 里 `"Protocol": "File"`。

三条命令的完整写法、断言字段、Range 检查都在 [verification.md](verification.md)。

---

## 7. 升级 / 重装

流程和首次部署完全一样，额外注意两点：

1. **先备份**：

   ```bash
   sudo cp -a /var/lib/jellyfin/plugins/StrmLocalPathFix /var/backups/strmfix-$(date +%Y%m%d-%H%M%S)
   ```

2. **同名文件用 `install` 覆盖即可，但目录里不该留旧文件。** 版本号显示成旧的，基本都是旧目录/旧 DLL 没清干净，见 [troubleshooting.md §7](troubleshooting.md#7-插件显示旧版本号)。

配置文件在 `<插件目录>/configurations/StrmLocalPathFix.xml`，**在插件目录之外**，覆盖安装不会动它，升级后配置自动沿用。

回滚与卸载见 [rollback.md](rollback.md)。
