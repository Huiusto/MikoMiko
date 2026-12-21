MikoMiko 追番/影视模块 1.6.0
更新日期：2026-12-21

一、模块里有什么
1. manifest.json：数据源与分类片库配置（LibreTV 式聚合配置）。
   数据源共 15 个：6 个站点首页 + 9 个 MacCMS 公开采集接口（无尽资源、魔都资源、最大资源、红牛资源、金鹰资源、360资源、虎牙资源、牛牛资源、量子资源），其中 9 个支持关键词搜索。
   分类片库共 13 个：电影(78)、电视剧(74)、短剧(55)、动漫(62)、日漫(11)、国漫(12)、欧美动漫(11)、其他动漫(11)、动漫电影(11)、中国港澳台动漫(10)、漫剧(9)、综艺(37)、纪录片(9)。
2. rules/：Kazumi Plugin 风格的站点规则源，每个数据源一份，写明 baseURL / searchURL / 章节规则与解析器类型。
   parser=maccms 的规则走 MacCMS V10 JSON 接口（ac=videolist）：列表取 list[]，点开取 vod_play_from / vod_play_url 得到多线路与每集直链。
3. catalog/builtin.json：内置片单 128 部，按 10 个分类分布（cn-anime、jp-anime、west-anime、anime-movie、movie、tv、doc、variety、short、comic），每个条目记录了采集接口地址与 vod_id，点击时实时取线路与选集。
4. covers/：内置片单的自绘封面（模块原创，不含任何第三方海报图）。
5. sources/subscription.json：同一批数据源按 LibreTV SourceList 格式导出的可移植清单，方便对照与二次整理。

二、怎么用
- 追番/影视页右上角可卸载模块，卸载只删除模块自己的目录（数据源配置、规则源、内置片单和封面），软件本体不受影响。
- 打开任意作品进入播放页后可以追剧、换线路、选集；追剧列表保存在软件数据目录的 anime-follows.json。

三、说明
- 模块只读取公开页面与公开接口，不提交任何账号信息，也不在软件内展示站点网页广告。
- 第三方站点地址可能变化或临时不可用，可在 rules/ 里改 baseURL / searchURL 后重新打包，或等下一次模块更新。
