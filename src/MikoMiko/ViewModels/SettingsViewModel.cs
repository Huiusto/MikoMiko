using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MikoMiko.Controls;
using MikoMiko.Localization;
using MikoMiko.Models;
using MikoMiko.Services;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;

namespace MikoMiko.ViewModels;

/// <summary>设置页：常规、窗口、播放、维护、关于等。</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly SettingsService _service;
    private readonly ContentService _content;

    public SettingsViewModel(SettingsService service, ContentService content)
    {
        _service = service;
        _content = content;

        // 账号卡片有两处文案由 VM 拼接，切换语言时主动刷新，避免停留在旧语言。
        Loc.Instance.PropertyChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(AccountName));
            OnPropertyChanged(nameof(AccountUid));
            OnPropertyChanged(nameof(AccountActionText));
        };

        // 0.1.99：追番/影视下载弹窗里也能「更改下载位置」，改完设置页显示的下载目录同步刷新。
        Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppSettings.DownloadPath))
            {
                OnPropertyChanged(nameof(DownloadDirectory));
                Toast = "已更新下载位置";
            }
        };

        Sections = new ObservableCollection<ChoiceOption>
        {
            new("General", Loc.Instance["S.General"]),
            new("Cache", Loc.Instance["S.Cache"]),
            new("Maintain", Loc.Instance["S.Maintain"]),
            new("AppInfo", "应用信息"),
            new("Disclaimer", Loc.Instance["S.Disclaimer"]),
            new("OpenSource", Loc.Instance["S.OpenSource"]),
        };
        Sections[0].IsSelected = true;

        ThemeOptions = new ObservableCollection<ChoiceOption>
        {
            new("System", Loc.Instance["S.Theme.System"]),
            new("Light", Loc.Instance["S.Theme.Light"]),
            new("Dark", Loc.Instance["S.Theme.Dark"]),
        };

        FontOptions = new ObservableCollection<ChoiceOption>(
            FontService.Available.Select(f => new ChoiceOption(f.Name, f.Display)));

        QualityOptions = new ObservableCollection<ChoiceOption>
        {
            new("1080P", "1080P"), new("720P", "720P"), new("480P", "480P"), new("Auto", "自动"),
        };

        WindowSizeOptions = new ObservableCollection<ChoiceOption>
        {
            new("Default", Loc.Instance["S.WindowDefault"]),
            new("Small", Loc.Instance["S.WindowSmall"]),
            new("Large", Loc.Instance["S.WindowLarge"]),
        };

        CloseOptions = new ObservableCollection<ChoiceOption>
        {
            new("Tray", Loc.Instance["S.CloseTray"]),
            new("Exit", Loc.Instance["S.CloseExit"]),
            new("Ask", Loc.Instance["S.CloseAsk"]),
        };

        AccentOptions = new ObservableCollection<AccentPreset>(ThemeService.Accents);

        SyncSelections();
        RefreshCacheSize();
        // 1.0.60：每 10 分钟的自动清理完成后刷新「上次清理」与缓存占用。
        CacheJanitor.Completed += OnCacheJanitorCompleted;
    }

    private void OnCacheJanitorCompleted()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        dispatcher.BeginInvoke(new Action(() =>
        {
            OnPropertyChanged(nameof(CacheCleanupInfo));
            RefreshCacheSize();
        }));
    }

    /// <summary>1.0.60：缓存管理里的「上次清理」信息（时间 / 文件数 / 释放量）。</summary>
    public string CacheCleanupInfo => CacheJanitor.LastRunAt is { } time
        ? string.Format(
            Loc.Instance["S.CacheLastClean"],
            time.ToString("HH:mm:ss"),
            CacheJanitor.LastDeletedFiles,
            FormatBytes(CacheJanitor.LastFreedBytes))
        : Loc.Instance["S.CacheLastCleanNever"];

    private static string FormatBytes(long bytes) =>
        bytes >= 1024L * 1024 ? $"{bytes / 1024.0 / 1024.0:0.#} MB" : $"{bytes / 1024.0:0.#} KB";

    public AppSettings Settings => _service.Current;

    public ObservableCollection<ChoiceOption> Sections { get; }
    public ObservableCollection<ChoiceOption> ThemeOptions { get; }
    public ObservableCollection<ChoiceOption> FontOptions { get; }
    public ObservableCollection<ChoiceOption> QualityOptions { get; }
    public ObservableCollection<ChoiceOption> WindowSizeOptions { get; }
    public ObservableCollection<ChoiceOption> CloseOptions { get; }
    public ObservableCollection<AccentPreset> AccentOptions { get; }

    public string VersionText => AppInfo.Version;
    public string RuntimeText => AppInfo.RuntimeDescription;
    public string InstallPath => AppInfo.InstallDirectory;
    public string RepositoryUrl => AppInfo.RepositoryUrl;
    public string AccountName => IsLoggedIn
        ? (string.IsNullOrWhiteSpace(Settings.Nickname) ? Loc.Instance.TranslateText("已登录") : Settings.Nickname)
        : Loc.Instance.TranslateText("未登录");

    public string AccountAvatar => IsLoggedIn && !string.IsNullOrWhiteSpace(Settings.Avatar)
        ? Settings.Avatar
        : "pack://application:,,,/Assets/icon.png";

    public string AccountUid => Loc.Instance.TranslateText(IsLoggedIn ? "已绑定米游社账号" : "扫码登录后同步米游社账号信息");

    public string AccountActionText => IsLoggedIn
        ? Loc.Instance.TranslateText("前往我的主页")
        : Loc.Instance["Mine.Bind"];

    public string DownloadDirectory => string.IsNullOrWhiteSpace(Settings.DownloadPath)
        ? AppInfo.DefaultDownloadDirectory
        : Settings.DownloadPath;

    /// <summary>账号资料在「我的」页登录后会变化，每次进入设置都重新读取。</summary>
    public void RefreshAccount()
    {
        OnPropertyChanged(nameof(IsLoggedIn));
        OnPropertyChanged(nameof(AccountName));
        OnPropertyChanged(nameof(AccountAvatar));
        OnPropertyChanged(nameof(AccountUid));
        OnPropertyChanged(nameof(AccountActionText));
    }

    /// <summary>供右侧目录点击时同步选中态。</summary>
    public void SelectSectionByKey(string key)
    {
        var option = Sections.FirstOrDefault(s => s.Key == key);
        if (option is null) return;
        IsSelected(Sections, option.Key);
        SelectedSection = option.Key;
    }
    public string AppName => AppInfo.Name;
    public string AppDataDirectory => AppInfo.DataDirectory;
    public string ChangelogText => BuildBriefChangelog(Loc.Instance["S.Changelog.Body"]);

    private static string LatestChangelogEntry => Loc.Instance.Language switch
    {
        "zh-TW" =>
            @"1.1.20 · 更新：啟動頁左上角 MikoMiko 標誌右側新增遊戲圖示條（只在「啟動」頁面顯示），只放已定位的遊戲，點擊圖示直接切到該遊戲的啟動頁，當前遊戲以淡藍色圓角描邊外框（#4EA4DD 約 40% 不透明度，外框與圖示之間留幾像素暗底間隔）加圖示下方米藍短橫線表示，所有圖示統一大小、當前遊戲不再放大，滑鼠左鍵長按圖示即可進入拖動排序（拖動中圖示放大並半透明，放開後落盤，順序長期記住）；全軟體適配深色模式（底色 #121212、卡片 #1B1B1B / #1E1E1E、文字 #E6E6E6 / #A0A0A0、點綴 #4EA4DD），逐頁覆蓋首頁、貼文閱讀與留言、啟動頁與預約頁、影片頁與留言區、追番/影視（首頁、我的收藏、自訂規則、播放頁、選集下載彈窗）、我的、每日任務、抽卡紀錄、設定與全部彈窗 / 輕提示，切換後立即生效並記住選擇，淺色主題逐頁複核無回退，不再出現黑字黑底、白底白字或殘留淺色卡片；每日任務「積分兌換」更名為「米遊幣兌換」，三張任務卡片與輸出日誌的數值改為緊跟各自左側標題、同一基線居中對齊，不再高低錯位；設定頁「訪問專案主頁」「開發者首頁」按鈕右側新增淡色小字「MikoMiko・米哈遊玩家的小窩」；追番/影視播放頁「查詢網站」點「顯示全部」後改為每排 3 個的網格排列，按鈕文字為「關閉展開」；影片頁未登入也能展開留言區瀏覽留言、打開發佈頁瀏覽，僅回覆 / 按讚 / 收藏 / 發佈等寫操作提示「請先登入賬號」；啟動頁「相關內容」打開的閱讀頁頂欄只保留「複製貼文連結」與關閉，去掉「下一條」按鈕；設定頁深色模式逐項補齊分組標題、說明文字、數值、按鈕、連結、下拉 / 單選項與開關標籤的前景色，深色下不再出現黑字黑底；全部遊戲圖示換成新的九枚方形圖示（大別野、崩壞學園2、崩壞3、未定事件簿、原神、絕區零、崩壞：星穹鐵道、星布谷地、崩壞：因緣精靈），啟動頁圖示條、首頁板塊、我的角色管理與抽卡紀錄統一換新，並修復星穹鐵道與絕區零板塊圖示錯配的問題。
1.0.80 · 更新：啟動頁預約遊戲 Varsapura 更名為「雨之城」，預約頁 Logo 換成新的白色「雨之城 VARSAPURA」字標（放在深色底板上，淺色 / 深色主題下都清晰可見）；「追番/影視」選集下載保留站點原始集名（正片、第01話、PV、預告等，未命名才用「第X集」），下載到本機也按原始集名命名；每集後面顯示對應檔案大小（MB，HLS 分片估算會標「約」，取不到顯示「大小未知」）；修復選集下載提示「檔案正由另一進程使用」而全部失敗的問題——下載改為先寫入 .part 暫存檔、關閉句柄後再原子重新命名到目標檔案，同一目標檔案串行寫入，被佔用時自動退避重試，仍失敗給出中文可讀提示；啟動頁「相關內容」去掉「軟體內打開」字樣，點擊後直接在軟體內以貼文閱讀器樣式顯示（標題＋正文＋圖片），解析失敗才降級為軟體內網頁；閱讀器頂欄新增「下一條」，按 活動 → 公告 → 資訊 的順序循環切換、到底自動回到第一條。
1.0.60 · 更新：每日任務「積分兌換」改為右側滑出的抽屜面板——寬度剛好放下行動端兌換頁（460px 內容列），帶滑入 / 滑出動畫與淺藍白圓角懸浮卡片樣式，抽屜頂部提示「請前往米遊社積分中心兌換」，內容支援滑鼠滾輪上下滑動、也可按住滑鼠右鍵拖動頁面，點抽屜外部或右上角 ✕（含 Esc）即可關閉；確認類彈窗仍停用點外部關閉。另：設定裡的快取管理改為執行期間每 10 分鐘自動清理一次快取（含影片 / 網頁 / 圖片快取與暫存檔），並顯示上次清理時間、刪除檔數與釋放空間。
1.0.50 · 更新：設定「啟動選項」新增「啟動時預設進入首頁的追番/影視板塊」，支援持久化並與其他啟動選項互斥；快取管理改為執行期間每 10 分鐘自動清理一次過期快取檔案；抽卡紀錄星布谷地頁面左上角標題改為「喚舟紀錄」；設定「應用資訊」版本只顯示版本號，不再附帶「正式版」；每日任務在「新增帳號」與「重新整理」之間新增「積分兌換」按鈕，點擊在軟體內開啟米遊幣兌換中心，並以行動端視口置中排版、適配淺色 / 深色主題。
1.0.00 正式版 · MikoMiko 結束 0.1.x 測試，發布首個正式版。主要功能：首頁（推薦 / 板塊 / 網頁 / 追番·影視四頁籤、四欄貼文流下滑載入）、影片（整屏刷影片、清晰度、下載與全螢幕、按讚 / 留言 / 收藏 / 分享，狀態與米遊社官方同步）、追蹤動態、抽卡紀錄（多遊戲彙總、卡池概覽、UP 標記、保底進度、出貨分析與 CSV 匯出）、每日任務（簽到、米遊幣任務、軟體內極驗驗證與多帳號）、我的（手機號驗證登入與掃碼登入、角色管理、我的發布 / 留言 / 合集 / 收藏）、上傳發布、啟動器（多遊戲切換、官方桌布、原生預下載與自選語音包、遊戲取得 / 更新 / 預下載斷點續傳與分塊校驗、開始遊戲 / DX12 切換）、追番 / 影視獨立模組（29 個資料源、13 個分類、352 條內建片單、同一作品去重、無限滾動、自動查詢可播站點、播放頁排版重做、收藏與選集下載、B 站彈幕同步與右下角彈幕開關、Anime4K 超分）、應用內更新（多線路並發測速下載、斷點續傳與校驗）、十套主題色與淺色 / 深色主題；主要修復：登入輸入框文字不可見、啟動器斷點續傳未真正續傳、更新檢查偵測不到新版本、影片頁按讚 / 收藏狀態不同步、追蹤頁貼文標題缺失、追番 / 影視播放失敗提示與查詢網站錯亂、彈幕不顯示等；統一淺藍白彈窗樣式，確認類彈窗停用點外部與 Esc 關閉；設定頁應用資訊 / 免責說明 / 開源說明文案統一為單人稱「我」。
0.1.99 · 更新：「追番/影视」播放页排版重做——左侧播放器与右侧 420px 信息区比例协调，海报、标题、简介、查询网站、播放线路、选集、下载面板与评论区依次对齐；「收藏」「下载」按钮加宽等高、图标与文字居中，「下载」在右；「查询网站」改为默认两排 + 可拖动横向滑块，点「显示全部」展开全部站点、再点「关闭展开」收回两排；播放页右上角去掉「网页播放」外链按钮；选集下载弹窗去掉压暗遮罩（背景原样显示），新增「更改下载位置」按钮并显示当前下载位置，与设置页「下载位置」同步，点空白处与 Esc 不再关闭，只能点「取消」或右上角 ✕；设置页「卸载应用」确认弹窗等全部确认类弹窗同样禁用点外部关闭，遮罩改为浅蓝白；追番/影视打开视频后自动同步弹幕：B 站官方与第三方源按片名匹配 B 站番剧/影视后拉取该集弹幕（protobuf 分段接口，回退 XML），按时间轴滚动渲染在画面上，右下角新增浅蓝白弹幕开关可随时开/关并记住状态，无弹幕的源开关照常显示且不报错；优化设置页「应用信息」「免责说明」「开源说明」三处文案，统一用「我」的单人称、去掉重复与多余空行。
0.1.98 · 更新：啟動器遊戲下載 / 預下載 / 更新斷點續傳真正修好——未完成任務的安裝目錄、版本、語言、累計進度與每個分塊已寫長度即時寫入 download-state（每個分塊寫完立即落盤），退出或強制結束行程後重新進入啟動頁主按鈕直接顯示「繼續安裝 x.x%」，點「取得遊戲」預設沿用上次的自訂安裝目錄並提示「偵測到上次未完成的下載：已下載 X / Y」，按清單逐塊校驗 .miNest.part（分塊 MD5），已完整的檔案與分塊全部跳過不重下，只補未完成與損壞的分塊，整檔 MD5 不符時只重下壞塊而不刪檔重來；取消 / 異常不再把已替換好的新檔案回滾，已完成檔案保留；「追番/影視」去掉紅色 ✕ 與「暫無可用資源」提示，無資源站點不再顯示；播放頁「查詢網站」列表改為橫向捲動兩排顯示（保留顯示全部 / 關閉展開）；「猜你喜歡」與「查看全部」列表改為滑到底自動分頁載入（去重候選池、每批 14 條）；播放頁「收藏」按鈕（原「追番」）右側新增「下載」按鈕：彈窗按集勾選、支援全選 / 取消全選，確認後按設定「下載位置」儲存到 <下載位置>\<劇名>\ 資料夾，檔案按集數命名「第一集」「第二集」…（HLS 合併為 .ts，直鏈保留 .mp4 等實際副檔名），已有完整檔案時提示覆蓋 / 跳過 / 取消，支援 .part 斷點續傳、單集取消、下載進度面板，完成 / 失敗為淺藍白輕提示並校驗檔案有效性；「我的追番」按鈕文字（左上角）改為「我的收藏」，頁內標題「我的收藏」、空態「還沒有收藏作品」、引導語「開啟任意作品，在播放頁點擊「收藏」就會同步到這裡」與排序項「最多收藏」同步改為收藏語意（板塊名「追番/影視」不變）；設定頁卸載確認彈窗只保留標題「卸載應用」與「你真的要卸载MikoMiko吗？大哭.JPG」且不可拖動；「我的」未登入頁頂部新增「優先推薦使用掃碼登入」淺藍白提示條；優化設定頁「應用資訊」「免責說明」「開源說明」三處文案。
0.1.97 · 更新：影片頁點讚、收藏、留言、分享、關注成功不再彈出「已同步到米遊社帳號」等文字提示，只做圖示狀態變化，僅未登入點擊時才提示「請先登入賬號」；點讚 / 收藏狀態與官方米遊社真實同步：進入或切換影片、操作後按官方 getPostFull 的 self_operation 與 stat 以伺服器為準校正圖示與計數，收藏 / 取消收藏都呼叫官方 collectPost（is_cancel）；「關注」頁貼文卡片恢復顯示標題——有標題的貼文在正文上方粗體顯示標題、正文緊隨其後層次清晰，無標題的只顯示正文，首頁 / 使用者主頁 / 我的發佈等貼文流保持標題 + 作者一致；「我的」頁面右下角新增與首頁同款的刷新、回到頂部兩個懸浮圓鈕（淺藍白風格，僅內容可捲動時顯示，刷新會重新拉取我的頁資料與狀態並回到頂部）；追番/影視預設規則只保留 16 條實測可用項（13 條 MacCMS + 櫻花TV、電影先生、漫漫看；櫻花動漫、PIDEC、南瓜電影、七貓視頻、麻花影視已移除，舊版殘留也會被過濾），自建自訂規則完整保留；資料源去掉「優質資源」，模組更新到 1.8.0（29 個資料源、352 條內建片單）；播放頁「查詢網站」開啟影片後自動並發查詢所有網站，有同一資源的站點前打藍色 ✓，沒有資源的保持紅色 ✕（帶「正在查詢 x/y…」進度），預設只顯示兩排並可用滑桿查看其餘，點「顯示全部」展開（按鈕變「關閉展開」，再點收回）；追番/影視向下捲動時「我的追番」「搜尋框」「自訂規則」「卸載追番/影視」四個按鈕改為疊圖（overlay）固定在頂部，捲動前後位置不變，只有下方插畫與內容捲動；追番/影視點開作品先顯示不攔截點擊的「正在載入…」浮層，單一資料源失敗自動換下一個資料源重試（單源 10 秒、總計 30 秒逾時），全部失敗才彈出「暫無可用資源」輕氣泡（非模態、無按鈕、約 2.8 秒自動消失）；「猜你喜歡」、片庫、搜尋與分類列表按正規化標題去重，不同連結的同一部作品只顯示一張卡片（「第二季 / 第2季 / S2」等寫法合併，不同季不合併）；啟動器遊戲下載 / 預下載 / 更新支援斷點續傳：下載進度與已完成檔案清單寫入資料目錄 download-state 狀態檔，退出或卡死重啟後重新進入自動校驗本地檔案並從斷點繼續，已完成且校驗通過的檔案跳過不重下，未完成的按 Range 續傳，損壞 / 不完整的自動重下，校驗與恢復過程在啟動頁 / 預下載面板顯示「正在校驗…」提示，進度、已下載大小與速度按恢復後的累計進度顯示；播放頁右側「選集」取消自身捲動與高度限制，集數全部展開直接顯示，整塊右側資訊面板仍可用滑鼠滾輪上下捲；取消安裝不再清理已下載檔案，開始遊戲 / 獲取遊戲 / 更新遊戲 / 預下載共用同一套斷點續傳機制；全域彈窗統一為淺藍白圓角樣式（✕ / Esc / 點遮罩都可關閉，主次按鈕、圖示與字號統一），長標題與長正文自動換行、可捲動，不再被裁切，純提示類改為非模態輕提醒（約 2.6 秒自動淡出、不攔截操作），只有確認 / 輸入類才用模態彈窗；首頁、關注、我的、貼文閱讀、追番/影視右下角的懸浮按鈕統一換成新圖示（重新整理、置頂、留言區），貼文閱讀頁為重新整理 / 置頂 / 留言區三鈕，沒有留言區的頁面不顯示留言圖示；單實例視窗啟用：軟體已在執行時再次點擊桌面圖示 / 捷徑 / exe 不再開新實例，而是把已執行的主視窗還原並置前（最小化到工作列、關閉後最小化到系統匣的隱藏狀態都能恢復），新處理程序隨即結束。
0.1.96 · 更新：每日任務修復手機號登入帳號社區打卡報 stoken 錯誤的問題——實測官方社區打卡介面只認 stoken，簡訊/網頁登入態僅含 ltoken 與 cookie_token 且網頁態無法換取 stoken；現改為明確提示「請到「賬號」頁用米遊社掃碼登入，或補充含 stoken 的完整 Cookie」，不再誤報登入失效或中斷任務，遊戲簽到與瀏覽、點讚、分享照常執行；追番/影視頁面改版：頂部按鈕疊在插畫上，整頁共用一個捲動區，向上滑動時插畫與頂欄一起滾出；自訂規則彈窗可捲動不截斷、✕ 關閉按鈕清晰可見並支援 Esc 關閉、輸入框文字顯示完整；「我的追番」空狀態加返回按鈕；卸載新增確認框與「正在卸載」進度彈窗；內建預設規則擴充為 21 條並逐條實測（13 條可用 MacCMS 採集介面 + 櫻花TV、電影先生、漫漫看可用站點源；櫻花動漫、PIDEC、南瓜電影、七貓視頻、麻花影視實測不可用，在列表中標紅 ✕ 並註明原因、不接入聚合不偽造）；電影先生適配新模板解析（player_aaaa 直鏈 m3u8）；預設規則可在自訂規則面板啟停 / 編輯 / 刪除 / 恢復預設；影片頁右側點讚、評論、收藏、分享換用新透明底圖示（預設白、啟用米藍填充）；右側評論 / 簡介資訊面板支援滑鼠滾輪上下捲動；未登入點擊點讚、評論、收藏、分享等互動按鈕統一彈出淺藍白輕提示「請先登入賬號」並自動消失；軟體啟動後自動載入首頁首批貼文流與追番/影視「猜你喜歡」，無需手動重新整理，失敗可重試不卡死。
0.1.95 · 更新：追番/影視參考 LibreTV 擴充可播放資源——資料源從 15 個增至 30 個（新增非凡、暴風、索尼、新浪、極速、茅台、電影天堂、百度、優酷、優質、如意、豪華、閃電、速播、光速 15 個 MacCMS 公開採集介面，共 24 個採集源 + 6 個站點解析源）；內建片單由 128 條擴充到 380 條，每條都先取線路再真實請求視頻流（m3u8 需回傳 #EXTM3U、mp4 需 200/206），實測能播才收錄，涵蓋國漫 36、日漫 36、歐美動漫 12、中國港澳台動漫 8、其他動漫 7、動漫電影 16、電影 80、電視劇 96、紀錄片 24、綜藝 28、短劇 25、漫劇 12；查詢結果裡沒有資源或實測播不了的條目統一顯示醒目的紅色 ✕（列表、搜尋、詳情與播放線路/網站列表都生效），播放頁線路會自動後台探測並標出不可用線路；舊版已安裝的 1.6.0 模組在軟體升級後自動換成新模組包；追番/影視首頁整體優化佈局；首頁「猜你喜歡」上方新增「推薦」區，按順序展示 7 條 B 站視頻（人偶學園、女武神的餐桌、女武神的餐桌 第二季、黃金庭院：冬日裡的新年願望、旅途危機！聖芙蕾雅號特別事件、《原神》長期項目啟動·概念PV、《崩壞：星穹鐵道》原創動畫•概念PV——「死於午後」），點擊直接進入軟體內播放；「我的」未登入頁改為左右兩欄（左：手機號驗證登入 + Cookie 備用登入，右：掃碼登入），統一淺藍白 #4EA4DD 風格，徹底修復手機號、驗證碼等輸入框看不到已輸入內容的問題（InputBox 模板重複疊加內邊距導致文字被裁切），登入區與「添加賬號」視窗精簡多餘說明文案，iPhone下載 / Android下載按鈕換用新圖示並去掉所有附加說明文字；每日任務簽到與米遊社打卡觸發極驗圖形驗證時彈出軟體內驗證視窗，由使用者手動完成後自動繼續。
0.1.94 · 更新：手機號驗證登入的簡訊發送成功提示改為顯示掩碼手機號（如 151****0278），介面不再出現完整手機號碼；登入成功後自動清空手機號與驗證碼輸入框，不保留完整號碼。
0.1.93 · 更新：修復手機號驗證登入一直收不到簡訊驗證碼的問題——米哈遊風控回傳 -3101（請求頻繁）並附帶 x-rpc-aigis 時，點「取得驗證碼」現在會自動彈出軟體內極驗 WebView2 驗證視窗（淺藍白主題、右上角可關閉）；使用者手動完成滑塊或點選圖形驗證後，自動把驗證結果按官網 login-platform 的 aigis 流程隨請求提交並重新傳送簡訊驗證碼，傳送成功即開始 60 秒倒數計時；傳送失敗時明確區分「觸發米哈遊風控驗證」與「網路錯誤」，網路錯誤會提示檢查網路連線後重試，風控驗證視窗關閉則提示已取消、驗證碼沒有發出。
0.1.92 · 更新：首頁「追番/影視」內容大幅擴充——新增無盡、魔都、最大、紅牛、金鷹、360、虎牙、牛牛、量子九個 MacCMS 公開採集介面（與 LibreTV 同類資料源），連同既有的櫻花動漫、櫻花TV、電影先生、漫漫看、嗶哩嗶哩等站點共 15 個資料源，已失效的 PIDEC、南瓜電影、七貓視頻、麻花影視下架；內建片單由 14 部擴充到 128 部，涵蓋國漫、日漫、歐美動漫、動漫電影、電影、電視劇、短劇、漫劇、紀錄片、綜藝十個分類並分佈在全部九個採集源上，逐條校驗可解析出播放直鏈；片庫分類擴充到 13 個，側欄「國產/日韓/歐美/動畫/港台/海外/今日更新/熱榜/紀錄片」與類型、地區、風格、排序篩選改為真正按資料過濾；MacCMS 來源支援多線路切換與逐集選集，線路代號自動顯示為無盡線路、量子線路等中文名；追番播放器（含站內播放器與內嵌網頁播放器）由深色改為 MikoMiko 淺藍白配色，白/淺藍底、#4EA4DD 主色按鈕與圓角卡片，控制欄、選集、載入態與字幕同步適配；下載頁、按鈕提示、空狀態、搜尋無結果與下載失敗等文案恢復正常寫法；「我的」頁面新增「手機號驗證登入」：輸入米遊社綁定手機號、取得官方簡訊驗證碼（附倒數計時）後即可登入並存為當前帳號，與掃碼登入及既有帳號列表、切換帳號共用同一套體系，登入後正常同步頭像暱稱與資料；掃碼登入介面新增「手機沒有米遊社？」提示與「iPhone下載」「Android下載」兩個按鈕，滑鼠停駐時在按鈕下方浮出對應下載二維碼，移開即隱藏；首頁、下載頁、搜尋、設定等介面殘留的裝飾符號統一改為普通文字。
0.1.91 · 更新：首頁「追番/影視」改為可選下載/卸載的獨立模組——原有 7 條 B 站連結/番劇卡片全部移除，板塊預設處於未下載狀態，點一下頁籤進入專門的下載頁（白髮少女趴在藍色大按鈕上的「下載 追番/影視 ⬇」），點擊後按兩張參考圖切換到「正在下載 追番/影視」睡覺進度頁，進度條、百分比與解壓階段都是真實的；下載完成後進入模組內容頁（片庫、搜尋、我的追番、站內播放），右上角「卸載追番/影視」帶確認框，卸載後回到下載頁且不影響軟體本體；模組包（manifest 資料源設定 + rules 規則源 + catalog 內建片單 + covers 自繪封面，參考 LibreTV 與 Kazumi 的資源組織方式）優先從當前版本 Release 直接下載，失敗自動回退到隨包附帶的本機模組包並可重試；已下載狀態持久化在應用資料目錄 modules\anime，斷網或失敗會給出提示並可再次點擊重試。
0.1.90 · 更新：影片頁操作欄圖示按參考圖核對統一為點讚、留言、收藏、分享（發布頁），留言圖示與收藏、分享統一為 15×15 透明底描邊，點讚與收藏啟用態為 #4EA4DD 藍色填充；啟動頁左側「切換壁紙」控制條整體上移、遊戲 logo 右移，不再遮擋「相關內容」入口；崩壞3「抽卡紀錄」卡池由 8 個精簡為家園、擴充角色、精準、裝備、人偶 5 個主要補給池，進階補給併入擴充角色補給、擴充裝備補給併入精準補給，活動補給等其餘紀錄歸入「其他祈願」，統計與保底計算同步適配。
0.1.89 · 更新：修復檢查更新偵測不到測試版的問題——原本只請求 GitHub /releases/latest，該接口不含預發布版本，0.1.87/0.1.88 被過濾，舊版一直顯示已是最新；改取 /releases 列表，跳過草稿後在含預發布的版本中按版本號取最新，網頁兜底同樣解析列表頁標籤鏈接；版本號解析去掉預發布與構建後綴，數值比較更穩健。
0.1.88 · 更新：修復用戶主頁關注狀態與官方不同步的問題——官方資料接口不返回關注標記，改為用「我的關注列表」比對 uid 判定，已關注用戶正確顯示「已關注」；修復「更新遊戲」面板卡在 0.00%、下載/更新均顯示 0B/0B 而不拉取資源的問題：預取計畫為空時不再複用，實時重新校驗本地檔案，計畫就緒後立即帶出下載與安裝總量，空增量直接收尾不再進入空轉安裝循環；更新已有遊戲時保留原有渠道、子渠道與 cps，不被覆寫成預設官服配置；影片頁操作欄圖示順序按參考圖調整為點讚、評論、收藏、分享，評論與分享保持輪廓圖示。
0.1.87 · 更新：修復影片頁評論眼睛圖示描邊取值解析失敗導致整頁刷不出來的問題；修復貼文頁同樣的圖示解析失敗導致打不開的問題；更新跳過判定收緊，清單缺少 MD5 時不再只憑檔案大小猜測式跳過，缺失或校驗不一致的檔案都會正常下載寫入；啟動頁刷新更新狀態時預取並快取更新清單，點「更新遊戲」即可立即進入下載，快取綁定清單版本號並帶 10 分鐘失效時間；修復追番 B 站封面因 Referer 被 403 攔截而空白的問題，季節接口失敗時回退從 md 頁面解析封面；評論區按讚/點踩圖示補回等比縮放不再被裁切，五組互動圖示按參考圖重繪為圓潤輪廓；樓中樓子回覆也各自補齊按讚/點踩按鈕、計數與激活態；「已複製連結」提示顯示在複製按鈕旁，1 秒後自動消失；進入首頁後背景靜默刷新一次最新內容，無需手動重新整理且不重複刷屏；啟動加載圖容器圓角加大。
0.1.86 · 更新：修復啟動頁偵測到官方預下載資源卻提示找不到預下載資源的問題，分支與清單口徑對齊並在清單為空時退回增量塊計畫；修復點「更新遊戲」時需下載/更新容量異常顯示成 150 多 G 的問題，更新只統計缺失或校驗不一致的檔案，已就緒檔案不再計入總量；貼文與影片的按讚、點踩、留言、收藏、分享圖示統一換成新版描邊向量圖示，按讚、點踩、收藏點擊後變為藍色填色；貼文右上角「在瀏覽器中開啟」改為「複製貼文連結」，點擊直接複製連結並提示「已複製連結」；預約遊戲 Varsapura 文案由「第三方·介紹」改為「未上線·介紹」；首頁「追番/影視」替換為人偶學園、女武神的餐桌第一/二季、黃金庭院：冬日裡的新年願望、旅途危機！聖芙蕾雅號特別事件、原神長期項目概念PV、星穹鐵道「死於午後」概念PV 共 7 條 B 站連結。\n0.1.85 · 更新：修復「我的發布」只顯示原神版塊貼文、其他版塊發布內容不顯示的問題；啟動頁「全部遊戲」與「我的」角色管理中的遊戲排序改為按住滑鼠左鍵拖動並配合 ↑ ↓ 按鈕調整，拖動時按住的那一項有放大浮起動畫，排序會記住不被軟體自動改寫；視頻頁評論區改為不透明純白背景，樓中樓回覆補齊頭像並可點擊頭像進入該用戶主頁，取消點擊評論文字直接回覆，改為可選中文字後複製。\n0.1.84 · 更新：關注頁去掉頂部「該板塊內容缺失，正在優化中~」與用戶名下的「X 條動態」文字，左側關注用戶按最新發佈時間排序，有新內容即置頂；關注頁動態底部不再顯示收藏、分享、點讚等按鈕；啟動頁「全部遊戲」與「我的」角色管理中的遊戲排序改為滑鼠右鍵拖動，並記住排序；視頻頁評論區改為白底；修復首頁與關注頁點讚提示「同步失敗」的問題。\n0.1.83 · 更新：機構認證帳號名前的 V 改為紫色，個人認證仍為粉色；用戶主頁補上星布谷地遊戲圖標，並去掉與藍色認證標籤重複的「官方認證：」等文字標籤；每日任務新增星布谷地簽到，「一鍵執行所有帳號」後簽到卡片即時刷新；預約頁修復源初之結與 Varsapura 圖片不顯示；關注頁改為每人先顯示最新 5 條、下滑自動續載，並每小時後台同步。\n0.1.82 · 更新：「我的」角色管理中星布谷地游戏图标改为官方星布谷地图标，修复该图标因资源路径错误而显示空白的问题。\n0.1.81 · 更新：軟體更新改為整頁插畫下載進度頁，文字顯示「正在下載安裝包」；重寫安裝包下載器，自動選最快線路、分段併發下載並支援斷點續傳，修復網速正常時下載仍很慢的問題。\n0.1.80 · 更新：首頁板塊與上傳發布頁互換「崩壞：星穹鐵道」「絕區零」遊戲圖示；啟動頁偵測到遊戲新版本時主按鈕改為「更新遊戲」，可直接在軟體內完成增量更新；「我的」角色管理預設四款遊戲一排，可在左側小設定切回三款，並補上星布谷地圖示與角色識別，遊戲上線後自動展示。\n0.1.79 · 更新：修復點擊「檢查更新」在 GitHub API 限流或網路異常時誤顯示「目前已是最新版本」的問題，檢查失敗會明確提示；API 不可用時自動改用 GitHub Release 頁面判斷最新版本，避免再次漏掉更新。\n0.1.78 · 更新：軟體更新進度頁統一為白髮少女與 MikoMiko 淺藍白整頁插畫，狀態文字由「正在安裝」改為「正在更新」，進度條與百分比按圖稿對齊；乾淨安裝仍顯示「正在安裝」。",
        "en-US" =>
            @"1.1.20 · Update: a game icon strip now sits to the right of the MikoMiko wordmark on the Launch page only — it lists only located games, clicking an icon switches to that game's launch page, every icon keeps the same size and the current game is no longer enlarged — instead it is marked by a soft Miko blue rounded outline (about 40% opacity, with a few pixels of dark gap from the icon) plus a Miko blue underline, and holding the left mouse button on an icon starts drag-to-reorder (the held icon scales up and turns semi-transparent, and the order is saved and remembered when you let go). The whole app now supports a dark theme (background #121212, cards #1B1B1B / #1E1E1E, text #E6E6E6 / #A0A0A0, accent #4EA4DD) covering the Home feed, post reader and comments, launch and reservation pages, video page and comments, Anime/Films (home, favourites, custom rules, player, episode download dialog), Mine, Daily tasks, Gacha history, Settings and every dialog / toast; switching applies instantly and is remembered, and the light theme was rechecked page by page with no regressions (no black text on dark, no white text on white, no leftover light cards). Daily tasks renames the Points store to 米游币兑换 and keeps each number right next to its own label on the same baseline in the three task cards and the output log instead of stacking them out of line. Settings now shows the dim caption MikoMiko・米哈游玩家的小窝 to the right of the project home page and developer home page buttons. In the Anime/Films player, expanding 查询网站 now lays the sites out three per row with the button reading 关闭展开; the video page now lets signed-out users expand the comment panel and read comments and open the publish page, and only write actions (reply, like, favourite, publish) ask you to sign in first; the reader opened from the launch page 相关内容 cards keeps only Copy post link and close in its top bar, with the 下一条 button removed; the dark theme fills in the foreground of section titles, captions, numbers, buttons, links, drop-downs / radios and toggle labels throughout Settings, so no black-on-dark text is left. All game icons switch to the new set of nine square icons (大别野, 崩坏学园2, 崩坏3, 未定事件簿, 原神, 绝区零, 崩坏：星穹铁道, 星布谷地, 崩坏：因缘精灵) across the launch strip, forum tabs, Mine character cards and gacha history, fixing the swapped 星穹铁道 / 绝区零 forum icons.
1.0.80 · Update: the launch-page reservation title Varsapura is renamed 雨之城 with the new white 雨之城 VARSAPURA wordmark on the reservation page (set on a dark plate so it stays readable in both light and dark themes); episode downloads in Anime/Films now keep the site's original episode names (正片, 第01话, PV, 预告 …) and only fall back to 第X集 when a name is missing, with local file names following the same rule; each episode now shows its size in MB (HLS sizes are marked as approximate, unknown sizes read 大小未知); fixed every episode download failing with a file-in-use error — downloads now write to a .part temp file, close the handle and then atomically rename onto the target file, writes to the same target are serialised, an occupied file is retried with backoff and a readable Chinese message is shown if it still fails; the launch page 相关内容 cards no longer say 软件内打开 and open inside the app in the post-reader layout (title, body, images), falling back to an in-app web view only when parsing fails, with a 下一条 button that cycles 活动 → 公告 → 资讯 and wraps back to the first item.
1.0.60 · Update: the Daily tasks Points store no longer replaces the whole content area — it now opens a drawer that slides in from the right, sized to fit the mobile redemption page (460px content column), with slide-in / slide-out animation and a pale blue-white rounded floating card; the drawer header reads “请前往米游社积分中心兑换”, the content scrolls with the mouse wheel and can also be dragged with the right mouse button held down, and clicking outside the drawer or the ✕ in the top-right corner (Esc also works) closes it; confirmation dialogs still never close on an outside click. Also: cache management now really clears cache every 10 minutes while the app is running (video / web / image cache and temp files), and shows the last cleanup time, deleted file count and freed space.
1.0.50 · Update: Settings → Startup adds “Open the Home Anime/Films tab on startup”, persisted and mutually exclusive with the other startup choices; cache cleanup now runs every 10 minutes while the app is running; the StarBud Land (星布谷地) gacha page title is now “唤舟记录”; Settings → App info shows only the version number without the “Official” suffix; Daily tasks adds a “Points store” button between Add account and Refresh that opens the Miyoushe coin redemption center in-app with a centered mobile-width layout and light/dark theme support.
1.0.00 Official · MikoMiko graduates from the 0.1.x preview line as the first official release. Highlights: Home (Recommended / Boards / Web / Anime·Films tabs, four-column post feed with infinite scroll), Video (full-screen swipe feed, quality switch, download and full screen, like / comment / favourite / share with state synced to the official Miyoushe account), Following feed, Gacha records (multi-game summary, banner overview, UP marks, pity progress, pull analysis and CSV export), Daily tasks (check-in, Micoin tasks, in-app captcha and multi-account), Mine (phone verification and QR login, character management, my posts / comments / collections / favourites), Upload and publish, Launcher (multi-game switch, official wallpapers, native pre-download with optional voice packs, resumable download / pre-download / update with chunk verification, DX12 launch switch), the optional Anime / Films module (29 sources, 13 categories, 352 built-in titles, duplicate merging, infinite scroll, automatic playable-site lookup, reworked player layout, favourites and episode download, Bilibili danmaku sync with a remembered bottom-right toggle, Anime4K upscaling), in-app updates (multi-route speed test, resumable download and verification), ten accent colours and light / dark themes. Key fixes: invisible text in login inputs, resumable download not actually resuming, update check missing new versions, video like / favourite state not synced, missing post titles in Following, broken player error and query-site states in Anime / Films, danmaku not showing, and more. All dialogs share the pale blue-white style, confirmation dialogs no longer close on outside click or Esc, and the App info / Disclaimer / Open source texts in Settings now use first-person singular only.
0.1.99 · Update: the Anime/Films player layout is reworked — the player on the left and the 420px info column on the right are now balanced, with poster, title, synopsis, query sites, lines, episodes, download panel and comments aligned in order; the Favourite and Download buttons are wider, equal in height, with icon and label centred and Download on the right; Query sites shows two rows by default with a draggable horizontal slider, Show all expands every site and Collapse folds them back to two rows; the top-right Web playback link is removed from the player; the episode download dialog drops the darkening mask (the background shows as is), adds a Change download location button showing the current download location synced with the Settings download location, and no longer closes on backdrop click or Esc — only Cancel or the top-right ✕; the uninstall confirmation dialog in Settings and every other confirmation dialog also ignore outside clicks and use a pale blue-and-white mask; opening a video in Anime/Films now syncs danmaku: Bilibili official and third-party sources matched to Bilibili by title fetch the episode's danmaku (protobuf segment API with XML fallback) and scroll it along the timeline over the picture, with a pale blue-and-white danmaku toggle at the bottom right that switches on or off and remembers its state, while sources without danmaku keep the toggle visible without errors; the App info, Disclaimer and Open source texts in Settings are polished to first-person singular I, with duplicates and extra blank lines removed.
0.1.98 · Update: game download, pre-download and update resume in the launcher is now truly fixed — the install folder, version, language and cumulative progress of unfinished tasks are written to download-state in real time (each chunk is flushed and persisted as soon as it is written); after exiting or force-ending the process, the launch page main button shows Resume install x.x% straight away, Get game reuses the previous custom install folder by default and notes that an unfinished download was found (downloaded X / Y), and .miNest.part is verified chunk by chunk against the manifest (per-chunk MD5) so finished files and chunks are skipped and only unfinished or corrupted chunks are fetched, with a whole-file MD5 mismatch re-fetching only the bad chunk instead of deleting the file; cancelling or failing no longer rolls back already-replaced files; Anime/Films removes the red ✕ and No resources available notices and hides sites without resources; the Query sites list in the player scrolls horizontally in two rows with Show all / Collapse kept; Guess You Like and View all load more pages automatically near the bottom (deduplicated pool, 14 per batch); a Download button is added to the right of the Favourite button (formerly Follow) in the player: the dialog lets you tick episodes with Select all / Clear, downloads go to <download location>\<show name>\ named 第X集 with the real extension (HLS merged into .ts), existing complete files prompt Overwrite / Skip / Cancel, with .part resume, per-episode cancel, a progress panel, pale blue-and-white completion / failure toasts and file validation; the My follows button at the top left is renamed My favourites with its page title, empty state and sort option switched to favourite wording (the section name Anime/Films stays); the uninstall confirmation dialog in Settings keeps only the title Uninstall app and the text 你真的要卸载MikoMiko吗？大哭.JPG and cannot be dragged; the signed-out Mine page gains a pale blue-and-white banner saying 优先推荐使用扫码登录 at the top; the App info, Disclaimer and Open source texts in Settings are polished.
0.1.97 · Update: liking, favouriting, commenting, sharing and following on the video page no longer shows a synced-to-account style message on success — only the icon state changes — and only a signed-out tap shows Please sign in first; like and favourite state now truly syncs with the official Miyoushe account: on entering or switching videos and after each action, the icon and counts are corrected from the server via getPostFull self_operation and stat, and both favourite and unfavourite call the official collectPost with is_cancel; Following post cards show titles again — posts with a title show it bold above the body with clear hierarchy, untitled posts show only the body, and Home, user profiles and My posts keep the same title + author layout; the Mine page gains the same floating Refresh and Back-to-top round buttons as Home at the bottom right (pale blue-and-white, shown only when the content is scrollable; Refresh reloads the Mine data and state and scrolls back to the top); Anime/Films default rules keep only the 16 tested working entries (13 MacCMS feeds plus Sakura TV, Movie Sir and Manmankan; Sakura Anime, PIDEC, Pumpkin Cinema, Qimao Video and Mahua are removed and leftovers from older installs are filtered out) while custom rules are kept intact; the Yzzy (Premium Resources) source is removed and the module updates to 1.8.0 with 29 sources and 352 built-in titles; the Query sites list in the player now automatically queries every site after a video opens, marking sites that have the same resource with a blue ✓ and keeping a red ✕ for those without one with a querying x/y progress, shows only two rows by default with a draggable slider for the rest, and Show all expands the list (the button becomes Collapse and tapping again folds it back); scrolling down Anime/Films keeps My follows, Search, Custom rules and Uninstall pinned at the top as an overlay (their position does not change while scrolling; only the illustration and content below scroll); opening a work in Anime/Films first shows a non-blocking Loading overlay, retries automatically on the next source when one fails (10 s per source, 30 s overall), and only when every source fails shows a No resources available light bubble (non-modal, no buttons, fades out after about 2.8 s); Guess You Like, the library, search and category lists deduplicate by normalised title so one work with different links shows a single card (Season 2, 第2季 and S2 spellings merge, different seasons stay separate); the launcher game download, pre-download and update now support resume: progress and the completed-file list are written to a download-state file in the data folder, and after exiting or a crash the next run verifies local files and continues from the breakpoint, skipping completed files that pass verification, resuming unfinished ones with Range, re-downloading corrupt or incomplete ones, showing a pale blue Verifying hint on the launch page and pre-download panel, with progress, downloaded size and speed reflecting the cumulative restored progress; the Episodes list on the right of the player drops its own scrolling and height cap so every episode is shown expanded, while the whole right-hand info panel still scrolls with the mouse wheel; cancelling an install no longer wipes downloaded files, and Start game, Get game, Update game and pre-download all share the same resume mechanism; every dialog now shares one pale blue-and-white rounded style (closable via ✕, Esc or clicking the dimmed backdrop, with unified primary/secondary buttons, icons and type sizes), long titles and long bodies wrap and scroll instead of being clipped, plain notices became non-modal light toasts (fade out after about 2.6 s and never block interaction) while only confirmations and inputs stay modal; the floating buttons at the bottom right of Home, Following, Mine, the post reader and Anime/Films now use the new icons (Refresh, Back to top, Comments); the reader has three buttons — Refresh, Back to top and Comments — and pages without a comment section show no Comments icon; single-instance activation: launching the app again from the desktop icon, shortcut or exe while it is already running no longer opens a second instance — it restores the running main window and brings it to the front (both from minimised and from the hidden-to-tray state) and the new process exits right away.
0.1.96 · Update: fixed the community check-in on mobile-verified accounts failing with an stoken error — the official check-in endpoint only accepts stoken, while SMS/web login carries only ltoken and cookie_token and cannot be exchanged for stoken on the web side; it now shows a clear notice asking you to sign in by scanning with the Miyoushe app on the Account page or add a full cookie that includes stoken, instead of falsely reporting an expired login or aborting the run, and game check-ins plus browse, like and share tasks keep working; the Anime/Films page is reworked: the top bar buttons overlay the hero illustration and the whole page shares one scroll area so the illustration and top bar scroll away together; the custom-rule dialog scrolls without clipping, the ✕ close button is clearly visible and Esc closes it, and text fields show their full content; My Follows gains a Back button in its empty state, and uninstalling now shows a confirmation dialog and an Uninstalling progress modal; the built-in default rules grow to 21, each verified one by one (13 working MacCMS feeds plus the working site sources Sakura TV, Movie Sir and Manmankan; Sakura Anime, PIDEC, Pumpkin Cinema, Qimao Video and Mahua are genuinely unavailable and stay in the list marked with a red ✕ and the reason, excluded from aggregation and never faked); Movie Sir now parses the new template (direct m3u8 from player_aaaa); default rules can be enabled, disabled, edited, deleted and restored from the custom-rule panel; the Like, Comment, Favourite and Share icons on the right of the video page use the new transparent icons (white by default, Miko blue fill when active); the right-side comments / info panel scrolls with the mouse wheel; tapping like, comment, favourite or share while signed out shows a pale blue-and-white toast saying Please sign in first that dismisses itself; on startup the app now loads the first batch of Home posts and the Anime/Films Guess You Like list automatically without a manual refresh, with retry on failure instead of hanging.
0.1.95 · Update: the Anime/Films module follows LibreTV to expand playable resources — sources grow from 15 to 30 (15 new public MacCMS feeds — Feifan, Baofeng, Sony, Xinlang, Jisu, Maotai, Dytt, Baidu, Youku, Yzzy, Ruyi, Haohua, Shandian, Subo and Guangsu — for 24 feeds plus 6 site parsers); the built-in catalog grows from 128 to 380 titles, each one validated by fetching its lines and really requesting the video stream (m3u8 must return #EXTM3U, mp4 must answer 200/206) before it is included, covering 36 Chinese, 36 Japanese, 12 Western, 8 HK/MO/TW and 7 other anime, 16 anime films, 80 movies, 96 series, 24 documentaries, 28 variety shows, 25 short dramas and 12 comic dramas; entries with no resource or an unplayable stream now show a clear red ✕ across lists, search, details and the site/line pickers, and the player probes lines in the background and marks dead ones; an already installed 1.6.0 module is replaced by the new package automatically after the app upgrade; the Anime/Films home layout is polished; a new Recommended section above Guess You Like on the Home page shows seven Bilibili videos in order (Doll Academy, Valkyrie's Dining Table, Valkyrie's Dining Table Season 2, Golden Courtyard: New Year Wishes in Winter, Travel Crisis! Saint Freya Special, the Genshin Impact concept PV and the Honkai: Star Rail Death in the Afternoon concept PV) that open straight into in-app playback; the signed-out Mine page is now a two-column layout (left: mobile verification login and Cookie login, right: QR sign-in) in the same pale blue #4EA4DD style, fixing for good the phone and SMS code fields not showing what you type (the InputBox template was applying padding twice and clipping the text), trimming the extra explanatory captions from the sign-in areas and the Add Account window, and the iPhone Download / Android Download buttons use the new icons with no extra captions or tooltips; when daily check-ins hit a Geetest captcha, an in-app verification window pops up for you to complete manually and the task then continues by itself.
0.1.94 · Update: the SMS sent notice in mobile verification login now shows a masked phone number (like 151****0278) so the full number never appears on screen; the phone and SMS code fields are cleared after a successful sign-in so the full number is not left behind.
0.1.93 · Update: fixed mobile verification login never receiving the SMS code — when Mihoyo's risk control returns -3101 (too frequent) with an x-rpc-aigis header, tapping Get code now automatically opens the in-app Geetest WebView2 verification window (pale blue-and-white theme, close button at the top right); after you manually finish the slider or icon-selection captcha, the result is submitted along with the request following the official login-platform aigis flow and the SMS code is sent again, starting the 60-second countdown on success; failures clearly distinguish a Mihoyo risk-control verification from a network error, the latter asking you to check your connection and retry, and closing the captcha window reports that verification was cancelled and no code was sent.
0.1.92 · Update: the Home Anime/Films section gets a much bigger library — nine public MacCMS feeds (Wujin, Modu, Zuida, Hongniu, Jinying, 360, Huya, Niuniu and Liangzi, the same kind of source LibreTV uses) join the working Sakura Anime, Sakura TV, Movie Sir, Manmankan and Bilibili sites for 15 sources in total, while the dead PIDEC, Pumpkin Cinema, Qimao Video and Mahua entries are removed; the built-in list grows from 14 to 128 titles across Chinese, Japanese, Western and anime-film animation, movies, series, short dramas, comic dramas, documentaries and variety shows, spread across all nine feeds and each verified to resolve a playable stream; the library gains 13 categories, and the sidebar (Chinese, Japanese/Korean, Western, Animation, HK/TW, Overseas, Updated Today, Hot, Documentaries) plus the type, region, genre and sort filters now really filter the data; MacCMS sources support switching between multiple lines and picking any episode, with line codes shown as friendly Chinese names; the anime player, including the embedded web player, switches from a dark shell to MikoMiko's pale blue-and-white theme with #4EA4DD accents and rounded cards across its controls, episode list, loading state and captions; download page, tooltips, empty states, no-result and failure messages are back to plain wording; the Mine page gains Mobile verification login: enter the phone bound to your Miyoushe account, request an official SMS code with a countdown, then sign in and save the account — it shares the same account list, account switching and profile sync as QR sign-in; the QR sign-in area adds a No Miyoushe on your phone? hint with iPhone Download and Android Download buttons that float the matching download QR code below the button on hover and hide it when the pointer leaves; decorative marks left in the Home, download, search and settings wording are replaced with plain text.
0.1.91 · Update: the Home Anime/Films tab is now an optional downloadable and uninstallable module — the previous seven Bilibili links and anime cards are removed, the section starts in the not-downloaded state, and tapping the tab opens a dedicated download page (the silver-haired girl leaning on the big blue Download Anime/Films button); tapping it switches to the sleeping downloading page from the two reference images, with a real progress bar, percentage and extraction stage; once installed the module content page opens (library, search, my follows, in-app playback) and Uninstall Anime/Films in the top-right asks for confirmation, returning to the download page without touching the rest of the app; the module package (manifest sources + rules + built-in catalog + self-drawn covers, following the resource layout of LibreTV and Kazumi) is downloaded directly from the current Release first and falls back to the bundled local package with retry on failure; the installed state persists under the app data folder modules\anime, and network failures show a hint with one-tap retry.
0.1.90 · Update: the video action bar icons are verified against the reference as like, comment, favourite and share (publish page), with comment matched to favourite and share at 15×15 transparent outlined icons and like/favourite filling #4EA4DD blue when active; the wallpaper switcher strip on the left of the launch page moves up and the game logo moves right so they no longer cover the related content entry; the Honkai Impact 3rd gacha pools are trimmed from 8 to the 5 main supplies — Home, Expansion Character, Focused, Equipment and ELF — with Advance rolled into Expansion Character, Expansion Equipment into Focused, and Activity and other records handled by the Other Wishes fallback, keeping totals and pity counters intact.
0.1.89 · Update: fixed the update check missing prerelease builds — it previously queried only GitHub /releases/latest, which excludes prereleases, so 0.1.87/0.1.88 were filtered out and older installs stayed on the latest-version prompt; it now reads the /releases list and picks the highest non-draft version including prereleases, with the web fallback parsing list tag links the same way; version parsing strips prerelease/build suffixes for robust numeric comparison.
0.1.88 · Update: fixed the profile follow state being out of sync with the server — the profile API does not return the follow flag, so it is now resolved by matching the uid against my following list, and followed users correctly show Following; fixed Update game stuck at 0.00% with download/update both showing 0B/0B and no resources fetched: an empty prefetched plan is no longer reused, local files are re-checked on demand, download and install totals are reported as soon as the plan is ready, and an empty delta finishes cleanly instead of entering a spinning empty install loop; updating an existing game now preserves its original channel, sub-channel and cps instead of overwriting them with the default official-server values; the video action bar icon order is aligned to the reference as like, comment, favourite, share, with comment and share kept as outlines.
0.1.87 · Update: fixed the video page failing to render because the comment eyes icon stroke value failed to parse; fixed the post page failing to open from the same icon parse error; the update skip check is now stricter, and files without a manifest MD5 are no longer skipped on size alone, so missing or checksum-mismatched files download and write normally; when the launch page refreshes update states it prefetches and caches the update manifest, so Update game enters download immediately, with the cache bound to the manifest version and a 10-minute expiry; fixed the anime covers going blank because the Bilibili image CDN rejected the Referer with 403, and falls back to parsing the cover from the md page when the season API fails; the comment like/dislike icons regain uniform scaling and are no longer clipped, and the five interaction icons are redrawn as soft rounded outlines to match the reference; nested replies each gain their own like/dislike buttons, counts and active state; the Link copied notice appears next to the copy button and fades after one second; opening the Home feed silently refreshes the latest content once in the background with no manual refresh and no repeated fetching; the launch loading image container gets rounder corners.
0.1.86 · Update: fixed the launch page reporting no pre-download resources even when official ones exist, aligning the branch and manifest sources with a chunk-delta fallback when the package list is empty; fixed Update Game showing an unreasonable 150+ GB, so updates now count only missing or checksum-mismatched files and already-present files are excluded from the total; the like, dislike, comment, favourite and share icons on posts and video are replaced with the new outlined vector icons, with like, dislike and favourite filling blue when active; the post top-right Open in browser action becomes Copy post link, copying the link directly with a Link copied notice; the Varsapura reservation label changes from Third-party · Intro to Unreleased · Intro; the Home Anime/Films list is replaced with seven Bilibili links: Doll Academy, Valkyrie's Dining Table seasons 1 and 2, Golden Courtyard: New Year Wishes in Winter, Travel Crisis! Saint Freya Special, the Genshin Impact concept PV and the Honkai: Star Rail Death in the Afternoon concept PV.\n0.1.85 · Update: My posts now lists posts from every game section instead of only Genshin Impact, so posts made elsewhere show up again; game ordering on the launch page and in the Mine character manager now uses left-button drag plus the up and down arrows, the held item lifts with an animation while you drag, and the order is remembered without the app rewriting it; the video comment panel is now opaque white, nested replies show the replier's avatar and the avatar opens their profile, and clicking comment text no longer starts a reply so you can select and copy it.\n0.1.84 · Update: Following drops the top notice and the post-count line under each name, orders the followed users by their latest post time so whoever posts first rises to the top, and removes the like, favourite and share buttons under each post; game ordering on the launch page and in the Mine character manager now uses right-button drag and remembers the order; the video comment panel is now white; fixed likes on Home and Following reporting a sync failure.\n0.1.83 · Update: the V badge before organisation-certified accounts is now purple while personal certification stays pink; the user profile shows the StarBud Land icon and drops duplicated Official certification text tags; Daily tasks gains the StarBud Land check-in, and the check-in cards refresh right after Run all accounts; the reservation pages for Nodusfall and Varsapura show their images again; Following now shows the latest five posts per user, loads more on scroll and syncs hourly in the background.\n0.1.82 · Update: the StarBud Land game icon in the Mine page role list now uses the official icon, fixing the blank icon caused by a wrong resource path.\n0.1.81 · Update: app updates now use the full-page illustrated download screen with the text Downloading the installer; the downloader was rewritten to pick the fastest route, fetch chunks in parallel and resume, fixing slow downloads on fast networks.\n0.1.80 · Update: swapped the Honkai: Star Rail and Zenless Zone Zero icons between Home sections and the upload page; the launch page now turns the main button into Update game when a newer game version is detected and updates in-app; the Mine character manager now shows four games per row by default, with a three-game option and the Star Bud icon, appearing automatically when the game links a role.\n0.1.79 · Update: fixed Check for updates showing You are on the latest version when the GitHub API is rate limited or the network fails; a failed check now reports the failure, and the app falls back to the GitHub Release page to find the latest version. This prevents missed updates.\n0.1.78 · Update: the update progress page now uses the full-page silver-haired girl and MikoMiko pale blue-and-white artwork, with the status line changed from Installing to Updating and the bar and percentage aligned to the reference; a clean install still says Installing.",
        _ =>
            @"1.1.20 · 更新：启动页左上角 MikoMiko 标志右侧新增游戏图标条（只在「启动」页面显示），只放已定位的游戏，点击图标直接切到该游戏的启动页，当前游戏以淡蓝色圆角描边外框（#4EA4DD 约 40% 不透明度，外框与图标之间留几像素暗底间隔）加图标下方米蓝短横线表示，所有图标统一大小、当前游戏不再放大，鼠标左键长按图标即可进入拖动排序（拖动中图标放大并半透明，松手落盘，顺序长期记住）；全软件适配深色模式（底色 #121212、卡片 #1B1B1B / #1E1E1E、文字 #E6E6E6 / #A0A0A0、点缀 #4EA4DD），逐页覆盖首页、帖子阅读与评论、启动页与预约页、视频页与评论区、追番/影视（首页、我的收藏、自定义规则、播放页、选集下载弹窗）、我的、每日任务、抽卡记录、设置与全部弹窗 / 轻提示，切换后立即生效并记住选择，浅色主题逐页复核无回退，不再出现黑字黑底、白底白字或残留浅色卡片；每日任务「积分兑换」更名为「米游币兑换」，三张任务卡片与输出日志的数值改为紧跟各自左侧标题、同一基线居中对齐，不再高低错位；设置页「访问项目主页」「开发者首页」按钮右侧新增淡色小字「MikoMiko・米哈游玩家的小窝」；追番/影视播放页「查询网站」点「显示全部」后改为每排 3 个的网格排列，按钮文字为「关闭展开」；视频页未登录也能展开评论区浏览评论、打开发布页浏览，仅回复 / 点赞 / 收藏 / 发布等写操作提示「请先登录账号」；启动页「相关内容」打开的阅读页顶栏只保留「复制帖子链接」与关闭，去掉「下一条」按钮；设置页深色模式逐项补齐分组标题、说明文字、数值、按钮、链接、下拉 / 单选项与开关标签的前景色，深色下不再出现黑字黑底；全部游戏图标换成新的九枚方形图标（大别野、崩坏学园2、崩坏3、未定事件簿、原神、绝区零、崩坏：星穹铁道、星布谷地、崩坏：因缘精灵），启动页图标条、首页板块、我的角色管理与抽卡记录统一换新，并修复星穹铁道与绝区零板块图标错配的问题。
1.0.80 · 更新：启动页预约游戏 Varsapura 更名为「雨之城」，预约页 Logo 换成新的白色「雨之城 VARSAPURA」字标（放在深色底板上，浅色 / 深色主题下都清晰可见）；「追番/影视」选集下载保留站点原始集名（正片、第01话、PV、预告等，未命名才用「第X集」），下载到本地也按原始集名命名；每集后面显示对应文件大小（MB，HLS 分片估算会标「约」，取不到显示「大小未知」）；修复选集下载提示「文件正由另一进程使用」而全部失败的问题——下载改为先写入 .part 临时文件、关闭句柄后再原子重命名到目标文件，同一目标文件串行写入，被占用时自动退避重试，仍失败给出中文可读提示；啟動頁「相關內容」去掉「軟體內打開」字樣，點擊後直接在軟體內以貼文閱讀器樣式顯示（標題＋正文＋圖片），解析失敗才降級為軟體內網頁；閱讀器頂欄新增「下一條」，按 活動 → 公告 → 資訊 的順序循環切換、到底自動回到第一條。
1.0.60 · 更新：每日任务「积分兑换」从整页网页改为右侧滑出的抽屉面板——宽度刚好放下移动端兑换页（460px 内容列），带滑入 / 滑出动画与浅蓝白圆角悬浮卡片样式，抽屉顶部提示「请前往米游社积分中心兑换」，内容支持鼠标滚轮上下滑动，点抽屉外部或右上角 ✕（含 Esc）即可关闭；确认类弹窗仍禁用点外部关闭。
1.0.50 · 更新：设置「启动选项」新增「启动时默认进入首页的追番/影视板块」，持久化保存并与其他启动选项互斥；缓存管理改为运行期间每 10 分钟自动清理一次过期缓存文件；抽卡记录星布谷地页面左上角标题改为「唤舟记录」；设置「应用信息」版本只显示版本号，不再附带「正式版」；每日任务在「添加账号」与「刷新」之间新增「积分兑换」按钮，点击在软件内打开米游币兑换中心，按移动端视口宽度居中排版并适配浅色 / 深色主题。
1.0.00 正式版 · MikoMiko 结束 0.1.x 测试，发布首个正式版。主要功能：首页（推荐 / 板块 / 网页 / 追番·影视四页签、四列帖子流下滑加载）、视频（整屏刷视频、清晰度、下载与全屏、点赞 / 评论 / 收藏 / 分享，状态与米游社官方同步）、关注动态、抽卡记录（多游戏汇总、卡池概览、UP 标记、保底进度、出货分析与 CSV 导出）、每日任务（签到、米游币任务、软件内极验验证与多账号）、我的（手机号验证登录与扫码登录、角色管理、我的发布 / 评论 / 合集 / 收藏）、上传发布、启动器（多游戏切换、官方壁纸、原生预下载与自选语音包、游戏获取 / 更新 / 预下载断点续传与分块校验、开始游戏 / DX12 切换）、追番 / 影视独立模块（29 个数据源、13 个分类、352 条内置片单、同一作品去重、无限滚动、自动查询可播站点、播放页排版重做、收藏与选集下载、B 站弹幕同步与右下角弹幕开关、Anime4K 超分）、应用内更新（多线路并发测速下载、断点续传与校验）、十套主题色与浅色 / 深色主题；主要修复：登录输入框文字不可见、启动器断点续传未真正续传、更新检查检测不到新版本、视频页点赞 / 收藏状态不同步、关注页帖子标题缺失、追番 / 影视播放失败提示与查询网站错乱、弹幕不显示等；统一浅蓝白弹窗样式，确认类弹窗禁用点外部与 Esc 关闭；设置页应用信息 / 免责说明 / 开源说明文案统一为单人称「我」。
0.1.99 · 更新：「追番/影视」播放页排版重做——左侧播放器与右侧 420px 信息区比例协调，海报、标题、简介、查询网站、播放线路、选集、下载面板与评论区依次对齐；「收藏」「下载」按钮加宽等高、图标与文字居中，「下载」在右；「查询网站」改为默认两排 + 可拖动横向滑块，点「显示全部」展开全部站点、再点「关闭展开」收回两排；播放页右上角去掉「网页播放」外链按钮；选集下载弹窗去掉压暗遮罩（背景原样显示），新增「更改下载位置」按钮并显示当前下载位置，与设置页「下载位置」同步，点空白处与 Esc 不再关闭，只能点「取消」或右上角 ✕；设置页「卸载应用」确认弹窗等全部确认类弹窗同样禁用点外部关闭，遮罩改为浅蓝白；追番/影视打开视频后自动同步弹幕：B 站官方与第三方源按片名匹配 B 站番剧/影视后拉取该集弹幕（protobuf 分段接口，回退 XML），按时间轴滚动渲染在画面上，右下角新增浅蓝白弹幕开关可随时开/关并记住状态，无弹幕的源开关照常显示且不报错；优化设置页「应用信息」「免责说明」「开源说明」三处文案，统一用「我」的单人称、去掉重复与多余空行。
0.1.98 · 更新：启动器游戏下载 / 预下载 / 更新断点续传真正修好——未完成任务的安装目录、版本、语言、累计进度与每个分块已写长度实时写入 download-state（每个分块写完立即落盘），退出或强制结束进程后重新进入启动页主按钮直接显示「继续安装 x.x%」，点「获取游戏」默认沿用上次的自定义安装目录并提示「检测到上次未完成的下载：已下载 X / Y」，按清单逐块校验 .miNest.part（分块 MD5），已完整的文件与分块全部跳过不重下，只补未完成与损坏的分块，整文件 MD5 不符时只重下坏块而不删文件重来；取消 / 异常不再把已替换好的新文件回滚，已完成文件保留；「追番/影视」去掉红色 ✕ 与「暂无可用资源」提示，无资源站点不再展示；播放页「查询网站」列表改为横向滚动两排显示（保留显示全部 / 关闭展开）；「猜你喜欢」与「查看全部」列表改为滚到底自动分页加载（去重候选池、每批 14 条）；播放页「收藏」按钮（原「追番」）右侧新增「下载」按钮：弹窗按集勾选、支持全选 / 取消全选，确认后按设置「下载位置」保存到 <下载位置>\<剧名>\ 文件夹，文件按集数命名「第一集」「第二集」…（HLS 合并为 .ts，直链保留 .mp4 等实际扩展名），已有完整文件时提示覆盖 / 跳过 / 取消，支持 .part 断点续传、单集取消、下载进度面板，完成 / 失败为浅蓝白轻提示并校验文件有效性；「我的追番」按钮文本（左上角）改为「我的收藏」，页内标题「我的收藏」、空态「还没有收藏作品」、引导语「打开任意作品，在播放页点击「收藏」就会同步到这里」与排序项「最多收藏」同步改为收藏语义（板块名「追番/影视」不变）；设置页卸载确认弹窗只保留标题「卸载应用」与「你真的要卸载MikoMiko吗？大哭.JPG」且不可拖动；「我的」未登录页顶部新增「优先推荐使用扫码登录」浅蓝白提示条；优化设置页「应用信息」「免责说明」「开源说明」三处文案。
0.1.97 · 更新：视频页点赞、收藏、评论、分享、关注成功不再弹出「已同步到米游社账号」等文本提示，只做图标态变化，仅未登录点击时才提示「请先登录账号」；点赞 / 收藏状态与官方米游社真实同步：进入或切换视频、操作后按官方 getPostFull 的 self_operation 与 stat 以服务端为准校正图标与计数，收藏 / 取消收藏都调用官方 collectPost（is_cancel）；「关注」页帖子卡片恢复显示标题——有标题的帖子在正文上方加粗显示标题、正文紧随其后层次清晰，无标题的只显示正文，首页 / 用户主页 / 我的发布等帖子流保持标题 + 作者一致；「我的」页面右下角新增与首页同款的刷新、回到顶部两个悬浮圆钮（浅蓝白风格，仅内容可滚动时显示，刷新会重新拉取我的页资料与状态并回到顶部）；追番/影视默认规则只保留 16 条实测可用项（13 条 MacCMS + 樱花TV、电影先生、漫漫看；樱花动漫、PIDEC、南瓜电影、七猫视频、麻花影视已移除，旧版残留也会被过滤），自建自定义规则完整保留；数据源去掉「优质资源」，模块更新到 1.8.0（29 个数据源、352 条内置片单）；播放页「查询网站」打开视频后自动并发查询所有网站，有同一资源的站点前打蓝色 ✓，没有资源的保持红色 ✕（带「正在查询 x/y…」进度），默认只显示两排并可用滑块查看其余，点「显示全部」展开（按钮变「关闭展开」，再点收回）；追番/影视向下滚动时「我的追番」「搜索框」「自定义规则」「卸载追番/影视」四个按钮改为叠图（overlay）固定在顶部，滚动前后位置不变，只有下方插画与内容滚动；追番/影视点开作品先显示不拦截点击的「正在加载…」浮层，单个源失败自动换下一个源重试（单源 10 秒、总计 30 秒超时），全部失败才弹出「暂无可用资源」轻气泡（非模态、无按钮、约 2.8 秒自动消失）；「猜你喜欢」、片库、搜索与分类列表按规范化标题去重，不同链接的同一部作品只显示一张卡片（「第二季 / 第2季 / S2」等写法合并，不同季不合并）；启动器游戏下载 / 预下载 / 更新支持断点续传：下载进度与已完成文件清单写入数据目录 download-state 状态文件，退出或卡死重启后重新进入自动校验本地文件并从断点继续，已完成且校验通过的文件跳过不重下，未完成的按 Range 续传，损坏 / 不完整的自动重下，校验与恢复过程在启动页 / 预下载面板显示「正在校验…」提示，进度、已下载大小与速度按恢复后的累计进度显示；播放页右侧「选集」取消自身滚动与高度限制，集数全部展开直接显示，整块右侧信息面板仍可用鼠标滚轮上下滚；取消安装不再清理已下载文件，开始游戏 / 获取游戏 / 更新游戏 / 预下载共用同一套断点续传机制；全局弹窗统一为浅蓝白圆角样式（✕ / Esc / 点遮罩都可关闭，主次按钮、图标与字号统一），长标题与长正文自动换行、可滚动，不再被裁切，纯提示类改为非模态轻提醒（约 2.6 秒自动淡出、不拦截操作），只有确认 / 输入类才用模态弹窗；首页、关注、我的、帖子阅读、追番/影视右下角的悬浮按钮统一换成新图标（刷新、置顶、评论区），帖子阅读页为刷新 / 置顶 / 评论区三钮，没有评论区的页面不显示评论图标；单实例窗口激活：软件已在运行时再次点击桌面图标 / 快捷方式 / exe 不再开新实例，而是把已运行的主窗口还原并置前（最小化到任务栏、关闭后最小化到系统托盘的隐藏状态都能恢复），新进程随即退出。
0.1.96 · 更新：每日任务修复手机号登录账号社区打卡报 stoken 错误的问题——实测官方社区打卡接口只认 stoken，短信/网页登录态仅含 ltoken 与 cookie_token 且网页态无法换取 stoken；现改为明确提示「请到「账号」页用米游社扫码登录，或补充含 stoken 的完整 Cookie」，不再误报登录失效或中断任务，游戏签到与浏览、点赞、分享照常执行；追番/影视页面改版：顶部按钮叠在插画上，整页共用一个滚动区，向上滑动时插画与顶栏一起滚出；自定义规则弹窗可滚动不截断、✕ 关闭按钮清晰可见并支持 Esc 关闭、输入框文字显示完整；「我的追番」空态加返回按钮；卸载新增确认框与「正在卸载」进度弹窗；内置默认规则扩充为 21 条并逐条实测（13 条可用 MacCMS 采集接口 + 樱花TV、电影先生、漫漫看可用站点源；樱花动漫、PIDEC、南瓜电影、七猫视频、麻花影视实测不可用，在列表中标红 ✕ 并注明原因、不接入聚合不伪造）；电影先生适配新模板解析（player_aaaa 直链 m3u8）；默认规则可在自定义规则面板启停 / 编辑 / 删除 / 恢复默认；视频页右侧点赞、评论、收藏、分享换用新透明底图标（默认白、激活米蓝填充）；右侧评论 / 简介信息面板支持鼠标滚轮上下滚动；未登录点击点赞、评论、收藏、分享等互动按钮统一弹出浅蓝白轻提示「请先登录账号」并自动消失；软件启动后自动加载首页首批帖子流与追番/影视「猜你喜欢」，无需手动刷新，失败可重试不卡死。
0.1.95 · 更新：追番/影视参考 LibreTV 扩充可播放资源——数据源从 15 个增至 30 个（新增非凡、暴风、索尼、新浪、极速、茅台、电影天堂、百度、优酷、优质、如意、豪华、闪电、速播、光速 15 个 MacCMS 公开采集接口，共 24 个采集源 + 6 个站点解析源）；内置片单由 128 条扩充到 380 条，每条都先取线路再真实请求视频流（m3u8 需返回 #EXTM3U、mp4 需 200/206），实测能播才收录，覆盖国漫 36、日漫 36、欧美动漫 12、中国港澳台动漫 8、其他动漫 7、动漫电影 16、电影 80、电视剧 96、纪录片 24、综艺 28、短剧 25、漫剧 12；查询结果里没有资源或实测播不了的条目统一显示醒目的红色 ✕（列表、搜索、详情与播放线路/网站列表都生效），播放页线路会自动后台探测并标出不可用线路；旧版已安装的 1.6.0 模块在软件升级后自动换成新模块包；追番/影视首页整体优化布局；首页「猜你喜欢」上方新增「推荐」区，按顺序展示 7 条 B 站视频（人偶学园、女武神的餐桌、女武神的餐桌 第二季、黄金庭院：冬日里的新年愿望、旅途危机！圣芙蕾雅号特别事件、《原神》长期项目启动·概念PV、《崩坏：星穹铁道》原创动画•概念PV——「死于午后」），点击直接进入软件内播放；「我的」未登录页改为左右两栏（左：手机号验证登录 + Cookie 备用登录，右：扫码登录），统一浅蓝白 #4EA4DD 风格，彻底修复手机号、验证码等输入框看不到已输入内容的问题（InputBox 模板重复叠加内边距导致文字被裁切），精简登录区与「添加账号」窗口的多余说明文案，iPhone下载 / Android下载按钮换用新图标并去掉所有附加说明文字；每日任务签到与米游社打卡触发极验图形验证时弹出软件内验证窗口，由用户手动完成后自动继续。
0.1.94 · 更新：手机号验证登录的短信发送成功提示改为显示掩码手机号（如 151****0278），界面不再出现完整手机号；登录成功后自动清空手机号与验证码输入框，不保留完整号码。
0.1.93 · 更新：修复手机号验证登录一直收不到短信验证码的问题——米哈游风控返回 -3101（请求频繁）并附带 x-rpc-aigis 时，点「获取验证码」现在会自动弹出软件内极验 WebView2 验证窗口（浅蓝白主题、右上角可关闭）；用户手动完成滑块或点选图形验证后，自动把验证结果按官网 login-platform 的 aigis 流程随请求提交并重新发送短信验证码，发送成功即开始 60 秒倒计时；发送失败时明确区分「触发米哈游风控验证」与「网络错误」，网络错误会提示检查网络连接后重试，风控验证窗口关闭则提示已取消、验证码没有发出。
0.1.92 · 更新：首页「追番/影视」内容大幅扩充——新增无尽、魔都、最大、红牛、金鹰、360、虎牙、牛牛、量子九个 MacCMS 公开采集接口（与 LibreTV 同类数据源），连同既有的樱花动漫、樱花TV、电影先生、漫漫看、哔哩哔哩等站点共 15 个数据源，已失效的 PIDEC、南瓜电影、七猫视频、麻花影视下架；内置片单由 14 部扩充到 128 部，涵盖国漫、日漫、欧美动漫、动漫电影、电影、电视剧、短剧、漫剧、纪录片、综艺十个分类并分布在全部九个采集源上，逐条校验可解析出播放直链；片库分类扩充到 13 个，侧栏「国产/日韩/欧美/动画/港台/海外/今日更新/热榜/纪录片」与类型、地区、风格、排序筛选改为真正按数据过滤；MacCMS 来源支持多线路切换与逐集选集，线路代号自动显示为无尽线路、量子线路等中文名；追番播放器（含站内播放器与内嵌网页播放器）由深色改为 MikoMiko 浅蓝白配色，白/浅蓝底、#4EA4DD 主色按钮与圆角卡片，控制栏、选集、加载态与字幕同步适配；下载页、按钮提示、空状态、搜索无结果与下载失败等文案恢复正常写法；「我的」页面新增「手机号验证登录」：输入米游社绑定手机号、获取官方短信验证码（带倒计时）后即可登录并保存为当前账号，与扫码登录及已有账号列表、切换账号共用一套体系，登录后正常同步头像昵称与资料；扫码登录界面新增「手机没有米游社？」提示与「iPhone下载」「Android下载」两个按钮，鼠标悬浮时在按钮下方浮出对应下载二维码，移开即隐藏；首页、下载页、搜索、设置等界面残留的装饰符号统一改为普通文字。
0.1.91 · 更新：首页「追番/影视」改为可选下载/卸载的独立模块——原有 7 条 B 站链接/番剧卡片全部移除，板块默认处于未下载状态，点一下页签进入专门的下载页（白发少女趴在蓝色大按钮上的「下载 追番/影视 ⬇」），点击后按两张参考图切换到「正在下载 追番/影视」睡觉进度页，进度条、百分比与解压阶段都是真实的；下载完成后进入模块内容页（片库、搜索、我的追番、站内播放），右上角「卸载追番/影视」带确认框，卸载后回到下载页且不影响软件本体；模块包（manifest 数据源配置 + rules 规则源 + catalog 内置片单 + covers 自绘封面，参考 LibreTV 与 Kazumi 的资源组织方式）优先从当前版本 Release 直接下载，失败自动回退到随包附带的本地模块包并可重试；已下载状态持久化在应用数据目录 modules\anime，断网或失败会给出提示并可再次点击重试。
0.1.90 · 更新：视频页操作栏图标按参考图核对统一为点赞、评论、收藏、分享（发布页），评论图标与收藏、分享统一为 15×15 透明底描边，点赞与收藏激活态为 #4EA4DD 蓝色填充；启动页左侧「切换壁纸」控制条整体上移、游戏 logo 右移，不再遮挡「相关内容」入口；崩坏3「抽卡记录」卡池由 8 个精简为家园、扩充角色、精准、装备、人偶 5 个主要补给池，进阶补给并入扩充角色补给、扩充装备补给并入精准补给，活动补给等其余记录归入「其他祈愿」，统计与保底计算同步适配。
0.1.89 · 更新：修复检查更新检测不到测试版的问题——原本只请求 GitHub /releases/latest，该接口不含预发布版本，0.1.87/0.1.88 被过滤，旧版一直显示已是最新；改取 /releases 列表，跳过草稿后在含预发布的版本中按版本号取最新，网页兜底同样解析列表页标签链接；版本号解析去掉预发布与构建后缀，数值比较更稳健。
0.1.88 · 更新：修复用户主页关注状态与官方不同步的问题——官方资料接口不返回关注标记，改为用「我的关注列表」比对 uid 判定，已关注用户正确显示「已关注」；修复「更新游戏」面板卡在 0.00%、下载/更新均显示 0B/0B 而不拉取资源的问题：预取计划为空时不再复用，实时重新校验本地文件，计划就绪后立即带出下载与安装总量，空增量直接收尾不再进入空转安装循环；更新已有游戏时保留原有渠道、子渠道与 cps，不被覆写成默认官服配置；视频页操作栏图标顺序按参考图调整为点赞、评论、收藏、分享，评论与分享保持轮廓图标。
0.1.87 · 更新：修复视频页评论眼睛图标描边取值解析失败导致整页刷不出来的问题；修复帖子页同样的图标解析失败导致打不开的问题；更新跳过判定收紧，清单缺少 MD5 时不再只凭文件大小猜测式跳过，缺失或校验不一致的文件都会正常下载写入；启动页刷新更新状态时预取并缓存更新清单，点「更新游戏」即可立即进入下载，缓存绑定清单版本号并带 10 分钟失效时间；修复追番 B 站封面因 Referer 被 403 拦截而空白的问题，季节接口失败时回退从 md 页面解析封面；评论区点赞/点踩图标补回等比缩放不再被裁切，五组互动图标按参考图重绘为圆润轮廓；楼中楼子回复也各自补齐点赞/点踩按钮、计数与激活态；「已复制链接」提示显示在复制按钮旁，1 秒后自动消失；进入首页后后台静默刷新一次最新内容，无需手动点刷新且不重复刷屏；启动加载图容器圆角加大。
0.1.86 · 更新：修复启动页检测到官方预下载资源却提示找不到预下载资源的问题，分支与清单口径对齐并在清单为空时回退增量块计划；修复点「更新游戏」时需下载/更新容量异常显示成 150 多 G 的问题，更新只统计缺失或校验不一致的文件，已就位文件不再计入总量；帖子与视频的点赞、点踩、评论、收藏、分享图标统一换成新版描边矢量图标，点赞、点踩、收藏点击后变为蓝色填充；帖子右上角「在浏览器中打开」改为「复制帖子链接」，点击直接复制链接并提示「已复制链接」；预约游戏 Varsapura 文案由「第三方·介绍」改为「未上线·介绍」；首页「追番/影视」替换为人偶学园、女武神的餐桌第一/二季、黄金庭院：冬日里的新年愿望、旅途危机！圣芙蕾雅号特别事件、原神长期项目概念PV、星穹铁道「死于午后」概念PV 共 7 条 B 站链接。\n0.1.85 · 更新：修复「我的发布」只显示原神版块帖子、其他版块发布内容不显示的问题；启动页「全部游戏」与「我的」角色管理中的游戏排序改为按住鼠标左键拖动并配合 ↑ ↓ 按钮调整，拖动时按住的那一项有放大浮起动画，排序会记住不被软件自动改写；视频页评论区改为不透明纯白背景，楼中楼回复补齐头像并可点击头像进入该用户主页，取消点击评论文字直接回复，改为可选中文字后复制。\n0.1.84 · 更新：关注页去掉顶部「该板块内容缺失，正在优化中~」与用户名下的「X 条动态」文字，左侧关注用户按最新发布时间排序，有新内容即置顶；关注页动态底部不再显示收藏、分享、点赞等按钮；启动页「全部游戏」与「我的」角色管理中的游戏排序改为鼠标右键拖动，并记住排序；视频页评论区改为白底；修复首页与关注页点赞提示「同步失败」的问题。\n0.1.83 · 更新：机构认证账号名前的 V 改为紫色，个人认证仍为粉色；用户主页补上星布谷地游戏图标，并去掉与蓝色认证标签重复的「官方认证：」等文字标签；每日任务新增星布谷地签到，「一键执行所有账号」后签到卡片即时刷新；预约页修复源初之结与 Varsapura 图片不显示；关注页改为每人先显示最新 5 条、下滑自动续载，并每小时后台同步。\n0.1.82 · 更新：「我的」角色管理中星布谷地游戏图标改为官方星布谷地图标，修复该图标因资源路径错误而显示空白的问题。\n0.1.81 · 更新：软件更新改为整页插画下载进度页，文字显示「正在下载安装包」；重写安装包下载器，自动选择最快线路、分段并发下载并支持断点续传，修复网速正常时下载仍很慢的问题。\n0.1.80 · 更新：首页板块与上传发布页互换「崩坏：星穹铁道」「绝区零」游戏图标；启动页检测到游戏新版本时主按钮改为「更新游戏」，可直接在软件内完成增量更新；「我的」角色管理默认四款游戏一排，可在左侧小设置切回三款，并补上星布谷地图标与角色识别，游戏上线后自动展示。\n0.1.79 · 更新：修复点击「检查更新」在 GitHub API 限流或网络异常时误显示「当前已是最新版本」的问题，检查失败会明确提示；API 不可用时自动改用 GitHub Release 页面判断最新版本，避免再次漏掉更新。\n0.1.78 · 更新：软件更新进度页统一为白发少女与 MikoMiko 浅蓝白整页插画，状态文字由「正在安装」改为「正在更新」，进度条与百分比按图稿对齐；干净安装仍显示「正在安装」。",
    };

    private static readonly string[] ChangelogKaomoji =
    {
        "(๑•̀ㅂ•́)و✧", "(｡･ω･｡)ﾉ♡", "(๑>؂<๑)", "( •̀ ω •́ )✧", "(˶‾᷄ ⁻̫ ‾᷅˵)",
        "(ง •̀_•́)ง", "٩(๑>◡<๑)۶", "(´･ω･`)",
    };

    /// <summary>把每版长日志压成两三句短句，并在版本之间插入横线。</summary>
    private static string BuildBriefChangelog(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return LatestChangelogEntry;
        var lines = raw.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return LatestChangelogEntry;

        var builder = new StringBuilder();
        var title = lines[0];
        var versions = lines.Skip(1).Where(line => VersionLineRegex().IsMatch(line)).ToList();
        var hasLatest = versions.Any(line => line.StartsWith(AppInfo.Version + " ", StringComparison.Ordinal) || line.StartsWith(AppInfo.Version + "·", StringComparison.Ordinal) || line.StartsWith(AppInfo.Version + " ·", StringComparison.Ordinal));
        if (!hasLatest) versions.Insert(0, LatestChangelogEntry);

        builder.AppendLine(title);
        for (var i = 0; i < versions.Count; i++)
        {
            builder.AppendLine();
            builder.AppendLine(BriefLine(versions[i], i));
            if (i == versions.Count - 1) continue;
            builder.AppendLine();
            builder.AppendLine("──────────────");
            builder.AppendLine();
        }
        return builder.ToString().TrimEnd();
    }

    /// <summary>形如「1.1.20 · …」的版本行（数字点分版本开头）。</summary>
    private static System.Text.RegularExpressions.Regex VersionLineRegex() =>
        new(@"^\d+\.\d+(\.\d+)?[^·]{0,12}·", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string BriefLine(string line, int index)
    {
        var dot = line.IndexOf('·');
        var version = dot > 0 ? line[..dot].Trim() : string.Empty;
        var body = dot > 0 ? line[(dot + 1)..].Trim() : line.Trim();
        if (string.IsNullOrWhiteSpace(version)) return line;

        var clauses = body.Replace('；', '。').Replace("\n", "。")
            .Split('。', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(clause => clause.Length > 0)
            .Select(clause => Shorten(clause.Trim(' ', '，', '、', '。', '；', '：')))
            .Where(clause => clause.Length > 0)
            .Take(3)
            .ToList();
        if (clauses.Count == 0) clauses.Add("细节与体验同步优化");
        if (clauses.Count == 1) clauses.Add("细节与体验同步优化");

        var text = string.Join("。", clauses) + "。";
        return $"{version} · {text} {ChangelogKaomoji[index % ChangelogKaomoji.Length]}";
    }

    private static string Shorten(string text)
    {
        const int max = 58;
        if (text.Length <= max) return text;
        var cut = max;
        var lastBreak = text.LastIndexOfAny(new[] { '，', '、', ' ' }, cut - 1);
        if (lastBreak >= cut - 18) cut = lastBreak;
        return text[..cut].TrimEnd('，', '、', ' ') + "…";
    }

    public bool IsLoggedIn => !string.IsNullOrWhiteSpace(Settings.Cookie);

    [ObservableProperty] private string _selectedSection = "General";
    [ObservableProperty] private string _cacheSize = "0 MB";
    [ObservableProperty] private string _updateStatus = string.Empty;
    [ObservableProperty] private bool _isChecking;
    [ObservableProperty] private string _toast = string.Empty;
    [ObservableProperty] private bool _isChangelogOpen;

    [RelayCommand]
    private void ToggleChangelog() => IsChangelogOpen = !IsChangelogOpen;

    /// <summary>点击抽屉外任意位置关闭更新日志。</summary>
    public void CloseChangelog() => IsChangelogOpen = false;

    public Action? ThemeChanged { get; set; }

    // ---------------------------------------------------------------- 选项

    [RelayCommand]
    private void SelectTheme(ChoiceOption? option)
    {
        if (option is null) return;
        Settings.Theme = option.Key;
        ThemeService.Apply(option.Key);
        IsSelected(ThemeOptions, option);
        ThemeChanged?.Invoke();
    }

    [RelayCommand]
    private void SelectFont(ChoiceOption? option)
    {
        if (option is null) return;
        Settings.Font = option.Key;
        FontService.Apply(option.Key);
        IsSelected(FontOptions, option);
    }

    [RelayCommand]
    private void SelectQuality(ChoiceOption? option)
    {
        if (option is null) return;
        Settings.Quality = option.Key;
        IsSelected(QualityOptions, option);
    }

    [RelayCommand]
    private void SelectWindowSize(ChoiceOption? option)
    {
        if (option is null) return;
        Settings.WindowSize = option.Key;
        IsSelected(WindowSizeOptions, option);
    }

    [RelayCommand]
    private void SelectAccent(AccentPreset? option)
    {
        if (option is null) return;
        Settings.AccentPreset = option.Key;
        ThemeService.ApplyAccent(option.Key);
        foreach (var preset in AccentOptions) preset.IsSelected = preset.Key == option.Key;
        Toast = $"页面配色：{option.Label}";
    }

    [RelayCommand]
    private void SelectCloseAction(ChoiceOption? option)
    {
        if (option is null) return;
        Settings.CloseAction = option.Key;
        IsSelected(CloseOptions, option);
    }

    [RelayCommand]
    private void SelectSection(ChoiceOption? option)
    {
        if (option is null) return;
        IsSelected(Sections, option.Key);
        SelectedSection = option.Key;
    }

    [RelayCommand]
    private void SwitchAccount()
    {
        // 不打开外部浏览器：直接切到「我的」页内的扫码登录
        App.Shell.Navigate("Mine");
    }

    [RelayCommand]
    private void AccountAction()
    {
        if (IsLoggedIn) App.Shell.Navigate("Mine");
        else SwitchAccount();
    }

    [RelayCommand]
    private void OpenProjectPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(AppInfo.RepositoryUrl) { UseShellExecute = true });
        }
        catch
        {
            Toast = Loc.Instance["Common.Fail"];
        }
    }

    /// <summary>开发者首页在软件内浏览器打开，不跳系统浏览器。</summary>
    [RelayCommand]
    private void OpenDeveloperHome()
    {
        App.Shell.OpenLink("https://www.miyoushe.com/planet/accountCenter/postList?id=310621322");
    }

    [RelayCommand]
    private void ChangeDownloadDirectory()
    {
        var current = DownloadDirectory;
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择图片与视频的下载位置",
            InitialDirectory = Directory.Exists(current) ? current : AppInfo.DefaultDownloadDirectory,
        };
        if (dialog.ShowDialog() != true) return;

        Settings.DownloadPath = dialog.FolderName;
        OnPropertyChanged(nameof(DownloadDirectory));
        Toast = "已更新下载位置";
    }

    [RelayCommand]
    private void OpenDownloadDirectory()
    {
        try
        {
            Directory.CreateDirectory(DownloadDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", DownloadDirectory) { UseShellExecute = true });
        }
        catch
        {
            Toast = Loc.Instance["Common.Fail"];
        }
    }

    [RelayCommand]
    private void Logout()
    {
        Settings.Cookie = string.Empty;
        Settings.Nickname = string.Empty;
        Settings.Avatar = string.Empty;
        _content.RebuildApi();
        OnPropertyChanged(nameof(IsLoggedIn));
        OnPropertyChanged(nameof(AccountName));
        OnPropertyChanged(nameof(AccountAvatar));
        OnPropertyChanged(nameof(AccountUid));
        OnPropertyChanged(nameof(AccountActionText));
        Toast = Loc.Instance["Mine.Unbind"];
        RefreshAccount();
    }

    // ---------------------------------------------------------------- 维护

    [RelayCommand]
    public void RefreshCacheSize()
    {
        try
        {
            var dir = SettingsService.CacheDirectory;
            if (!Directory.Exists(dir))
            {
                CacheSize = "0 MB";
                return;
            }

            var bytes = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Sum(f => new FileInfo(f).Length);
            CacheSize = bytes > 1024 * 1024
                ? $"{bytes / 1024.0 / 1024.0:0.#} MB"
                : $"{(bytes / 1024.0):0.#} KB";
        }
        catch
        {
            CacheSize = "-";
        }
    }

    [RelayCommand]
    private void ClearCache()
    {
        try
        {
            var dir = SettingsService.CacheDirectory;
            if (Directory.Exists(dir))
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { File.Delete(file); } catch { }
                }
            }

            RefreshCacheSize();
            Toast = Loc.Instance["S.ClearDone"];
        }
        catch
        {
            Toast = Loc.Instance["Common.Fail"];
        }
    }

    [RelayCommand]
    private async Task CheckUpdateAsync()
    {
        IsChecking = true;
        UpdateStatus = Loc.Instance["S.Checking"];
        try
        {
            var result = await UpdateService.PromptIfAvailableAsync(
                System.Windows.Application.Current?.MainWindow, Settings, manual: true);
            UpdateStatus = result.Status switch
            {
                UpdateService.CheckStatus.Available => "已检查到可用更新",
                UpdateService.CheckStatus.Failed => Loc.Instance["S.UpdateFailed"],
                _ => Loc.Instance["S.UpToDate"],
            };
        }
        catch
        {
            UpdateStatus = Loc.Instance["S.UpdateFailed"];
        }
        finally
        {
            IsChecking = false;
        }
    }

    /// <summary>开发期截图：只打开卸载确认弹窗（与「卸载应用」同一个弹窗），不执行卸载。</summary>
    public void DebugOpenUninstallConfirm()
    {
        _ = DialogService.Confirm(
            Loc.Instance["S.Uninstall"],
            "你真的要卸载MikoMiko吗？大哭.JPG",
            "卸载", "取消", MikoIcon.Info, allowDrag: false);
    }

    [RelayCommand]
    private void Uninstall()
    {
        var confirmed = DialogService.Confirm(
            Loc.Instance["S.Uninstall"],
            "你真的要卸载MikoMiko吗？大哭.JPG",
            "卸载", "取消", MikoIcon.Info, allowDrag: false);
        if (!confirmed) return;

        var uninstaller = FindUninstaller();
        if (uninstaller is null)
        {
            DialogService.ShowInfo(
                "没有找到安装版卸载程序。当前可能是开发版或便携版，请直接关闭软件后删除所在目录。",
                Loc.Instance["S.Uninstall"]);
            return;
        }

        try
        {
            // 先拉起独立卸载进程，再退出主程序；卸载器内部还会兜底结束残留进程，
            // 这样播放器、WebView2 与托盘窗口都会一起关闭，不会占用待删除的文件。
            Process.Start(new ProcessStartInfo(uninstaller)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(uninstaller),
            });
        }
        catch
        {
            Toast = Loc.Instance["Common.Fail"];
            return;
        }

        System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
        {
            System.Windows.Application.Current?.Shutdown();
            Environment.Exit(0);
        }));
    }

    /// <summary>从注册表 InstallDir 或当前运行目录查找安装版卸载程序。</summary>
    private static string? FindUninstaller()
    {
        var candidates = new List<string>();
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\MikoMiko");
            if (key?.GetValue("InstallDir") is string dir && !string.IsNullOrWhiteSpace(dir))
                candidates.Add(Path.Combine(dir, "Uninstall.exe"));
        }
        catch
        {
            // 注册表读取失败时继续尝试当前目录。
        }
        candidates.Add(Path.Combine(AppInfo.InstallDirectory, "Uninstall.exe"));

        foreach (var path in candidates)
        {
            try
            {
                if (File.Exists(path)) return path;
            }
            catch
            {
                // 单个候选路径无效时继续下一个。
            }
        }
        return null;
    }

    [RelayCommand]
    private void OpenDataDirectory()
    {
        try
        {
            Directory.CreateDirectory(AppInfo.DataDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", AppInfo.DataDirectory) { UseShellExecute = true });
        }
        catch
        {
            Toast = Loc.Instance["Common.Fail"];
        }
    }

    /// <summary>更改数据目录：写入 datadir.txt，重启后生效，不自动迁移旧数据。</summary>
    [RelayCommand]
    private void ChangeDataDirectory()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择新的应用数据目录",
            InitialDirectory = Directory.Exists(AppInfo.DataDirectory)
                ? AppInfo.DataDirectory
                : AppInfo.InstallDirectory,
        };
        if (dialog.ShowDialog() != true) return;

        if (SettingsService.SetDataDirectory(dialog.FolderName))
        {
            Toast = "已更改数据目录，重启 MikoMiko 后生效（原有数据不会自动迁移）";
        }
        else
        {
            Toast = "更改失败，请换一个可写的目录";
        }
    }

    [RelayCommand]
    private void OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            Toast = Loc.Instance["Common.Fail"];
        }
    }

    [RelayCommand]
    private void OpenInstallFolder()
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", AppInfo.InstallDirectory) { UseShellExecute = true });
        }
        catch
        {
            Toast = Loc.Instance["Common.Fail"];
        }
    }

    [RelayCommand]
    private void OpenRepository()
    {
        try
        {
            Process.Start(new ProcessStartInfo(AppInfo.RepositoryUrl) { UseShellExecute = true });
        }
        catch
        {
            Toast = Loc.Instance["Common.Fail"];
        }
    }

    [RelayCommand]
    private void OpenRecentPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://www.miyoushe.com/") { UseShellExecute = true });
        }
        catch
        {
            Toast = Loc.Instance["Common.Fail"];
        }
    }

    // ---------------------------------------------------------------- 辅助

    public void SyncSelections()
    {
        IsSelected(ThemeOptions, Settings.Theme);
        IsSelected(FontOptions, Settings.Font);
        IsSelected(QualityOptions, Settings.Quality);
        IsSelected(WindowSizeOptions, Settings.WindowSize);
        IsSelected(CloseOptions, Settings.CloseAction);

        var accent = ThemeService.FindAccent(Settings.AccentPreset);
        foreach (var preset in AccentOptions) preset.IsSelected = preset.Key == accent.Key;
    }

    private static void IsSelected(IEnumerable<ChoiceOption> options, string key)
    {
        foreach (var option in options)
        {
            option.IsSelected = string.Equals(option.Key, key, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void IsSelected(IEnumerable<ChoiceOption> options, ChoiceOption selected)
        => IsSelected(options, selected.Key);
}
