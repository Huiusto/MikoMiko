<p align="center">
  <img src="docs/icon.png" width="128" height="128" alt="MikoMiko 图标" />
</p>

<h1 align="center">MikoMiko</h1>

<p align="center">一个更轻盈的米游社多功能第三方桌面客户端</p>

> 当前版本 **1.0.80** · 主色 **#4EA4DD（米蓝）** · 平台 **Windows 10 1809 及以上（x64）** · 技术栈 **WPF / .NET 8 / WebView2**

MikoMiko 把米游社的社区浏览、视频、关注动态、抽卡记录、每日任务和角色资料，与米哈游官方启动器的游戏获取 / 更新 / 预下载能力，收在同一个无边框窗口里。

左侧竖排导航为 **首页 / 启动 / 视频 / 关注 / 抽卡记录 / 每日任务 / 我的**，左下角是 **上传** 与 **设置**；整体为浅色卡片流，窗口无边框并带 Win11 圆角与自定义标题栏。

## 功能页预览

<table>
  <tr>
    <td align="center"><img src="docs/readme/launch.jpg" width="300" alt="启动页" /><br /><b>启动页</b><br />官方内容轮播、预约游戏与「相关内容」阅读器</td>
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
| 首页 | **推荐 / 板块 / 网页 / 追番·影视** 四个页签；「猜你喜欢」上方新增固定「推荐」区，按顺序展示 7 条 B 站视频（人偶学园、女武神的餐桌、女武神的餐桌 第二季、黄金庭院：冬日里的新年愿望、旅途危机！圣芙蕾雅号特别事件、《原神》长期项目启动·概念PV、《崩坏：星穹铁道》原创动画•概念PV——「死于午后」），封面 + 标题点击即进软件内播放；板块按游戏分区筛选，四列卡片流下滑自动加载更多；帖子（含视频帖）点击后在软件内打开阅读器，可看评论、点赞、进合集；软件启动后自动加载首批帖子流与追番/影视「猜你喜欢」 |
| 启动 | 米哈云游多游戏切换；官方壁纸与五秒轮播；主按钮随状态变为开始游戏 / 更新游戏 / 获取游戏 / 预约；三横游戏设置与原生预下载（自选资源、语音包、暂停续传）；**断点续传**：进度与已完成文件清单持久化到 `download-state\<游戏>.json`，退出或卡死后重新进入先校验本地文件（大小 / MD5），已完成的跳过、未完成的 Range 续传、损坏的重下，校验 / 恢复提示「正在校验…」，开始游戏 / 获取游戏 / 更新游戏 / 预下载四入口共用，取消不再清空已下载文件 |
| 视频 | **整屏刷视频**：上下滑动或 `W/S`、方向键切下一条；`Q` 点赞/取消，`E` 收藏/取消；本机 Range 代理边缓冲边播放，进度条可拖动；支持清晰度切换、下载与全屏；弹幕为本机生成，仅保存在本机；右侧点赞 / 评论 / 收藏 / 分享（发布页）为新透明底图标（默认白剪影、激活蓝填充）；右侧评论 / 简介信息面板可用鼠标滚轮上下滚动；登录后点赞 / 收藏 / 评论 / 分享成功不弹文本提示（只变图标态），未登录点击互动按钮弹浅蓝白轻提示「请先登录账号」；点赞 / 收藏状态以官方 `getPostFull` 的 `self_operation` 为准同步，收藏 / 取消收藏走官方 `collectPost`（`is_cancel`） |
| 关注 | **只展示已登录账号关注的人**的动态；帖子卡片有标题时在正文上方加粗显示标题、正文紧随其后，无标题只显示正文（与首页 / 用户主页 / 我的发布同口径）；卡片可点进阅读器评论，右下角悬浮的刷新、置顶两个圆钮为新透明底图标（仅内容可滚动时显示） |
| 抽卡记录 | 原神、崩坏：星穹铁道、绝区零、崩坏3、千星奇域、星布谷地（页面标题为「唤舟记录」）；读取游戏日志获取记录（绝区零按真实卡池类型区分），提供卡池概览、UP 标记、已垫抽数、保底进度、出货分析、CSV 导出与账号数据清理 |
| 每日任务 | 米游社签到 + 米游币任务；页头「添加账号」「积分兑换」「刷新」三个按钮并排，「积分兑换」改为从右侧滑出的抽屉面板打开米游币兑换中心（宽度刚好放下移动端 460px 兑换页、带滑入滑出动画与浅蓝白圆角悬浮样式、内容支持鼠标滚轮与按住鼠标右键拖动滑动、点抽屉外部 / ✕ / Esc 关闭、适配浅色 / 深色主题、不跳外部浏览器）；需要验证时在软件内弹出验证窗口；支持多账号管理；手机号 / 网页登录账号做社区打卡时实测官方接口只认 stoken，会明确提示扫码登录或补充含 stoken 的完整 Cookie，不再报错中断，其余任务照常完成 |
| 我的 | 未登录页为**左右两栏**（左：手机号验证登录 + Cookie 备用登录；右：扫码登录），浅蓝白 `#4EA4DD` 风格、整洁对齐；**内嵌官方通行证二维码登录**，也支持**手机号验证登录**（输入手机号 → 获取官方短信验证码并倒计时 → 验证码登录，自动保存为当前账号；获取验证码遇米哈游风控 `-3101 / x-rpc-aigis` 时自动弹出软件内极验 WebView2 窗口，用户手动完成滑块 / 图形验证后带 `x-rpc-aigis` 结果自动重试发送，成功再开始 60 秒倒计时，失败区分风控验证与网络错误；界面提示只显示掩码手机号如 `151****0278`，登录成功后自动清空输入框，代码中不保留任何真实手机号）与 Cookie 登录；扫码区带 iPhone / Android 客户端下载两个图标按钮（专用新图标，不带标题、副标题、ToolTip 等任何附加说明文案，悬浮浮出对应二维码）；手机号 / 验证码 / Cookie 输入框已彻底修复文字被裁切的问题（模板去掉重复内边距，文字深色、光标与选区清晰可见）；未登录页顶部新增浅蓝白提示条「**优先推荐使用扫码登录**」；登录后展示个人主页与自定义背景；右下角悬浮与首页同款的**刷新**与**回到顶部**两个浅蓝白圆钮（图标为新的透明底刷新 / 置顶图，仅内容可滚动时显示，刷新重新拉取我的页资料与状态并回到顶部）；**角色管理**默认四款游戏一排、可切三款一排，读取官方战绩卡片并点开进对应游戏详情；我的发布 / 评论 / 合集 / 收藏 |
| 上传 | 选择板块后发布长文、图片或视频，正文在软件内编辑，支持图片上传 |
| 追番/影视 | 首页页签进入；默认「未下载」的下载页，点击大按钮后下载独立模块包（优先当前版本 Release 资产 `MikoMiko-AnimeModule.zip`，失败回退随包本地包并可重试），下载中显示真实进度；装好后进入内容页：**29 个数据源**（无尽、魔都、最大、红牛、金鹰、360、虎牙、牛牛、量子、非凡、暴风、索尼、新浪、极速、茅台、电影天堂、百度、优酷、如意、豪华、闪电、速播、光速 23 个 MacCMS 公开采集接口 + 樱花动漫、樱花TV、电影先生、漫漫看、哔哩哔哩等 6 个站点解析源，参考 LibreTV 的 MacCMS 采集方式，已去掉「优质资源」）、**13 个分类**、**352 条逐条真实校验可播的内置片单**与搜索、我的收藏（旧版 1.6.0 / 1.7.0 模块升级软件后自动换新到 1.8.0）；不再出现红色 ✕ 与「暂无可用资源」提示，无资源站点直接不展示；「猜你喜欢」与「查看全部」滚到底部自动续载（每批 14 条、去重候选池）；播放页「**收藏**」（原「追番」）右侧新增「**下载**」按钮：弹窗逐集勾选 + 全选 / 取消全选 → 下载到 `<下载位置>\<剧名>\`，文件名保留站点原始集名（`正片` / `第01话` / `PV` / `预告`，未命名才用「第X集」，重名自动加序号；HLS 合并 `.ts`，直链保留 `.mp4` 等扩展名）；弹窗每集显示对应大小（MB，HLS 分片估算标「约」，取不到显示「大小未知」且不阻塞下载）；下载先写 `.part` 临时文件、关闭句柄后原子重命名，同一目标串行写入、被占用自动退避重试，仍失败给出中文提示，已有完整文件提示覆盖 / 跳过 / 取消，`.part` 断点续传、并发 1~3、单集取消、进度面板、完成 / 失败浅蓝白轻提示与文件有效性校验；播放页打开后**自动并发查询所有网站**：有同一资源的站点前打**蓝色 ✓**；**「查询网站」默认两排 + 可拖动横向滑块**（保留「显示全部 / 关闭展开」：显示全部展开全部站点、再点关闭展开收回两排）；播放页右上角不提供「网页播放」外链按钮；**顶栏叠图吸顶**：「我的收藏」「搜索框」「自定义规则」「卸载追番/影视」四按钮以叠图（overlay）方式固定在视口顶部，滚动前后位置不变，向下滚动只滚插画与下方内容；点开作品先显示不拦截点击的「正在加载…」浮层，单源失败自动换源重试（单源 10 秒、总 30 秒超时）；右下角悬浮的刷新、置顶按钮为新透明底图标；**同一部作品不同链接只显示一张卡片**（猜你喜欢 / 片库 / 搜索 / 分类列表按规范化标题去重）；右上角「卸载追番/影视」带确认框，确认后弹出「正在卸载」进度弹窗，卸载完回到下载页；**自定义规则面板**：内置默认规则 16 条实测可用项（13 条可用 MacCMS 采集接口 + 樱花TV / 电影先生 / 漫漫看；不可用的樱花动漫、PIDEC、南瓜电影、七猫视频、麻花影视已移除，旧版残留自动过滤）与自建规则一同列出，可启停 / 编辑 / 删除 / 恢复默认；弹窗三行布局可滚动不截断、✕ 用 Path 绘制清晰可见且支持 Esc 关闭、输入框文字完整显示；「我的收藏」空态右上角有返回；电影先生适配新版苹果 CMS 模板（player_aaaa 直链 m3u8）；站内播放器为浅蓝白主题，支持多线路切换、选集、Anime4K 超分与**弹幕同步**（B 站官方与按片名匹配 B 站的第三方源按时间轴滚动渲染弹幕，右下角浅蓝白「弹幕开 / 弹幕关」开关可切换并记忆状态），全程不出软件 |
| 设置 | 单列分区排版，右侧目录点击同步选中：**常规设置**（配色模式、字体、启动方式：启动页 / 首页 / 视频 / 首页「追番/影视」板块四选一、关闭行为）、**缓存管理**（缓存大小、运行期间每 10 分钟自动清理一次缓存——清理范围含视频 / 网页 / 图片缓存与临时文件，正在使用的文件不动，并显示上次清理时间、删除文件数与释放空间、下载位置）、**应用维护**（检查更新、卸载：确认弹窗只保留标题「卸载应用」与正文「你真的要卸载MikoMiko吗？大哭.JPG」，弹窗不可拖动、点外部不关闭、浅蓝白遮罩）、**应用信息**（名称、版本仅显示版本号如 `1.0.80`、运行环境、数据目录、打开 / 更改数据目录；文案以「我」的单人称撰写）、**免责说明**（4 条分点：非官方声明 / 版权归属 / 使用后果与侵权联系 / 同意说明，统一用「我」）、**开源说明**（MIT 许可证、技术栈、复用说明，去掉重复的致谢与非官方声明条目） |

> 界面固定简体中文；左侧导航项的入口 key 仍为 `Home` / `Launch` / `Video` / `Moment` / `Gacha` / `Daily` / `Mine`。

其它能力：

- **应用内更新**：从 GitHub Releases 检查新版本 → 整页插画下载页 → 下载完成后静默安装并重启；下载器多线路并发测速（官方直连 + 多个公共加速镜像）、6 段并行 Range、断点续传、失败换线路，并做文件长度与 MZ 头校验
- 无边框窗口（`WindowChrome` + Win11 圆角），自定义标题栏的最小化 / 最大化 / 关闭
- 浅色 / 深色主题实时切换（运行时替换 `Palette.Light|Dark.xaml`）
- 十套主题色实时切换：米蓝 `#4EA4DD`、原青 `#38BFB0`、星金 `#E2B23C`、绝黄 `#F2C230`、崩2橙 `#FF8A3D`、崩3蓝 `#5B8FF9`、未定冷 `#7FA8CF`、萝莉粉 `#FF8FB5`、御姐紫 `#A277D6`、胡桃红 `#E2553F`
- 单实例运行：重复启动会唤醒已有窗口——再次点击桌面图标 / 开始菜单快捷方式 / exe 不再开新实例，而是把已运行的主窗口还原并置前（最小化到任务栏、关闭后隐藏到系统托盘的都能恢复），新进程随即退出；关闭行为可选最小化到托盘 / 直接退出 / 每次询问
- 统一的弹窗与轻提醒：全部弹窗统一为浅蓝白圆角样式（带 ✕ 关闭按钮，普通弹窗也可 Esc / 点遮罩关闭；确认类弹窗与选集下载选择弹窗点外部不关闭、只能点按钮或 ✕，遮罩为浅蓝白不压暗，主按钮与次按钮区分、图标与字号统一），长标题与长正文自动换行、可滚动不裁切；纯提示类（提示 / 成功 / 警告 / 错误）为非模态轻提醒，顶部居中淡入淡出、约 2.6 秒自动消失、不拦截点击与滚动，确认 / 输入类仍为模态弹窗
- 设置与缓存都在 `%LOCALAPPDATA%\MikoMiko`（`settings.json`、图片缓存、WebView2 数据），可在「设置 → 应用信息」打开或更改数据目录
- 接口失败自动回落到内置演示数据，断网也能浏览界面
- 安装包为自绘安装器：自选安装目录、单用户安装、无需管理员，自动创建开始菜单与桌面快捷方式

