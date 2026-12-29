using System.Collections.Generic;

namespace CodexBar.Windows;

/// Copy that only exists on Windows. Everything else comes from the Mac app's Localizable.strings.
internal static class WindowsStrings
{
    private static readonly Dictionary<string, (string En, string ZhHans, string ZhHant)> Table = new()
    {
        ["windows_cli_missing"] = (
            "The codexbar CLI was not found. Reinstall CodexBar or set the CLI path in Settings → Advanced.",
            "找不到 codexbar CLI。请重新安装 CodexBar，或在 设置 → 高级 中指定 CLI 路径。",
            "找不到 codexbar CLI。請重新安裝 CodexBar，或在 設定 → 進階 中指定 CLI 路徑。"),
        ["windows_cli_timeout"] = (
            "The codexbar CLI did not respond in time.",
            "codexbar CLI 响应超时。",
            "codexbar CLI 回應逾時。"),
        ["windows_cli_path_title"] = ("CLI path", "CLI 路径", "CLI 路徑"),
        ["windows_cli_path_subtitle"] = (
            "Leave empty to use the bundled codexbar.exe.",
            "留空则使用随附的 codexbar.exe。",
            "留空則使用隨附的 codexbar.exe。"),
        ["windows_cli_detected"] = ("Using %@", "当前使用 %@", "目前使用 %@"),
        ["windows_browse"] = ("Browse…", "浏览…", "瀏覽…"),
        ["windows_api_key_title"] = ("API key", "API 密钥", "API 金鑰"),
        ["windows_api_key_saved"] = ("API key saved.", "API 密钥已保存。", "API 金鑰已儲存。"),
        ["windows_api_key_configured"] = ("Configured", "已配置", "已設定"),
        ["windows_api_key_save"] = ("Save", "保存", "儲存"),
        ["windows_open_config"] = ("Open config file", "打开配置文件", "開啟設定檔"),
        ["windows_tray_tooltip_stale"] = ("(stale)", "（数据已过期）", "（資料已過期）"),
        ["windows_open_login_terminal"] = ("Open sign-in terminal", "打开登录终端", "開啟登入終端機"),
        ["windows_antigravity_login"] = ("Sign in with Google", "使用 Google 登录", "使用 Google 登入"),
        ["windows_antigravity_login_hint"] = (
            "Antigravity on Windows keeps its local quota server private. Sign in with Google so CodexBar can read quotas over OAuth.",
            "Windows 版 Antigravity 的本地额度接口不对外开放，登录 Google 账号后 CodexBar 会通过 OAuth 读取额度。",
            "Windows 版 Antigravity 的本機額度介面不對外開放，登入 Google 帳號後 CodexBar 會透過 OAuth 讀取額度。"),
        ["windows_quota_5h"] = ("5-hour", "5 小时", "5 小時"),
        ["windows_quota_weekly"] = ("weekly", "每周", "每週"),
        ["windows_antigravity_offline_note"] = (
            "Showing offline data. Sign in with Google (Add Account below) to see Antigravity quotas.",
            "当前显示离线数据。点击下方“添加账户”登录 Google 后即可查看 Antigravity 额度。",
            "目前顯示離線資料。點擊下方「新增帳號」登入 Google 後即可查看 Antigravity 額度。"),
        ["windows_antigravity_login_waiting"] = ("Waiting for browser…", "等待浏览器完成登录…", "等待瀏覽器完成登入…"),
        ["windows_login_page_success"] = ("Signed in", "登录成功", "登入成功"),
        ["windows_login_page_success_detail"] = (
            "You can close this window and return to CodexBar.",
            "可以关闭此页面并返回 CodexBar。",
            "可以關閉此頁面並返回 CodexBar。"),
        ["windows_login_page_failed"] = ("Sign-in failed", "登录失败", "登入失敗"),
        ["windows_login_page_failed_detail"] = (
            "You can close this window and try again.",
            "可以关闭此页面后重试。",
            "可以關閉此頁面後重試。"),
        ["windows_provider_source"] = ("Source", "数据源", "資料來源"),
        ["windows_last_fetch"] = ("Last fetch", "上次获取", "上次取得"),
        ["Avg / active day"] = ("Avg / active day", "活跃日均", "活躍日均"),
        ["%d active days"] = ("%d active days", "%d 个活跃日", "%d 個活躍日"),
        ["Models"] = ("Models", "模型", "模型"),
        ["Cursor-metered"] = ("Cursor-metered", "Cursor 按量计费用量", "Cursor 按量計費用量"),
        ["Estimated from local logs · may differ from your bill"] = (
            "Estimated from local logs · may differ from your bill",
            "根据本地日志估算 · 可能与账单不同",
            "根據本機日誌估算 · 可能與帳單不同"),
        ["windows_no_cookie_note"] = (
            "This provider reads its usage from the website with browser cookies, which CodexBar can only import on macOS.",
            "该服务需要通过浏览器 Cookie 读取网页用量，而 CodexBar 只能在 macOS 上自动导入浏览器 Cookie。",
            "該服務需要透過瀏覽器 Cookie 讀取網頁用量，而 CodexBar 只能在 macOS 上自動匯入瀏覽器 Cookie。"),
        ["windows_error_timeout"] = (
            "The request timed out. Retrying shortly.",
            "请求超时，稍后会自动重试。",
            "請求逾時，稍後會自動重試。"),
        ["windows_error_offline"] = (
            "Can't reach the server. Check the network or proxy.",
            "无法连接服务器，请检查网络或代理。",
            "無法連線伺服器，請檢查網路或代理。"),
        ["windows_error_html"] = (
            "the server returned a web page instead of data (often a proxy or network block). Retrying shortly.",
            "服务器返回了网页而不是数据（通常是代理或网络拦截），稍后会自动重试。",
            "伺服器回傳了網頁而不是資料（通常是代理或網路攔截），稍後會自動重試。"),
        ["windows_error_tls"] = (
            "The secure connection failed. Retrying shortly.",
            "安全连接（TLS）建立失败，稍后会自动重试。",
            "安全連線（TLS）建立失敗，稍後會自動重試。"),
        ["windows_cookie_header_title"] = ("Cookie header", "Cookie 请求头", "Cookie 請求標頭"),
        ["windows_cookie_header_hint"] = (
            "Windows can't import browser cookies automatically. Sign in on the provider's website, open DevTools → Network, copy the Cookie request header of a dashboard request and paste it here.",
            "Windows 上无法自动导入浏览器 Cookie。请在该服务网站登录后打开开发者工具 → 网络，复制仪表盘请求里的 Cookie 请求头并粘贴到这里。",
            "Windows 上無法自動匯入瀏覽器 Cookie。請在該服務網站登入後開啟開發人員工具 → 網路，複製儀表板請求中的 Cookie 請求標頭並貼到這裡。"),
        ["Copy"] = ("Copy", "复制", "複製"),
        ["windows_duration_days"] = ("%dd", "%d 天", "%d 天"),
        ["windows_duration_hours"] = ("%dh", "%d 小时", "%d 小時"),
        ["windows_duration_minutes"] = ("%dm", "%d 分钟", "%d 分鐘"),
        ["windows_usage_details"] = ("Usage details", "详细用量", "詳細用量"),
        ["windows_daily_tokens"] = ("Daily tokens", "每日 token", "每日 token"),
        ["windows_usage_scope"] = ("Usage scope", "统计范围", "統計範圍"),
        ["windows_scope_current"] = ("This account", "当前账号", "目前帳號"),
        ["windows_scope_all"] = ("All", "全部", "全部"),
        ["windows_estimated"] = ("Estimated", "估算", "估算"),
        ["windows_day_sessions"] = ("Sessions · %d", "会话用量 · %d 个", "工作階段用量 · %d 個"),
        ["windows_no_day_sessions"] = ("No session usage on this day", "当天没有会话用量", "當天沒有工作階段用量"),
        ["windows_no_day_usage"] = ("No usage recorded on this day", "当天未记录到用量", "當天未記錄到用量"),
        ["windows_loading_sessions"] = ("Reading local sessions…", "正在读取本地会话…", "正在讀取本機工作階段…"),
        ["windows_sessions_unavailable"] = (
            "Session details are unavailable.",
            "无法读取会话明细。",
            "無法讀取工作階段明細。"),
        ["windows_load_more_sessions"] = ("Load more · %d left", "加载更多会话 · 还剩 %d 个", "載入更多 · 還剩 %d 個"),
        ["windows_untitled_session"] = ("Untitled session", "未命名会话", "未命名工作階段"),
        ["windows_unattributed_tokens"] = (
            "Another %@ tokens could not be attributed to a session; they are included in the daily total above.",
            "另有 %@ token 无法可靠归属到会话，已计入上方每日总量。",
            "另有 %@ token 無法可靠歸屬到工作階段，已計入上方每日總量。"),
        ["windows_tokens"] = ("%@ tokens", "%@ token", "%@ token"),
        ["windows_cache_rate"] = ("%@ cache hit", "缓存率 %@", "快取率 %@"),
        ["windows_session_total"] = ("Whole session", "整个会话", "整個工作階段"),
        ["windows_cost_not_counted"] = ("Cost not counted", "费用未统计", "費用未統計"),
        ["windows_tab_tray_and_menu"] = ("Tray & Flyout", "托盘与面板", "系統匣與面板"),
        ["windows_section_tray"] = ("System tray", "系统托盘", "系統匣"),
        ["windows_add_providers"] = ("Add providers", "添加提供商", "新增提供商"),
        ["windows_show_all_providers"] = ("Show all providers (%d)", "显示全部提供商（%d 个）", "顯示全部提供商（%d 個）"),
        ["windows_show_mainstream_only"] = ("Show mainstream only", "仅显示主流提供商", "僅顯示主流提供商"),
        ["windows_reset_default"] = ("Reset", "重置", "重設"),
        ["windows_test_notification_title"] = ("Test notification", "测试通知", "測試通知"),
        ["windows_test_notification_subtitle"] = (
            "Send a sample Windows notification to verify alerts are visible.",
            "发送一条示例 Windows 通知，确认提醒能正常弹出。",
            "發送一條範例 Windows 通知，確認提醒能正常彈出。"),
        ["windows_test_notification_button"] = ("Send test", "发送测试", "發送測試"),
        ["windows_quota_alert_title"] = ("%@ quota low", "%@ 额度偏低", "%@ 額度偏低"),
        ["windows_quota_alert_body"] = (
            "%@ remaining is down to %d%% (below %d%% threshold).",
            "%@ 剩余额度已降至 %d%%（低于 %d%% 预警阈值）。",
            "%@ 剩餘額度已降至 %d%%（低於 %d%% 預警門檻）。"),
        ["windows_test_notification_body"] = (
            "Quota alerts will appear here when remaining usage drops below your thresholds.",
            "当剩余额度低于你设定的阈值时，系统会在这里弹出提醒。",
            "當剩餘額度低於你設定的門檻時，系統會在這裡彈出提醒。"),
        ["windows_antigravity_section_display"] = ("Display", "显示", "顯示"),
        ["windows_antigravity_show_claude_title"] = ("Show Claude/GPT quota", "显示 Claude/GPT 额度", "顯示 Claude/GPT 額度"),
        ["windows_antigravity_show_claude_subtitle"] = (
            "Display Claude/GPT 5-hour and weekly quota bars in the Antigravity panel.",
            "在 Antigravity 面板中显示 Claude/GPT 的 5 小时和每周额度条。",
            "在 Antigravity 面板中顯示 Claude/GPT 的 5 小時與每週額度條。"),
        ["windows_section_provider_alerts"] = ("Per-provider overrides", "按提供商设置", "依提供商設定"),
        ["windows_provider_alert_footer"] = (
            "Choose whether each provider uses the global thresholds, its own thresholds, or turns alerts off.",
            "可为每个提供商单独选择跟随全局阈值、自定义阈值或关闭提醒。",
            "可為每個提供商單獨選擇跟隨全域門檻、自訂門檻或關閉提醒。"),
        ["windows_alert_mode_global"] = ("Global", "跟随全局", "跟隨全域"),
        ["windows_alert_mode_custom"] = ("Custom", "自定义", "自訂"),
        ["windows_alert_mode_off"] = ("Off", "关闭", "關閉"),
        ["windows_alert_mode_title"] = ("Alert rule", "提醒规则", "提醒規則"),
        ["windows_tray_icon_mode_title"] = ("Tray icon content", "托盘图标显示内容", "系統匣圖示顯示內容"),
        ["windows_tray_icon_mode_subtitle"] = (
            "Choose what the two progress bars on the merged tray icon represent.",
            "选择合并托盘图标中上下两条进度条的数据来源。",
            "選擇合併系統匣圖示中上下兩條進度條的資料來源。"),
        ["windows_tray_mode_selected"] = ("Follow selected provider", "跟随面板选中项", "跟隨面板選中項"),
        ["windows_tray_mode_active_app"] = ("Follow active application", "跟随当前前台应用", "跟隨目前前景應用程式"),
        ["windows_tray_mode_highest"] = ("Show most used provider", "显示用量最高的提供商", "顯示用量最高的提供商"),
        ["windows_tray_mode_custom"] = ("Custom top & bottom bars", "自定义上下进度条", "自訂上下進度條"),
        ["windows_tray_top_bar_title"] = ("Top progress bar", "上方进度条", "上方進度條"),
        ["windows_tray_bottom_bar_title"] = ("Bottom progress bar", "下方进度条", "下方進度條"),
        ["windows_tray_bar_none"] = ("Hidden", "隐藏", "隱藏"),
        ["windows_cycle_current"] = ("This cycle", "本周期", "本週期"),
        ["windows_cycle_previous"] = ("Last cycle", "上周期", "上週期"),
        ["windows_account_current"] = ("Active", "当前", "目前"),
        ["windows_account_switch"] = ("Switch", "切换", "切換"),
        ["windows_account_delete"] = ("Delete", "删除", "刪除"),
        ["windows_account_add"] = ("Add Account", "添加账号", "新增帳號"),
        ["windows_account_import_codex"] = ("Import current CLI login", "导入当前 CLI 登录", "匯入目前 CLI 登入"),
        ["windows_account_label_placeholder"] = ("Account label (optional)", "账号备注名（可选）", "帳號備註名稱（選填）"),
        ["windows_account_empty"] = ("No accounts added yet", "暂未添加账号", "尚未新增帳號"),
        ["windows_codex_add_hint"] = (
            "Run `codex login` in the terminal with another account, then click Refresh or Import to save it alongside your existing accounts.",
            "在终端中运行 `codex login` 登录新账号后，点击刷新或「导入当前 CLI 登录」即可与已有账号并存，无需覆盖。",
            "在終端機執行 `codex login` 登入新帳號後，點擊重新整理或「匯入目前 CLI 登入」即可與既有帳號並存。"),
        ["windows_hourly_usage"] = ("Hourly usage", "每小时用量", "每小時用量"),
        ["windows_hourly_peak"] = ("Peak", "峰值", "峰值"),
        ["windows_panel_opacity_title"] = ("Panel opacity", "面板不透明度", "面板不透明度"),
        ["windows_panel_opacity_subtitle"] = (
            "Adjust the Acrylic glass opacity of the main and detail panels.",
            "调节主面板和二级详情页的毛玻璃不透明度。",
            "調整主面板與次級詳情頁的毛玻璃不透明度。"),
        ["windows_today_tokens"] = ("Today's tokens", "今日 token 用量", "今日 token 用量"),
        ["windows_today_cost"] = ("Today's cost", "今日费用", "今日費用"),
        ["windows_deepseek_platform_token_title"] = ("Platform Token (optional)", "Platform Token（可选）", "Platform Token（選填）"),
        ["windows_deepseek_platform_token_subtitle"] = (
            "Paste your platform.deepseek.com web session token to fetch official daily tokens and spend. Without it, Quo tracks daily spend from balance changes.",
            "填入 platform.deepseek.com 网页端令牌即可拉取官方每日 Token 与消费明细；不填时自动按余额变动统计每日消费。",
            "填入 platform.deepseek.com 網頁端權杖即可拉取官方每日 Token 與消費明細；未填時自動依餘額變動統計每日消費。"),
        ["windows_section_api_keys"] = ("API Keys & Accounts", "API 密钥与账号", "API 金鑰與帳號"),
        ["windows_api_key_add"] = ("Add Key", "添加 Key", "新增金鑰"),
        ["windows_api_key_placeholder"] = ("API Key (sk-...)", "API Key (sk-...)", "API Key (sk-...)"),
        ["windows_api_key_empty"] = ("No API keys added yet", "暂未添加 API Key", "尚未新增 API 金鑰"),
        ["windows_api_key_hint"] = (
            "Each API key tracks its own balance and daily spend independently. Switch or remove keys anytime.",
            "每个 API Key 会独立统计余额与消费，可随时切换或删除。",
            "每個 API 金鑰會獨立統計餘額與消費，可隨時切換或刪除。"),
        ["windows_drag_to_reorder"] = ("Drag to reorder", "按住拖动可排序", "拖曳以調整順序"),
        ["windows_account_rename"] = ("Rename", "备注", "備註"),
        ["windows_account_cancel"] = ("Cancel", "取消", "取消"),
        ["windows_platform_synced"] = ("Synced via Platform", "Platform 同步", "Platform 同步"),
        ["windows_key_viewing"] = ("Viewing", "当前查看", "目前檢視"),
        ["windows_key_view"] = ("View", "查看", "檢視"),
        ["windows_alert_5h_title"] = ("5-hour quota alert", "5 小时配额预警", "5 小時配額預警"),
        ["windows_alert_weekly_title"] = ("Weekly quota alert", "每周配额预警", "每週配額預警"),
        ["windows_alert_5h_short"] = ("5h", "5 小时", "5 小時"),
        ["windows_alert_weekly_short"] = ("Weekly", "每周", "每週"),
        ["windows_alert_none"] = ("Off", "关闭", "關閉"),
        ["windows_alert_low_balance"] = ("Balance ≤", "余额低于", "餘額低於"),
        ["windows_alert_daily_spend"] = ("Daily spend ≥", "今日消费 ≥", "今日消費 ≥"),
        ["windows_alert_amount_unset"] = ("Not set", "未设置", "未設定"),
        ["windows_alert_amount_global_title"] = ("Amount alert (API / balance)", "金额预警（API / 余额制）", "金額預警（API / 餘額制）"),
        ["windows_alert_amount_global_subtitle"] = (
            "Applies to balance-based providers (e.g. DeepSeek) when balance drops below or daily spend reaches the limit.",
            "自动应用于 DeepSeek 等余额制提供商：余额低于或今日消费达到阈值时提醒。",
            "自動套用於 DeepSeek 等餘額制提供商：餘額低於或今日消費達到門檻時提醒。"),
        ["windows_balance_alert_title"] = ("%@ low balance", "%@ 余额不足提醒", "%@ 餘額不足提醒"),
        ["windows_balance_alert_body"] = ("Balance %@ has dropped below %@.", "当前余额 %@，已低于预警金额 %@。", "目前餘額 %@，已低於預警金額 %@。"),
        ["windows_spend_alert_title"] = ("%@ daily spend alert", "%@ 今日消费提醒", "%@ 今日消費提醒"),
        ["windows_spend_alert_body"] = ("Today's spend %@ has reached %@.", "今日已消费 %@，已达到预警金额 %@。", "今日已消費 %@，已達到預警金額 %@。"),
        ["windows_tab_accounts"] = ("Accounts", "账号", "帳號"),
        ["windows_accounts_refresh_all"] = ("Refresh all quotas", "刷新全部额度", "重新整理全部額度"),
        ["windows_accounts_total_summary"] = ("%d accounts across %d providers", "共 %d 个账号 · 覆盖 %d 个提供商", "共 %d 個帳號 · 涵蓋 %d 個提供商"),
        ["windows_accounts_none_yet"] = ("No accounts added yet. Open any provider below to sign in or add an API key.", "暂未添加任何账号。可在下方提供商页面登录或添加 API Key。", "尚未新增任何帳號。可在下方提供商頁面登入或新增 API 金鑰。"),
        ["windows_accounts_not_fetched"] = ("Quota not fetched yet — click Refresh to load.", "尚未拉取额度，点击刷新获取。", "尚未取得額度，點擊重新整理載入。"),
        ["windows_accounts_manage"] = ("Manage", "管理", "管理"),
        ["windows_account_codex_imported"] = ("Imported Codex account: %@", "已导入 Codex 账号：%@", "已匯入 Codex 帳號：%@"),
        ["windows_account_codex_not_found"] = ("No logged-in Codex CLI account found in ~/.codex/auth.json.", "未在 ~/.codex/auth.json 中检测到已登录的 Codex 账号。", "未在 ~/.codex/auth.json 中偵測到已登入的 Codex 帳號。"),
        ["windows_account_key_required"] = ("Please enter an API Key first.", "请先输入 API Key。", "請先輸入 API 金鑰。"),
        ["windows_account_cookie_required"] = ("Please enter a Cookie header first.", "请先输入 Cookie。", "請先輸入 Cookie。"),
    };

    public static bool TryGet(string languageCode, string key, out string value)
    {
        if (!Table.TryGetValue(key, out var entry))
        {
            value = "";
            return false;
        }
        value = languageCode switch
        {
            "zh-Hans" => entry.ZhHans,
            "zh-Hant" => entry.ZhHant,
            _ => entry.En,
        };
        return true;
    }
}
