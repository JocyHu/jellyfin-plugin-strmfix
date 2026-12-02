# 回滚与卸载

三种"退回去"的粒度，按需要选：

| 目标 | 做什么 | 章节 |
| --- | --- | --- |
| 还是这台服务器，但插件失效 | 只把补丁撤掉 | [§1 回滚到完全原生](#1-回滚到完全原生卸载插件) |
| 装新版本出问题，退回上一版 | 换回旧版本的文件 | [§2 降级到旧版本](#2-降级到旧版本) |
| 不打算再用了 | 删插件 + 删配置 | [§3 完全卸载](#3-完全卸载清理配置) |

三种都不碰 `.strm` 文件，也不碰 Jellyfin 官方 DLL。

先记住一件事：**补丁在进程内是永久的**。插件的 `StopAsync` 什么都不做（补丁活在进程生命周期里），所以**任何回滚都必须重启 Jellyfin**——只删文件不重启，当前进程仍然打着补丁。

---

## 1. 回滚到完全原生（卸载插件）

服务器的行为会和"从没装过这个插件"完全一致：`.strm` 指向本地路径时不再被解析，`PlaybackInfo` 回到 `Protocol=strm`。

### 1.1 备份（可选，但建议）

```bash
PLUGIN_DIR=/var/lib/jellyfin/plugins/StrmLocalPathFix
sudo cp -a "$PLUGIN_DIR" "/var/backups/strmfix-$(date +%Y%m%d-%H%M%S)"
```

想留证据的话，顺手记下当前状态：

```bash
sudo stat -c '%U:%G %a %n' "$PLUGIN_DIR" "$PLUGIN_DIR"/*
sudo md5sum "$PLUGIN_DIR"/*
```

### 1.2 一条命令

```bash
sudo rm -rf /var/lib/jellyfin/plugins/StrmLocalPathFix && sudo systemctl restart jellyfin
```

配置文件在**插件目录之外**，所以这一步**不会**删掉它（`<插件目录>/configurations/StrmLocalPathFix.xml`）。这是刻意的默认：重装后配置自动沿用。要连配置一起清掉，见 [§3](#3-完全卸载清理配置)。

### 1.3 没有 sudo 时：容器通道

```bash
docker run --rm --privileged --network=host --pid=host -v /:/host:rslave alpine:latest \
  nsenter -t 1 -m -- bash -c 'rm -rf /var/lib/jellyfin/plugins/StrmLocalPathFix && systemctl restart jellyfin'
```

两个必须知道的细节：

1. **`nsenter -t 1 -m` 之后看到的就是宿主根目录，路径不要加 `/host` 前缀**（`-v /:/host` 只影响容器自身视角）。加了会 `No such file or directory`。
2. `alpine:latest` 自带 `rm` / `install` / `stat` / `chmod`，不用额外装包。

### 1.4 Jellyfin 本身跑在容器里

```bash
docker exec -u root <容器名> rm -rf /config/plugins/StrmLocalPathFix
docker restart <容器名>
```

或者干脆把插件目录作为 volume 挂出来，在宿主上删——两种都行，关键是**删完要重启容器**。

### 1.5 确认回滚成功

```bash
# 1) 服务起来了
systemctl is-active jellyfin                    # → active

# 2) 等接口恢复（通常 15–30 秒）
for i in $(seq 1 60); do
  code=$(curl -s -o /dev/null -w '%{http_code}' --max-time 2 http://127.0.0.1:8096/System/Info/Public || true)
  [ "$code" = "200" ] && { echo "up after ${i}s"; break; }
  sleep 1
done

# 3) 插件目录没了
test -d /var/lib/jellyfin/plugins/StrmLocalPathFix && echo still-there || echo gone
# → gone

# 4) 插件不在列表里
curl -s -H "$AUTH" "$BASE/Plugins" | jq -r '.[] | select(.Name=="StrmLocalPathFix") | .Name'
# → （空输出）

# 5) 行为回到原生：本地路径条目变回 Protocol=strm
curl -s -H "$AUTH" "$BASE/Items/<完整GUID>/PlaybackInfo" \
  | jq -c '.MediaSources[0] | {Protocol, Container}'
# → {"Protocol":"strm","Container":"strm"}     ← 这就是"已回滚"的证据，属预期行为
```

第 5 条容易误解：**`Protocol=strm` 在回滚后是正确结果**，不是故障。装插件之前服务器就是这个行为。

### 1.6 用脚本做

仓库的 `tools/` 里没有回滚脚本（回滚是运维动作，不该随插件分发）。如果你想要一键版，下面这个够用，它先打印再执行：

```bash
#!/usr/bin/env bash
# rollback.sh —— 回滚 StrmLocalPathFix 到完全原生
set -uo pipefail
PLUGIN_DIR=/var/lib/jellyfin/plugins/StrmLocalPathFix
BASE_URL=http://127.0.0.1:8096
DRY_RUN=0
[ "${1:-}" = "--dry-run" ] && DRY_RUN=1

INNER="rm -rf ${PLUGIN_DIR} && systemctl restart jellyfin"
printf 'sudo bash -c %q\n' "$INNER"

[ "$DRY_RUN" -eq 1 ] && { echo '(dry-run，未执行)'; exit 0; }

sudo bash -c "$INNER" || exit 1

for i in $(seq 1 60); do
  [ "$(curl -s -o /dev/null -w '%{http_code}' --max-time 2 "$BASE_URL/System/Info/Public" || true)" = "200" ] \
    && { echo "Jellyfin 已恢复（${i}s）"; break; }
  sleep 1
done
[ -d "$PLUGIN_DIR" ] && echo 'WARN 插件目录仍存在' || echo 'OK 插件目录已移除'
```

`--dry-run` 和实际执行打印的是同一条命令，避免"预演一套、执行另一套"。

---

## 2. 降级到旧版本

场景：新版本在这台机器上有问题，但旧版本可用。

### 2.1 前置

你需要**旧版本的那 3 个文件**：`StrmLocalPathFix.dll`、`0Harmony.dll`、`meta.json`。来源二选一：

- GitHub Releases 里旧 tag 的 `StrmLocalPathFix_<版本>.zip`；
- 自己之前的构建产物目录。

三者必须**同属一次构建**。混搭（新 DLL + 旧 `meta.json`）会让面板版本号与运行期版本不一致，见 [troubleshooting.md §7](troubleshooting.md#7-插件显示旧版本号)。

### 2.2 步骤

```bash
PLUGIN_DIR=/var/lib/jellyfin/plugins/StrmLocalPathFix
OLD=/path/to/old-build          # 含 3 个文件的目录

# 1) 备份当前
sudo cp -a "$PLUGIN_DIR" "/var/backups/strmfix-before-downgrade-$(date +%Y%m%d-%H%M%S)"

# 2) 覆盖（install 一步搞定属主与权限，没有中间态）
sudo install -o jellyfin -g jellyfin -m 644 "$OLD/StrmLocalPathFix.dll" "$PLUGIN_DIR/"
sudo install -o jellyfin -g jellyfin -m 644 "$OLD/0Harmony.dll"         "$PLUGIN_DIR/"
sudo install -o jellyfin -g jellyfin -m 644 "$OLD/meta.json"            "$PLUGIN_DIR/"

# 3) 清掉不该在目录里的文件（幂等，rm -f 对不存在的文件不报错）
sudo rm -f "$PLUGIN_DIR"/{StrmLocalPathFix.deps.json,*.pdb,*.xml}

# 4) 重启
sudo systemctl restart jellyfin
```

**为什么不用"先 `cp` 再 `chown`"**：中间态一旦被重启撞上，就是 `meta.json` 写不进去导致的启动失败（`UnauthorizedAccessException` → `[FTL]` → 站点 503）。`install -o -g -m` 在拷贝的同时设好属主，没有这个窗口。详见 [troubleshooting.md §5](troubleshooting.md#5-metajson-权限导致启动-ftl)。

### 2.3 确认降级成功

```bash
LOG=$(ls -t /var/log/jellyfin/jellyfin*.log | head -1)

# 1) 运行期真实加载的版本（权威）
grep -F 'Loaded plugin: StrmLocalPathFix' "$LOG" | tail -1

# 2) 补丁状态
grep -F 'STRMFIX' "$LOG" | tail -5

# 3) 接口版本
curl -s -H "$AUTH" "$BASE/Plugins" \
  | jq -r '.[] | select(.Id=="9b0f4a521c6d4f7e9a3b2d8c5e71b4a6") | "\(.Version) \(.Status)"'
```

`Loaded plugin:` 那一行才是真实版本。**别用 `ls -l` 的 mtime 判断**——`meta.json` 每次启动都会被 Jellyfin 重写，mtime 永远是新的。

### 2.4 降级不等于"配置也回退"

配置文件 `<插件目录>/configurations/StrmLocalPathFix.xml` **不随降级变化**。如果旧版本读不懂新版本写进去的元素，行为可能不符合预期：

```bash
cat /var/lib/jellyfin/plugins/configurations/StrmLocalPathFix.xml
```

最省事的做法是把它挪走、重启、让插件按默认值重建：

```bash
sudo mv /var/lib/jellyfin/plugins/configurations/StrmLocalPathFix.xml \
        /var/backups/strmfix-config-$(date +%Y%m%d-%H%M%S).xml
sudo systemctl restart jellyfin
```

**1.5.0.0 → 1.4.0.0 这一档特别说明。** 1.5.0.0 会往配置里写一个 `<RequireExistingTarget>` 元素，1.4.0.0 不认识它——XML 反序列化会直接忽略未知元素，**不会报错**，行为回到 1.4.0.0 的「目标不存在就不发布」。所以从 1.5 降回 1.4 不需要清理配置；反过来，从 1.4 升到 1.5 时该元素缺省即 `false`（不校验存在性），同样不需要手工补。

---

## 3. 完全卸载（清理配置）

### 3.1 顺序很重要

1. 删插件目录
2. 删配置文件
3. 重启
4. 清理备份（可选）

先删目录再重启，是为了不在"插件已删、配置还在"的中间态上多做一次启动——虽然那份 XML 孤零零地留着不会造成任何故障（没有插件去读它），但少一次启动就少一次不确定性。

### 3.2 命令

```bash
PLUGIN_DIR=/var/lib/jellyfin/plugins/StrmLocalPathFix
CONFIG_XML=/var/lib/jellyfin/plugins/configurations/StrmLocalPathFix.xml

sudo rm -rf "$PLUGIN_DIR"
sudo rm -f  "$CONFIG_XML"
sudo systemctl restart jellyfin
```

容器通道版：

```bash
docker run --rm --privileged --network=host --pid=host -v /:/host:rslave alpine:latest \
  nsenter -t 1 -m -- bash -c 'rm -rf /var/lib/jellyfin/plugins/StrmLocalPathFix && rm -f /var/lib/jellyfin/plugins/configurations/StrmLocalPathFix.xml && systemctl restart jellyfin'
```

Jellyfin 在容器里：

```bash
docker exec -u root <容器名> rm -rf /config/plugins/StrmLocalPathFix
docker exec -u root <容器名> rm -f  /config/plugins/configurations/StrmLocalPathFix.xml
docker restart <容器名>
```

### 3.3 配置文件到底在哪

这里有个几乎所有人第一次都会搞错的地方：**配置不在插件目录里**。

```
<插件目录>/StrmLocalPathFix/                        ← 删这个不会删配置
<插件目录>/configurations/StrmLocalPathFix.xml      ← 配置在这里
```

所以"删了插件目录，重装后配置还在"是正常行为，不是没删干净。想确认：

```bash
ls -la /var/lib/jellyfin/plugins/configurations/ | grep -i strmfix
```

### 3.4 卸载后自检

```bash
systemctl is-active jellyfin                                              # → active
test -d /var/lib/jellyfin/plugins/StrmLocalPathFix && echo still-there || echo gone
test -f /var/lib/jellyfin/plugins/configurations/StrmLocalPathFix.xml && echo config-kept || echo config-gone

LOG=$(ls -t /var/log/jellyfin/jellyfin*.log | head -1)
grep -F 'STRMFIX' "$LOG" | tail -3
```

关于最后一条：**历史日志不会消失**。`grep -cF 'STRMFIX'` 数的是整个文件的历史累计，卸载之后它只会停止增长，不会归零。判断"卸载后没有新行为"，看**最新一次启动之后**有没有新的 `STRMFIX` 行：

```bash
# 从最近的启动分界往后看（分界线通常是 'Loaded plugin:' 段或 'Starting Jellyfin Server'）
sed -n '/Starting Jellyfin Server/,$p' "$LOG" | grep -cF 'STRMFIX'   # → 0
```

### 3.5 插件存储库条目

如果你是通过「插件存储库」装的，卸载插件**不会**移除存储库 URL。不打算再用的话，顺手在 **控制台 → 插件 → 存储库** 里把这条删掉，否则仪表盘会一直提示有新版本可装。

---

## 4. 回滚检查清单

回滚不是"删完就完"，这五项都过才算干净：

| # | 检查 | 命令 | 期望 |
| --- | --- | --- | --- |
| 1 | 服务活着 | `systemctl is-active jellyfin` | `active` |
| 2 | 接口可用 | `curl -s -o /dev/null -w '%{http_code}' $BASE/System/Info/Public` | `200` |
| 3 | 插件目录 | `test -d $PLUGIN_DIR && echo yes \|\| echo gone` | `gone`（完全卸载） |
| 4 | 插件列表 | `curl -s -H "$AUTH" $BASE/Plugins \| jq -r '.[].Name'` | 不含 `StrmLocalPathFix` |
| 5 | 行为回到原生 | `PlaybackInfo` 的 `.MediaSources[0].Protocol` | `strm`（**预期**） |

降级场景下第 3、5 项期望相反：目录应存在，`Protocol` 应为 `File`。

---

## 5. 出事了：站点起不来怎么救

回滚本身几乎不会让站点起不来，唯一的高风险动作是**降级时把属主搞错**（`meta.json` 写不进去 → `[FTL] Error while starting server` → 503）。

救援顺序：

```bash
# 1) 先看是不是权限
sudo journalctl -u jellyfin -n 100 --no-pager | grep -E 'UnauthorizedAccessException|FTL'

# 2) 是的话，修正属主（用户按实际运行账号）
sudo chown -R jellyfin:jellyfin /var/lib/jellyfin/plugins/StrmLocalPathFix
sudo chmod 755 /var/lib/jellyfin/plugins/StrmLocalPathFix
sudo chmod 644 /var/lib/jellyfin/plugins/StrmLocalPathFix/*
sudo systemctl restart jellyfin

# 3) 还起不来，整体撤掉插件（这一步只删插件，不动 Jellyfin 本身）
sudo rm -rf /var/lib/jellyfin/plugins/StrmLocalPathFix
sudo systemctl restart jellyfin
```

第 3 步是安全兜底：插件缺失时 Jellyfin 只是少一个插件，绝不会因此启动失败。所以"起不来"和"插件有问题"之间，删插件永远是先手。

还不起来就说明问题不在插件（插件无法阻止服务器启动），去查 Jellyfin 自己的启动日志。
