# DownKyi Core

<div align="center">

[![GitHub Repo stars](https://img.shields.io/github/stars/crazysmile-PhD/downkyicore)](https://github.com/crazysmile-PhD/downkyicore/stargazers)
[![GitHub forks](https://img.shields.io/github/forks/crazysmile-PhD/downkyicore)](https://github.com/crazysmile-PhD/downkyicore/network)
[![GitHub issues](https://img.shields.io/github/issues/crazysmile-PhD/downkyicore)](https://github.com/crazysmile-PhD/downkyicore/issues)
[![LICENSE](https://img.shields.io/github/license/crazysmile-PhD/downkyicore)](https://github.com/crazysmile-PhD/downkyicore/blob/main/LICENSE)

</div>

DownKyi Core 是基于哔哩下载姬 Windows 版与 Avalonia 的跨平台 B 站视频下载工具。项目使用 .NET 11、Avalonia 12、Microsoft Generic Host、Microsoft DI 与 CommunityToolkit MVVM。

## 下载

[![GitHub release](https://img.shields.io/github/v/release/crazysmile-PhD/downkyicore)](https://github.com/crazysmile-PhD/downkyicore/releases/latest)
[![GitHub Release Date](https://img.shields.io/github/release-date/crazysmile-PhD/downkyicore)](https://github.com/crazysmile-PhD/downkyicore/releases/latest)
[![GitHub downloads](https://img.shields.io/github/downloads/crazysmile-PhD/downkyicore/total)](https://github.com/crazysmile-PhD/downkyicore/releases/latest)

- Windows：`DownKyi-*-win-x64.zip` 或 `DownKyi-*-win-x86.zip`
- macOS：`DownKyi-*-osx-arm64.dmg` 或 `DownKyi-*-osx-x64.dmg`
- Linux：AppImage / deb / rpm

Windows ZIP 必须完整解压到新目录后再运行。`DownKyi.exe` 旁必须保留 `ffmpeg` 子目录；若程序报告文件不完整，请重新下载官方 Release 并完整解压，不要单独补放执行文件。

版本变化见 [CHANGELOG.md](CHANGELOG.md)，安装包见 [GitHub Releases](https://github.com/crazysmile-PhD/downkyicore/releases)。

后续正式版本另提供 `DownKyi-<版本>-verification.zip`，集中保存各安装包原有的 `.sha256` 与 `publish-manifest-*.json`。需要验证时，将 ZIP 内容解压到下载的安装包所在目录，再使用对应文件核对安装包哈希和逐文件内容。

## 功能

- 解析视频、合集、番剧、课程、收藏、历史记录和稍后再看等入口。
- 下载音频、视频、封面、弹幕、普通字幕和 AI 字幕。
- 互动视频可下载为包含片段和离线播放网页的文件夹；所有片段准备完成后才会交付，打开其中的 `index.html` 即可选择剧情。支持常见条件变量、随机数、自动分支、部分限时选项及剧情回溯。360°全景互动视频需要在网页中选择作品的 `videos` 文件夹，然后可拖动或使用方向键转动视角。作品允许记录时，同一浏览器可从上次播放位置继续，并恢复暂停画面上的限时选项；浏览器禁用本地存储时无法保存进度。未知表达式、隐藏选项及其他暂无法准确重现的互动会使任务失败，不会交付不完整的剧情。可选择封面、元数据及各片段的弹幕、字幕，离线播放器按剧情片段显示字幕和常见滚动、顶部、底部弹幕；弹幕同时按设置保存为 ASS 或 XML，字幕保存为 SRT。高级弹幕效果不在网页中还原，密集弹幕会限制同时显示的数量。浏览器需要支持所下载的视频编码和 WebGL 全景渲染。
- 桌面界面支持简体中文、繁體中文、English 和日本語；在「设置 → 基本 → 界面语言」选择，重新启动后生效。
- 内建下载器会按顺序规划文件分段，再以多连接并行下载，并保存严格校验的断点续传状态。
- 删除下载中任务时，同步停止下载器并清理已产生的媒体和临时文件。
- 新加入的下载任务完全按文件命名格式保存，`/` 决定目录层级，不额外添加标题文件夹。重名时在文件名后自动编号（如 `文件名(1)`），保留原目录与旧文件。下载中的重复任务会跳过，已完成的内容确认重新下载后另存一份；已有任务与续传路径不变。
- 失败任务点“重新下载”时会保留已保存且有效的文件，只补回缺失的文件。若已有文件损坏或无法读取，请先移走损坏的文件或检查权限后再试。ASS 和 XML 弹幕只缺一种时，补回的文件使用当前弹幕数据，可能与保留的另一份略有不同。
- 可在「设置 → 视频」关闭“下载时显示设置窗口”，之后直接使用保存的下载内容、路径和字幕偏好；旧设置中字幕已开启但未指定语言时仍会显示窗口。所选语言无字幕时不会自动进入待确认。
- 下载准备需要你选择时，右上角“待确认”会显示批次数量，不会自动弹出窗口。面板按内容收缩，直接列出实际影音变化和操作；多批待处理时可进入“批量选择”，勾选当前方案一起接受。详情按需展开，整份清单共用一个滚动区域。完成选择的项目立即移出面板；未选取及稍后到达的项目会保留。收起面板不会接受或取消任务，实际下载进度仍在下载管理查看。可在“设置 → 视频”开启画质或音质不足时自动使用可用的最高品质；其他确认规则不变。
- 导出会遮蔽认证凭据、URL 查询参数、邮箱、账号标识和文件路径的诊断日志，保留请求的网域与接口路径。

## 去水印工具

独立预览可用于定位水印、拖动时间轴检查画面，以及放大画面后用鼠标或 W、A、S、D 调整视野。画笔和橡皮擦可细化固定位置的水印选区；智能框选会在框内尝试选取浅色水印，仍需检查漏选和误选。

矩形和画笔选区会应用于视频中的固定位置；水印移动时需要其他处理方式。修补可能损坏水印下方的字幕或细字，请先预览多个时间点；目前不能保证还原被遮住的文字。导出使用新文件名，不覆盖原视频。

Linux 的独立视频预览依赖系统安装 LibVLC 及其视频解码插件，请使用对应发行版的软件包管理器安装。随软件发布的 FFmpeg 也需要兼容的系统库；不同版本的 FFmpeg 和发行版可能有不同的兼容性。如果启动时提示缺少或不兼容的系统库，请通过官方软件源更新所需库，必要时升级发行版。macOS 需要 macOS 15 或更新版本；如果系统版本较低，请先升级 macOS。

## 运行与数据目录

发布包已包含 .NET 和 FFmpeg，不需要另外安装运行环境。FFmpeg 优先无损 stream copy；必须转码时会探测可用的硬件 encoder，失败则记录原因并回退到软件编码。

多段 DURL 视频在来源时长已知、音视频编码配置一致时无损合并，保留原始画质与音轨；缺少必要信息或配置不兼容时使用转码路径。

纯音频下载保留原始音频编码：AAC 无损封装为 M4A，Hi-Res 无损音轨保存为 FLAC，Dolby 音轨保留在 MP4 容器中。独立音视频流合并时直接复制原始音视频流。已移除自动转 MP3 选项，旧设置文件中的该选项会被忽略，并在下次保存时移除。旧版已转成 MP3 的文件需重新下载来源音轨才能恢复原始品质。

默认数据目录：

- Windows：`%APPDATA%\DownKyi`
- macOS：`~/Library/Application Support/DownKyi`
- Linux：`$XDG_CONFIG_HOME/DownKyi`，未设置时通常为 `~/.config/DownKyi`

常用子目录：

- `Media`：默认下载目录
- `Logs`：应用和诊断日志
- `Storage`：SQLite 下载数据库
- `Config`：设置与登录信息
- `Cache`：图片和运行缓存

设置 `DOWNKYI_DATA_DIR` 可指定数据根目录。设置 `DOWNKYI_PORTABLE=1`，或在程序目录放置 `portable`、`.portable`、`DownKyi.portable`，可启用便携模式。

迁移或重建下载数据库时，程序会将原始数据库备份到 `Storage/Backup`。备份仅供高级数据修复使用，程序暂不支持直接还原。收到提示后，备份会保留三天。到期时如果程序已关闭，下次启动时会自动清除。需要长期保留时，请在「设置 → 基本 → 数据库备份」打开备份文件夹，将文件复制到其他位置。也可以在这里确认清除备份。

## 登录

无法扫码时，可在登录页面粘贴已登录 Bilibili 请求中的 `Cookie` header。程序会沿用二维码登录的保存和验证流程；验证失败、网络异常或取消时恢复原有凭据。Cookie 会保持已经编码的传输形式，登录资料由程序管理，无需手动编辑。

登录凭据使用系统安全储存：Windows 为当前用户的 DPAPI 加密文件，macOS 为钥匙圈，Linux 为 Secret Service（需要 libsecret、D-Bus session 及 GNOME Keyring 等提供者）。系统储存不可用或未解锁时会提示并保留原资料，不回退为明文保存。

首次启动会将旧 Cookie 在内存中转换，安全写入并读回校验后才清理已知旧明文与临时文件。迁移中断可在下一次启动重试。覆盖升级或同机搬移整个资料目录会保留安全储存标识；将资料带到另一台电脑或另一个系统用户时通常需要重新登录，设置、下载记录和任务资料仍保留。复制程序目录不会自动带走默认用户资料目录；使用便携模式时应一起复制整个资料目录，续传还需要原媒体／临时文件及可用的路径。

## 诊断

关于页面可打开日志目录或导出诊断日志，用于排查网络请求、下载器启停和续传、字幕／弹幕／封面处理、音视频合并以及退出清理。诊断 ZIP 的 `events.jsonl` 包含操作信息、警告、错误及经过相同规则脱敏的异常文字，不按条数、组件或消息句型筛选。导出从保留的日志读取事件并再次遮蔽敏感信息，以实际写入的 UTF-8 事件数据 24 MB 为上限，给 GitHub 的 25 MB 附件限制预留封装空间；超过时保留最新事件，并在 `manifest.json` 的 `truncated` 字段注明。诊断包不附加完整请求／回应正文、数据库或设置文件。公开上传前请检查诊断包内容。

## 开发者入口

开发需要 .NET 11 SDK。按问题类型进入唯一 owner：

- [AGENTS.md](AGENTS.md)：修改协议、导航顺序和禁止事项。
- [ARCHITECTURE.md](ARCHITECTURE.md)：当前拓扑、边界、invariant 与可执行防线。
- [docs/maintenance.md](docs/maintenance.md)：按领域组织的维护卡。
- [docs/testing/README.md](docs/testing/README.md)：测试基础设施和失败分类。
- [docs/operations/verification-and-rollback.md](docs/operations/verification-and-rollback.md)：正式验证与回滚命令。
- [DownKyiCore 工作項目](https://github.com/users/crazysmile-PhD/projects/2)：唯一工作管理入口，负责 Priority、Status、排序、Draft／待验证／待决定、In Progress 与 Done；单项工作的背景、范围、证据、验收与 PR 关联保存在对应 Issue。

本机运行：

```powershell
dotnet run --project .\src\DownKyi\DownKyi.csproj
```

## 免责声明

1. 本软件只提供视频解析，不提供资源上传或服务器存储功能。
2. 本软件仅解析来自 B 站的内容；格式修复、分段拼接或硬件加速流程可能进行转码和索引重建。
3. 解析内容的版权归原作者所有，内容提供者与上传者应承担相应责任。
4. 所有内容仅供学习交流；未经授权不得用于其他用途，请支持原始发布者与原创内容。
5. 因使用本软件产生的版权问题，软件作者概不负责。

许可与第三方归属见 [LICENSE](LICENSE) 和 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
