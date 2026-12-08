// What the Settings window reads from Core, kept fresh while it is open, and
// the strings it shows. Core owns every English and Chinese text it knows
// (L10n); the few that only exist on a Mac come from MacStrings.
import SwiftUI
import AppKit

struct DrawerPrefs: Decodable, Sendable {
    let theme: String
    let speech: Bool
    let showReplyPreview: Bool?
    let side: String
    let offset: Double
    let locked: Bool
    let fps: Int
    let saveBattery: Bool
    let overFullscreen: Bool?
    let display: String
}

struct QuotaPrefs: Decodable, Sendable {
    let interval: Int
    let presets: [Int]
    let showsRemaining: Bool
    let tokenMode: String
    let tokenModeLabel: String
}

struct AgentLook: Decodable, Sendable {
    let pixel: String
    let classic: String
}

/// One model-family card on Settings > Models (6 model families).
struct ModelCardData: Decodable, Identifiable, Sendable {
    let id: String
    let name: String
    let shown: Bool
    let nativeDetected: Bool
    let status: String
    let activity: String
    let linkedQuota: String?
    let accent: UInt32
    let swatch: UInt32
    let defaultLook: Bool
    let hasMultipleLooks: Bool
    let tokens: TokensModel?
    let look: AgentLook
}

/// One host application card on Settings > Sources (7 hosts).
struct SourceCardData: Decodable, Identifiable, Sendable {
    let id: String
    let name: String
    let detected: Bool
    let plan: String?
    let status: String
    let warning: String?
    let note: String?
    let canSignIn: Bool
    let signedIn: Bool
    let signIn: String
    let signInHint: String
    let canRefresh: Bool
    let refreshEnabled: Bool
    let hasHook: Bool
    let hookInstalled: Bool
    let hookConflict: Bool
    let accent: UInt32
    let swatch: UInt32
    let defaultLook: Bool
    let meters: [MeterModel]
}

struct HooksState: Decodable, Sendable {
    let claude: Bool
    let grok: Bool
    let grokConflict: Bool
}

struct SettingsModel: Decodable, Sendable {
    let drawer: DrawerPrefs
    let quota: QuotaPrefs
    let language: String
    let chinese: Bool
    let models: [ModelCardData]
    let sources: [SourceCardData]
    let hooks: HooksState
}

struct ModelRow: Decodable, Sendable {
    let name: String
    let tokens: Int64
    let dollars: Double
    let unpriced: Bool
    let free: Bool?
}

struct PeriodUsage: Decodable, Sendable {
    let dollars: Double
    let tokens: Int64
    let hasLiveSpend: Bool
    let cachedOnly: Bool
    let stale: Bool
    let allUnpriced: Bool
    let models: [ModelRow]
}

struct DayPoint: Decodable, Sendable {
    let date: String
    let tokens: Int64
    let dollars: Double
}

struct UsageModelData: Decodable, Identifiable, Sendable {
    let id: String
    let name: String
    let shown: Bool
    let accent: UInt32
    let swatch: UInt32
    let defaultLook: Bool
    let look: String
    let dollars: Bool
    let scanned: Bool
    let cachedOnly: Bool
    let stale: Bool
    let hasLiveSpend: Bool
    let hasHistory: Bool
    let today: PeriodUsage
    let week: PeriodUsage
    let month: PeriodUsage
    let hourly: [Double]
    let hourlyDollars: [Double]
    let days: [DayPoint]
    let monthDays: [DayPoint]
}

struct UsageQuotaCard: Decodable, Identifiable, Sendable {
    let id: String
    let name: String
    let plan: String?
    let status: String
    let warning: String?
    let note: String?
    let swatch: UInt32
    let defaultLook: Bool
    let meters: [MeterModel]
}

struct UsageModel: Decodable, Sendable {
    let billable: Bool
    let scannedAgo: String?
    let zone: String
    let pricesAsOf: String
    let models: [UsageModelData]
    let quotas: [UsageQuotaCard]
}

struct LookChoice: Decodable, Identifiable, Sendable {
    let id: String
    let name: String
    let swatch: UInt32
}

struct LooksModel: Decodable, Sendable {
    let looks: [LookChoice]
}

final class SettingsStore: ObservableObject {
    @Published var settings: SettingsModel?
    @Published var usage: UsageModel?
    @Published var strings: [String: String] = [:]
    @Published var looks: [String: [LookChoice]] = [:]
    @Published var page: SettingsPage = .models
    @Published var focus: String?
    @Published var launchAtLogin = LaunchAtLogin.isEnabled
    @Published var hookError: String?
    @Published var skin: Skin = .pixel
    @Published var dark = false

