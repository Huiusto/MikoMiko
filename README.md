<p align="center">
  <img src="docs/icon.png" width="128" height="128" alt="MikoMiko 图标" />
</p>

<h1 align="center">MikoMiko</h1>

<p align="center">一个更轻盈的米游社多功能第三方桌面客户端</p>

> 当前版本 **0.1.77** · 主色 **#4EA4DD（米蓝）**

一个基于 **WPF (.NET 8)** 的米游社第三方桌面客户端

左侧竖排导航（首页 / 启动 / 视频 / 关注 / 抽卡记录 / 每日任务 / 我的，左下上传、设置），浅色卡片流。

## 主要功能

- **启动页**：米哈云游多游戏切换、官方壁纸、与官方启动器同步的「相关内容」五秒轮播，支持原生预下载与绝区零 DX12 启动开关，支持游戏设置与显示开关
- **首页**：推荐 / 板块 / 网页 / 追番·影视频道，四列卡片流，下滑自动加载更多
- **视频**：支持刷视频，支持 W/S 与方向键切换、Q 点赞、E 收藏、本机 Range 代理边下边播
- **关注**：只看登录后关注用户的动态，支持阅读器评论、刷新与返回顶部
- **抽卡记录**：多游戏卡池汇总、保底统计、记录导入与导出
- **每日任务**：米游社签到、游戏任务执行与验证码内嵌显示
- **我的**：官方通行证二维码登录、个人主页、角色管理与自定义背景
- **上传**：按板块发布长文、图片或视频，内容在软件内直接编辑
- **追番 / 影视**：内置番剧与音乐会，全部在软件内解析播放，失败只在本机提示
- **设置**：常规、配色、字体、启动方式、缓存与下载位置、应用维护、应用信息、更新日志

## 功能页预览

<table>
  <tr>
    <td align="center"><img src="docs/readme/launch.jpg" width="300" alt="启动页" /><br /><b>启动页</b><br />官方内容轮播与多游戏切换</td>
    <td align="center"><img src="docs/readme/home.jpg" width="300" alt="首页" /><br /><b>首页</b><br />推荐、板块与帖子卡片流</td>
    <td align="center"><img src="docs/readme/video.jpg" width="300" alt="视频" /><br /><b>视频</b><br />整屏滑动与点赞收藏</td>
  </tr>
  <tr>
    <td align="center"><img src="docs/readme/follow.jpg" width="300" alt="关注" /><br /><b>关注</b><br />关注用户动态与评论</td>
    <td align="center"><img src="docs/readme/gacha.jpg" width="300" alt="抽卡记录" /><br /><b>抽卡记录</b><br />卡池统计与保底进度</td>
    <td align="center"><img src="docs/readme/daily.jpg" width="300" alt="每日任务" /><br /><b>每日任务</b><br />签到与任务执行</td>
  </tr>
  <tr>
    <td align="center"><img src="docs/readme/mine.jpg" width="300" alt="我的" /><br /><b>我的</b><br />账号资料与角色管理</td>
    <td align="center"><img src="docs/readme/upload.jpg" width="300" alt="上传" /><br /><b>上传</b><br />按板块发布长文、图片或视频</td>
    <td align="center"><img src="docs/readme/settings.jpg" width="300" alt="设置" /><br /><b>设置</b><br />外观、缓存与版本信息</td>
  </tr>
</table>

## 功能

| 页面 | 说明 |
| --- | --- |
| 首页 | **推荐 / 板块 / 网页 / 追番·影视** 四个页签；帖子分区筛选与 4 列卡片流，向下滑动自动加载更多；帖子（含视频帖）点击后在软件内直接打开 |
| 追番/影视 | 首页页签与独立入口共用；顶部为银发少女横幅；内置 7 部番剧与 10 场音乐会，点击即可在软件内播放，播放失败只在软件内提示、不跳网页 |
| 视频 | **整屏刷视频**：上下滑动或 `W/S`、方向键切下一条；`Q` 点赞 / 取消，`E` 收藏 / 取消；**本机 Range 代理边缓冲边播放**，进度条可拖动；底部恢复弹幕输入与发送，弹幕仅保存在本机；支持全屏播放 |
| 关注 | **只展示登录后关注的人**的动态；卡片可点入阅读器评论，右下角提供刷新与返回顶部 |
| 我的 | **应用内嵌官方通行证二维码登录**，登录后展示蓝色横幅个人主页；支持自定义背景、恢复默认背景；角色管理可点开对应游戏详情与帖子 |
| 设置 | 单列分区排版，右侧目录点击同步选中；常规、配色、字体、启动方式、缓存与下载位置、应用维护、应用信息、免责声明、更新日志 |

