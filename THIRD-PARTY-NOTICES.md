# Third-Party Notices

本项目的**源代码**不包含任何第三方代码。构建产物（安装包）中包含以下第三方组件，
其许可与版权声明如下。

---

## Lib.Harmony (0Harmony.dll)

| 项 | 值 |
| --- | --- |
| 组件 | Lib.Harmony |
| 版本 | 2.4.3 |
| 用途 | 运行时方法补丁（`FFProbeVideoInfo.GetMediaInfo` Prefix、`ProbeProvider.FetchShortcutInfo` Prefix、`BaseItem.GetVersionInfo` Postfix） |
| 分发形式 | 以 `0Harmony.dll` 随安装包一起分发，与 `StrmLocalPathFix.dll` 同目录 |
| 许可证 | MIT |
| 版权 | Copyright (c) 2017 Andreas Pardeike |
| 项目主页 | <https://github.com/pardeike/Harmony> |
| 许可全文 | <https://github.com/pardeike/Harmony/blob/master/LICENSE> |

> 说明：`0Harmony.dll` **不**列在 `meta.json` 的 `assemblies` 中 —— 这是刻意的。
> 插件自己通过 `AssemblyLoadContext.Default` 加载它（见 `src4/HarmonyBootstrap.cs`），
> 但它仍然随发布包分发，不能省略。

### MIT License（Lib.Harmony 适用文本）

```
MIT License

Copyright (c) 2017 Andreas Pardeike

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

---

## Jellyfin 服务端程序集

本项目在**编译期**引用 Jellyfin 的服务端程序集
（`MediaBrowser.Controller`、`MediaBrowser.Providers`、`MediaBrowser.Model`、
`Emby.Server.Implementations`、`MediaBrowser.Common`），
它们以 `<Private>false</Private>` 引用，**不会**被打包进发布产物，
运行时由宿主 Jellyfin 提供。

Jellyfin 以 GPL-2.0 分发，版权归 Jellyfin 项目及其贡献者所有：
<https://github.com/jellyfin/jellyfin/blob/master/LICENSE>

本项目不包含、不修改也不重新分发任何 Jellyfin 官方程序集。