    private var timer: Timer?
    private var loadedFor = ""

    var palette: Palette { Palette(skin: skin, dark: dark) }

    /// Offline default aligns with Core's QuotaDisplayModeStore (Remaining = true).
    var quota: QuotaPrefs {
        settings?.quota ?? QuotaPrefs(interval: 300, presets: [300, 900, 1800], showsRemaining: true, tokenMode: "all", tokenModeLabel: "")
    }

    func start() {
        stop()
        refresh()
        timer = Timer.scheduledTimer(withTimeInterval: 2, repeats: true) { [weak self] _ in self?.refresh() }
    }

    func stop() {
        timer?.invalidate()
        timer = nil
    }

    func refresh() {
        let pixel = AppController.shared.frame?.isPixel ?? true
        skin = pixel ? .pixel : .classic
        dark = DrawerController.isDark
        launchAtLogin = LaunchAtLogin.isEnabled
        AppController.shared.request("settings") { [weak self] reply in
            guard let self, let model = SettingsModel.from(reply) else { return }
            self.settings = model
            PixelFace.chinese = model.chinese
            self.loadStringsIfNeeded(chinese: model.chinese)
        }
        if page == .usage {
            AppController.shared.request("usage") { [weak self] reply in
                if let model = UsageModel.from(reply) { self?.usage = model }
            }
        }
    }

    private func loadStringsIfNeeded(chinese: Bool) {
        let key = "\(chinese)"
        guard key != loadedFor else { return }
        loadedFor = key
        looks = [:]
        AppController.shared.request("tr", ["keys": UIStrings.keys]) { [weak self] reply in
            guard let self, let table = reply["strings"] as? [String: String] else { return }
            self.strings = table
        }
    }

    /// A text in the app's language: Core's table first, then the Mac-only one.
    func t(_ key: String) -> String {
        if let known = strings[key], !known.isEmpty { return known }
        if settings?.chinese == true, let mac = MacStrings.zh[key] { return mac }
        return key
    }

    func t(_ key: String, _ arguments: CVarArg...) -> String {
        var text = t(key)
        for (index, argument) in arguments.enumerated() { text = text.replacingOccurrences(of: "{\(index)}", with: "\(argument)") }
        return text
    }

    func loadLooks(for id: String) {
        let key = "\(id)-\(skin == .pixel ? "pixel" : "classic")"
        guard looks[key] == nil else { return }
        AppController.shared.request("looks", ["id": id, "theme": skin == .pixel ? "pixel" : "classic"]) { [weak self] reply in
            if let model = LooksModel.from(reply) { self?.looks[key] = model.looks }
        }
    }

    func send(_ method: String, _ fields: [String: Any], then: (() -> Void)? = nil) {
        AppController.shared.request(method, fields) { [weak self] _ in
            self?.refresh()
            then?()
        }
    }

    func setDrawer(_ fields: [String: Any]) { send("setDrawer", fields) }
}

enum SettingsPage: String, CaseIterable, Identifiable {
    case models, sources, usage, drawer, general
    var id: String { rawValue }
    var key: String {
        switch self {
        case .models: return "Models"
        case .sources: return "Sources"
        case .usage: return "Usage & cost"
        case .drawer: return "Drawer"
        case .general: return "General"
        }
    }
    var pixelIcon: String {
        switch self {
        case .models: return "agents"
        case .sources: return "link"
        case .usage: return "usage"
        case .drawer: return "drawer"
        case .general: return "general"
        }
    }
    var symbol: String {
        switch self {
        case .models: return "person.2"
        case .sources: return "square.stack.3d.up"
        case .usage: return "chart.bar"
        case .drawer: return "sidebar.right"
        case .general: return "gearshape"
        }
    }
}

