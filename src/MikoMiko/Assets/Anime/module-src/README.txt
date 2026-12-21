MikoMiko 追番/影视模块 1.5.0  (｡･ω･｡)ﾉ♡
==========================================

本模块是 MikoMiko 的可选独立模块：首页「追番/影视」页签默认处于「未下载」状态，
点一下下载页的大按钮即可获取本模块包（优先从当前版本 Release 资产
MikoMiko-AnimeModule.zip 下载，取不到时回退到安装目录随包附带的 anime-module.zip），
安装到应用数据目录 modules\anime；在追番/影视内容页右上角「卸载追番/影视」并确认后，
只删除该模块目录，回到下载页，不影响软件本体和其他功能。

模块包结构（参考 LibreSpark/LibreTV 的聚合配置与 Predidit/Kazumi 的规则源/资源包思路）
--------------------------------------------------------------------------
manifest.json             模块清单：数据源 providers[] 与分类片库 categories[]
                          （相当于 LibreTV 的源聚合配置，MikoMiko 运行时以它为准）
sources/subscription.json LibreTV-SourceList 兼容格式的数据源订阅导出
                          （name + sources[{key,name,url,detail,...}]），便于对照/二次整理
rules/*.json              Kazumi Plugin 风格的站点规则源（api/type/name/version/
                          baseURL/searchURL/searchMode/searchList/searchName/
                          searchResult/chapterRoads/chapterResult/referer/userAgent …）
                          运行时由 AnimeModuleService.LoadRules() 读取，用规则里的
                          baseURL / searchURL 覆盖对应站点的首页与搜索模板
catalog/builtin.json      内置番剧目录：14 条指向站点公开详情页的番剧条目，
                          内容页在站点失联/离线时用这份片单兜底，也可在
                          「查看全部 → 片库 → 编辑精选」里单独浏览
covers/*.png              内置片单的自绘封面（原创渐变卡片，不含第三方海报）
README.txt                本说明

数据源站点（与 manifest.json 一致）
----------------------------------
- 樱花动漫1：https://www.zhuidm.net/
- 樱花动漫2：https://yinghdm.org.cn/
- 樱花TV：https://www.yhdmtv.cc/
- PIDEC：https://superpix.com.cn/
- 南瓜电影：https://v.vcinema.cn/
- 七猫视频：https://milace.cn/
- 电影先生：https://silidm.com/
- 漫漫看：https://www.manmankan.com/
- 麻花影视：https://mh-ys.cc/
- 哔哩哔哩：https://www.bilibili.com/
- 腾讯视频：https://v.qq.com/

版权说明
--------
本模块只包含配置、规则与自绘封面，不内置任何视频流、也不盗用受版权保护的影视资源；
所有播放都实时解析对应站点的公开页面，并在 MikoMiko 软件内播放。
第三方站点内容版权归原站点与权利人所有，本模块仅提供聚合与播放入口。