> 0.1.7 起左侧导航顺序为首页、视频、关注、我的，入口 key 仍为 `Moment`。

其它能力：

- 视频推荐：普通作者 1 天内不重复，官方视频按 BV / 帖子 2 小时内不重复，重启后仍生效
- 无边框窗口（`WindowChrome` + Win11 圆角），自定义标题栏的最小化 / 最大化 / 关闭
- 浅色 / 深色主题实时切换（运行时替换 `Palette.*.xaml`）
- 十套主题色实时切换（`ThemeService.ApplyAccent` 覆盖 `Brush.Accent*`）
- 界面固定简体中文，不再运行时切换语言
- 关闭行为可选：最小化到托盘 / 退出 / 询问
- 设置持久化到 `%LOCALAPPDATA%\MikoMiko\settings.json`
- 接口失败自动回落到内置演示数据，离线也能浏览界面

## 环境要求

- Windows 10 1809 及以上
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- Visual Studio 2022（安装 **「.NET 桌面开发」** 工作负载，含 .NET 8 目标包）

## 构建与运行

已提供安装包：`dist/MikoMiko-Setup-0.1.77.exe`（WPF 自绘安装器，安装时可自选目录并自动创建 `MikoMiko` 文件夹，单用户安装、无需管理员，自动创建开始菜单与桌面快捷方式，可在「设置 → 应用维护 → 卸载」或控制面板卸载）。

Visual Studio：

1. 打开 `MikoMiko.sln`
2. 还原 NuGet 包（唯一依赖：`CommunityToolkit.Mvvm 8.2.2`）
3. F5 运行

命令行：

```powershell
dotnet build MikoMiko.sln -c Release
dotnet run --project src/MikoMiko/MikoMiko.csproj
```

首次启动会联网请求米游社公开接口；若被限流/断网，会自动使用内置演示数据，并把状态标示为「演示数据」。

## 项目结构

```
MikoMiko/
├─ MikoMiko.sln
├─ LICENSE
├─ docs/shots/            各页面渲染截图
└─ src/MikoMiko/
   ├─ App.xaml(.cs)        启动、主题/语言初始化、单实例
   ├─ GlobalUsings.cs      WinForms/WPF 同名类型别名
   ├─ Assets/              图标、logo、演示素材
   ├─ Controls/            AsyncImage（异步图片）、AdaptiveGridPanel（自适应列数）
   ├─ Converters/          值转换器
   ├─ Localization/        Loc 三语字典
   ├─ Models/              FeedItem、MomentItem、GameAccount、UserProfile、AppSettings …
   ├─ Services/            设置、主题、字体、图片缓存、米游社 API、内容聚合、演示数据
   ├─ Themes/              Palette.Light/Dark.xaml、Styles.xaml
   ├─ ViewModels/          Shell / Home / Video / Moment / Mine / Settings / PostDetail
   └─ Views/               MainWindow、五个页面、帖子详情窗口
```

## 数据来源

使用的米游社公开接口（只读，均需 `User-Agent` / `Referer` / `Origin` 请求头）：

- `bbs-api-static.miyoushe.com/apihub/wapi/webHome` —— 首页推荐流
- `bbs-api.miyoushe.com/post/wapi/getForumPostList` —— 板块帖子
- `bbs-api.miyoushe.com/post/wapi/getPostFull` —— 帖子详情、视频直链
- `bbs-api.miyoushe.com/post/wapi/searchPosts` —— 全站搜索（首页搜索）
- `bbs-api.miyoushe.com/post/wapi/getPostReplies` —— 评论与楼中楼
- `bbs-api.miyoushe.com/post/wapi/releaseReply` —— 发表评论 / 回复（需登录）
- `bbs-api.miyoushe.com/user/wapi/getUserFullInfo` —— 用户信息

本项目与米哈游 / 米游社官方无任何关联，接口可能随时变更。

## 开发调试

```powershell
# 渲染指定页面为 PNG（开发调试用）
MikoMiko.exe --shot Home  docs\shots\Home.png
```

## 许可证

[MIT](LICENSE)