/// The keys Core is asked to translate for the window.
enum UIStrings {
    static let keys: [String] = [
        "Models", "Sources", "Drawer", "Usage & cost", "General",
        "Model-family characters in the drawer, in your chosen order. Drag a card by its grip or use its arrows to reorder; toggle one to pin or hide it in the drawer without touching host probes.",
        "Host agent applications installed on this computer: detection status, official plans, quota pools, sign-in and notification hooks, independent of which models appear in the drawer.",
        "Linked quota pools", "Manage in Sources", "Available via other hosts",
        "The column of characters on the edge of your screen. Hover one for its status, click it for its settings, drag it to move the drawer, right-click it for options.",
        "Characters", "Character style", "Pixel bots drawn for each agent, or the classic shapes you can recolour", "Pixel", "Classic",
        "Character lines", "A character speaks up in a bubble when a session is done, asks you something, needs your approval or hits an error",
        "Show reply preview", "Show a redacted snippet of the latest assistant reply on hover cards; turning this off clears the cache and skips reading reply text",
        "Placement", "Display", "Automatic (primary display)", "A pinned display falls back to automatic while it is unplugged", "Display {0}", "primary", "Right edge", "Left edge", "Edge", "Which side of the screen the drawer docks to",
        "Center on the edge", "Locked", "Unlocked", "Lock position", "Position",
        "Characters stay put: dragging won't move the drawer, and a character appearing or leaving won't shift the ones above it",
        "Drag any character up or down to move the drawer",
        "Motion", "Frame rate while an agent works", "Calm characters always breathe at 30 fps", "Match the display", "{0} fps",
        "Save battery", "On battery, characters run at 60 fps at most", "Animation",
        "In full screen", "Keep the characters on screen while a full-screen app is in front",
        "Estimated at API list prices from this computer's session logs — not a bill.",
        "Prices as of {0}.",
        "Quota", "Each app's own quota report, refreshed on the interval below",
        "No quota to show yet. Claude, Codex, Kimi and Antigravity show theirs here once detected and synced.",
        "Refresh interval", "Providers rate-limit their usage endpoints, so nothing shorter than five minutes is offered", "Every {0} minutes",
        "Quota shows", "How the bars and percentages read on the drawer's cards and in Settings", "Used", "Remaining",
        "Tokens", "Token counting", "Excludes cache reads; new input written to cache still counts. History is kept.",
        "Input + output (excluding cache reads)", "All tokens (including cache)",
        "Startup", "Launch at login", "Language", "App language", "English", "About", "Thanks", "Crash log", "Open folder", "Quit Limen", "Quit",
        "Today", "Last 7 days", "This month", "On", "Off", "Sign in again", "Waiting for login…", "Opens a terminal running codex login", "Opens a terminal running claude /login", "Refresh", "Sign in", "Scan now", "Not scanned yet", "Awaiting sync",
        "Estimated cost", "Busiest model", "At API list prices", "No activity yet", "{0} tokens", "no price", "free", "Unpriced",
        "{0} has no conversations to count yet.", "See its quota on the Sources page",
        "Tokens per hour (unpriced)", "Tokens per day (unpriced)", "Models, last 5 hours", "No sessions in this period",
        "Look",
        "The original app, by {0} · MIT License", "The pixel font, by {0} · SIL Open Font License 1.1",
        "{0}. What {1} wears in the drawer, on its card and in menus", "{0} · Local time zone: {1}", "Today starts at this computer's midnight. Previous days stay in history.",
        "Last scanned {0}", "Memory (background)", "synced {0}", "Quota updated {0}", "Waiting for the first sync", "Resets {0}",
        "5h", "Week", "today", "{0} this month",
        "Shown", "Hidden", "Shown models", "Move up", "Move down", "Right now",
        "5-hour window", "Weekly window", "Daily window", "Monthly window", "Permission prompts",
        "Shows when Claude Code waits for you to approve a tool. Adds a small hook to Claude Code's settings.json that records only the session and the prompt type; sessions started afterwards pick it up.",
        "Shows when Grok waits for you to approve a tool. Adds one hook file, agentisland-notify.json, to ~/.grok/hooks that records only the session and the prompt type; sessions started afterwards pick it up.",
        "A file named agentisland-notify.json is already in ~/.grok/hooks and isn't Limen's, so this stays off.",
        "Local sessions only — no quota to sync",
    ]
}

/// Texts only the Mac app has, with their Chinese.
enum MacStrings {
    static let zh: [String: String] = [
        "Start Limen when you sign in to your Mac": "登录 Mac 时启动 Limen",
        "Same as system": "跟随系统",
        "With Reduce motion on in System Settings, characters slow down and stop following the pointer": "系统设置里开启「减弱动态效果」后，角色会放慢并不再跟随指针",
        "Open System Settings": "打开系统设置",
        "7 days": "7 天",
        "Mac test build": "Mac 测试版",
        "Login Items need your approval in System Settings": "需要在系统设置的「登录项」里批准",
        "Copy diagnostic": "复制诊断信息",
        "Ids, counts and states only: no titles or message text": "只含编号、数量和状态，不含标题或消息文字",
        "Permission hook": "权限提示钩子",
        "Lets the character say when a permission prompt is open. Adds one entry to the agent's settings (a backup is kept); nothing is installed until you switch it on.":
            "让角色在出现权限提示时开口。会在该智能体的设置里加一条（并留备份）；打开之前不会安装任何东西。",
    ]
}
