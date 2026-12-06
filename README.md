# SubMichi — Jellyfin 字幕插件

**简体中文** | [Español](README.es.md) | [English](README.en.md)

> 项目源来源：[vicvinue/jellyfin-plugin-subtitlecat](https://github.com/vicvinue/jellyfin-plugin-subtitlecat)

适用于 [Jellyfin](https://jellyfin.org) 的字幕提供商插件，可从 [subtitlecat.com](https://www.subtitlecat.com) 搜索并下载 `.srt` 字幕。

- 无需 API Key，无需注册账号
- 支持电影和剧集（单集）
- 支持 30 多种语言，内置中文（`zh`、`zh-CN`、`zh-TW`）、英语、西班牙语（含拉美 `es-419`）、葡萄牙语、日语、韩语、法语、德语、俄语等语言映射，并支持其他语言自动回退匹配

## 工作原理

subtitlecat.com 按**发布名称（release name）**索引字幕，而非按本地化标题或 IMDb ID。由于 Jellyfin 传递给字幕插件的可能是本地化译名（例如中文译名而非英文原名），本插件会优先根据**媒体文件名**构建搜索关键词：

- **剧集**：清理分隔符并截取至 `SxxExx` 标记（如 `Show.Name.S01E02.1080p...mkv` → `Show Name S01E02`）
- **电影**：清理分隔符并截取至年份（如 `Power.Ballad.2026.1080p.AMZN.WEB-DL...mkv` → `Power Ballad 2026`）

仅当按文件名未搜索到可用字幕时，才会回退使用 Jellyfin 元数据中的标题进行搜索。对于可识别的番号查询（如 `ATID-683`、`FC2-PPV-1234567`），先过滤番号不符的结果，兼容大小写及空格、点号、下划线、连字符等不同写法。

### 中文字幕选择优先级

请求中文（`chi` / `zho`）时，以搜索结果中的 **`(translated from …)`** 标记判断源语言，按以下顺序检查：

1. `(translated from Chinese)`，并带有 `.zh-cn(by transub)` 标记。
2. 其他 `(translated from Chinese)`。
3. `(translated from Japanese)`。
4. 没有标明来源。
5. `(translated from English)`、`(translated from Vietnamese)` 等其他语言来源。

文件名中的 `.ja`、`.en` 或 `whisperjav` 等文字不会覆盖网站的来源标记；仅带 Transub 标记而来源不是中文，也不会被提升到第一档。

插件按档位分批进入详情页，提取实际存在的 `.srt` 下载链接。每批最多检查 3 页，同档候选会全部检查；当前档没有可用中文链接时才进入下一档，找到后返回该档候选。同档内依次优先 `zh-CN → zh → zh-TW`、用户好评、下载量，再以非 BOT 和标题相似度辅助排序。保留通用中文、繁体中文兜底，不进行繁简转换。来源标记用于选择偏好，不保证翻译质量或时间轴准确。

其他目标语言继续使用原有的最多 3 页首轮、无结果时追加 2 页的检查方式。

## 安装

### 通过插件存储库安装（推荐）

1. 在 Jellyfin 中进入 **控制台 → 插件 → 存储库**
2. 添加以下存储库地址：
   ```
   https://raw.githubusercontent.com/vicvinue/jellyfin-plugin-subtitlecat/main/manifest.json
   ```
3. 前往 **目录**，找到 **SubMichi** 并点击安装
4. 重启 Jellyfin

### 手动安装

1. 从 [Releases](https://github.com/vicvinue/jellyfin-plugin-subtitlecat/releases) 下载最新版本的 zip 压缩包
2. 解压到 Jellyfin 的插件目录中：
   ```
   <JellyfinData>/plugins/SubMichi_1.2.4.0/
   ```
3. 重启 Jellyfin

## 使用说明

重启 Jellyfin 后即可直接使用（无需额外配置）：

- **自动下载**：在 **控制台 → 媒体库** 中编辑电影或剧集库，在「字幕下载器」中勾选 **SubtitleCat** 并选择目标语言（如中文）。
- **为已有媒体批量补下字幕**：安装插件后不会立刻重扫旧媒体，可前往 **控制台 → 计划任务** 手动运行 **下载缺失的字幕**（或配置定时执行），批量为媒体库中已有但缺少目标语言字幕的影片和剧集补下字幕。
- **手动搜索**：在具体影片或剧集页面点击菜单中的 **编辑字幕**，选择语言后即可搜索并下载来自 SubtitleCat 的字幕。

> [!IMPORTANT]
> - 插件在插件列表中显示为 **SubMichi**，在字幕提供商列表中显示为 **SubtitleCat**。
> - **自动下载必看**：由于 SubtitleCat 不支持文件哈希匹配，请在媒体库的字幕下载器设置中**取消勾选「需要哈希匹配 / 仅下载完美匹配的字幕（Require a hash match）」**，否则计划任务与自动下载会跳过本插件返回的结果（仅手动搜索可用）。
> - 如需覆盖已有内封字幕，请同时检查媒体库中「如果视频已包含字幕则跳过」等相关开关。

## 从源码构建

需要安装 .NET 9 SDK：

```bash
dotnet build -c Release
```

构建产物位于 `bin/Release/net9.0/Jellyfin.Plugin.SubtitleCat.dll`。

## 环境要求

- Jellyfin 10.11 或更高版本
- .NET 9 运行时（官方 Jellyfin Docker 镜像已内置）

## 许可证

[MIT](LICENSE)