## 环境要求

- Windows 10 1809 及以上（x64）
- 系统需具备 **WebView2 运行时**（Windows 11 通常已内置）
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- Visual Studio 2022（安装 **「.NET 桌面开发」** 工作负载，含 .NET 8 目标包）

## 构建与运行

已提供安装包，见 [Releases](https://github.com/Huiusto/MikoMiko/releases/latest) 的 `MikoMiko-Setup-1.0.80.exe`（单用户安装、无需管理员，可在「设置 → 应用维护 → 卸载」或控制面板卸载）。

Visual Studio：

1. 打开 `MikoMiko.sln`
2. 还原 NuGet 包（依赖：`CommunityToolkit.Mvvm 8.2.2`、`Microsoft.Web.WebView2 1.0.4370.26`、`QRCoder 1.4.3`、`System.Security.Cryptography.ProtectedData 8.0.0`、`ZstdSharp.Port 0.8.1`）
3. F5 运行

命令行：

```powershell
dotnet build MikoMiko.sln -c Release
dotnet run --project src/MikoMiko/MikoMiko.csproj

# 生成自包含的免安装版本
dotnet publish src/MikoMiko/MikoMiko.csproj -c Release -r win-x64 --self-contained true -o dist/app
```

首次启动会联网请求米游社公开接口；若被限流或断网，会自动使用内置演示数据，并把状态标示为「演示数据」。

## 项目结构

```
MikoMiko/
├─ MikoMiko.sln
├─ LICENSE
├─ docs/readme/            README 预览图
├─ docs/shots/             各页面渲染截图
├─ installer/ui/           WPF 自绘安装器与打包脚本
└─ src/
   ├─ MikoMiko/
   │  ├─ App.xaml(.cs)      启动、主题初始化、单实例、命令参数
   │  ├─ Assets/            图标、各游戏 logo（Assets/Games）、追番素材与规则
   │  ├─ Controls/          AsyncImage（异步图片）、AdaptiveGridPanel（自适应列数）
   │  ├─ Converters/        值转换器
   │  ├─ Interaction/       托盘、窗口交互等胶水代码
   │  ├─ Localization/      Loc 字典（固定简体中文）
   │  ├─ Models/            FeedItem、MomentItem、GameAccount、UserProfile、AppSettings …
   │  ├─ Services/          30+ 服务：米游社 API、内容聚合、登录、抽卡、签到、
   │  │                     游戏安装 / 更新 / 预下载 / 预约、Sophon、下载器、
   │  │                     视频代理与缓存、追番（Anime*）、更新、主题、字体、缓存清理
   │  ├─ Themes/            Palette.Light/Dark.xaml、Styles.xaml
   │  ├─ ViewModels/        Shell / Home / Video / Moment / Mine / Upload / Settings /
   │  │                     PostDetail / PostReader / UserProfile / Anime
   │  └─ Views/             主窗口与全部页面：启动、首页、视频、关注、抽卡、每日任务、
   │                        我的、上传、设置、阅读器、帖子详情、用户主页、追番·影视
   │                        （含站内播放器）、登录 / 验证 / 安装 / 更新 / 启动画面
   └─ FlutterAnime/         追番播放模块（Dart，内置 8 个站点规则）
```

## 数据来源

公开接口（只读为主，需 `User-Agent` / `Referer` / `Origin` 请求头）：

- `bbs-api-static.miyoushe.com/apihub/wapi/webHome` —— 首页推荐流
- `bbs-api.miyoushe.com/apihub/wapi/getAllGamesForums` —— 板块分区与游戏列表
- `bbs-api.miyoushe.com/post/wapi/*` —— 板块帖子、帖子详情与视频直链、全站搜索、评论与楼中楼、发表评论（需登录）
- `bbs-api.miyoushe.com/user/wapi/*`、`getUserFullInfo` —— 用户信息与关注动态
- `bbs-api.miyoushe.com/collection/wapi/collection/list` —— 合集阅读
- `passport-api.mihoyo.com/account/ma-cn-passport/*` —— 扫码登录（二维码创建 / 状态轮询 / 换取 token）、手机验证码登录（`loginByMobileCaptcha`）
- `passport-api.mihoyo.com/account/ma-cn-verifier/verifier/createLoginCaptcha` —— 手机验证码登录的官方短信验证码发送；遇风控 `-3101` 时读取响应头 `x-rpc-aigis`（`session_id` + 极验初始化参数）弹软件内极验窗口，完成后按 `x-rpc-aigis: session_id;base64(JSON.stringify(getValidate()))` 重试发送
- `api-takumi.mihoyo.com/binding/api/*` —— 账号绑定角色、`genAuthKey`
- `api-takumi-record.mihoyo.com/game_record/card/wapi/getGameRecordCard` —— 角色管理的战绩卡片
- `public-operation-*.mihoyo.com/*/getGachaLog` —— 抽卡记录（原神 / 星铁 / 绝区零 / 崩坏3 / 千星奇域，含绝区零真实卡池类型）
- `api-takumi.mihoyo.com/event/luna` —— 米游社签到与米游币任务
- `hyp-api.mihoyo.com/hyp/hyp-connect/api/*`、`downloader-api.mihoyo.com`（Sophon）—— 游戏列表、分支与包体信息、分块下载
- 追番：模块包 29 个数据源（23 个 MacCMS 采集接口 + 6 个站点规则，已移除「优质资源」），另有 `api.bilibili.com` 番剧搜索与播放地址解析；内置片单 352 条均经真实流探测；自定义规则内置默认 16 条实测可用项（13 条 MacCMS 采集接口 + 樱花TV / 电影先生 / 漫漫看等站点规则，不可用站点已移除不接入）

本项目与米哈游 / 米游社官方无任何关联，所有接口均可能随时变更；登录信息只保存在本机。

## 开发调试

```powershell
# 渲染指定页面为 1614×940 的 PNG（开发调试用）
MikoMiko.exe --shot Home docs\shots\Home.png

# 预览应用内更新提示页
MikoMiko.exe --update-preview

# 预览验证码弹窗
MikoMiko.exe --captcha-preview

# 安装完成后由安装器调用，预置启动页状态
MikoMiko.exe --prepare-launch
```

`--shot` 支持 `Home` / `Launch` / `Video` / `Gacha` / `Daily` / `Mine` / `Settings` / `Anime` / `Upload` / `Reader` 等页面名，部分页面还能追加参数（如 `--shot Gacha out.png genshin` 直接切到对应游戏）。

## 许可证

[MIT](LICENSE)
