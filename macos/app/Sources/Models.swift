// What Core's `frame` and `card` calls answer, as Swift values. All text is
// already chosen and localised by Core.
import Foundation
import CoreGraphics

struct SpeechModel: Decodable, Sendable {
    let line: String
    /// done, waiting, error or plain: the pop each kind of line gets.
    let kind: String
    let linger: Double?
    let phaseLine: Bool
    /// Classic's one-shot cue to play as the bubble pops.
    let cue: String?
    /// Pixel: hop the character as the bubble lands.
    let hop: Bool?
}

struct BotModel: Decodable, Identifiable, Sendable {
    let id: String
    let name: String
    /// DrawerLooks.Kind, the engine's name for the character.
    let kind: String
    let visible: Bool
    let look: String
    let swatch: UInt32
    let tempo: Double
    let phase: String
    let entry: String
    let hold: String
    let oneShot: Bool
    let resting: Bool
    /// The phase plays in a work group: the rotation picks its state, not entry and hold.
    let grouped: Bool?
    let running: Int
    let seq: Int
    let detail: String?
    let speech: SpeechModel?
    let takeBack: Bool?
}

struct FrameModel: Decodable, Sendable {
    let theme: String
    let side: String
    let offset: Double
    let locked: Bool
    let pinnedTop: Double?
    let fps: Int
    let saveBattery: Bool
    let overFullscreen: Bool?
    let speechBubbles: Bool
    let showReplyPreview: Bool?
    let chinese: Bool
    let display: String
    let trayTooltip: String?
    let order: [String]
    let bots: [BotModel]

    var isPixel: Bool { theme == "pixel" }
    var shownBots: [BotModel] {
        bots.filter { $0.visible }.sorted { (order.firstIndex(of: $0.id) ?? 99) < (order.firstIndex(of: $1.id) ?? 99) }
    }
}

struct MeterModel: Decodable, Sendable {
    var title: String? = nil
    let label: String
    let value: String
    let shown: Double?
    let used: Double?
    let resets: String?
}

struct TokensModel: Decodable, Sendable {
    let label: String
    let today: String
    let todayNumber: String
    let month: String
    let monthNumber: String
}

struct WaitingRowModel: Decodable, Sendable {
    let title: String
    let word: String
    let kind: String
}

struct WaitingModel: Decodable, Sendable {
    let more: Int
    let rows: [WaitingRowModel]
}

struct TaskMetricsModel: Decodable, Sendable {
    let cache: Int?
    let speed: String?
    let speedAveraged: Bool
}

struct TaskRowModel: Decodable, Identifiable, Sendable {
    let id: String
    /// task, moreSubtasks, moreConversations, hostGroupHeader
    let kind: String
    let depth: Int
    let name: String
    /// running, needsYou, error, done
    let state: String
    let word: String
    let activity: String?
    let object: String?
    let sourceBadge: String?
    let metrics: TaskMetricsModel?
    let canAck: Bool?
    let ackKey: String?
    let replyPreview: String?

    init(id: String, kind: String, depth: Int, name: String, state: String, word: String,
         activity: String?, object: String?, sourceBadge: String?, metrics: TaskMetricsModel?,
         canAck: Bool? = nil, ackKey: String? = nil, replyPreview: String? = nil) {
        self.id = id
        self.kind = kind
        self.depth = depth
        self.name = name
        self.state = state
        self.word = word
        self.activity = activity
        self.object = object
        self.sourceBadge = sourceBadge
        self.metrics = metrics
        self.canAck = canAck
        self.ackKey = ackKey
        self.replyPreview = replyPreview
    }

    var isMain: Bool { kind == "task" && depth == 0 }
}

struct QuotaWindowModel: Decodable, Sendable {
    let label: String
    let value: String
    let ratio: Double?
    let used: Double?
    let warn: Bool
    let resets: String?

    init(label: String, value: String, ratio: Double?, used: Double?, warn: Bool, resets: String? = nil) {
        self.label = label
        self.value = value
        self.ratio = ratio
        self.used = used
        self.warn = warn
        self.resets = resets
    }
}

struct QuotaSourceModel: Decodable, Identifiable, Sendable {
    let poolId: String
    let sourceLabel: String
    let plan: String?
    let isNativeDirect: Bool
    let stale: Bool
    let windows: [QuotaWindowModel]

    var id: String { poolId }
}

struct QuotaSourcesModel: Decodable, Sendable {
    let showsSourceHeaders: Bool
    let stale: Bool
    let sources: [QuotaSourceModel]
}

struct PinnedQuotaModel: Decodable, Sendable {
    let provider: String
    let label: String
    let swatch: UInt32
    let defaultLook: Bool
    let quota: QuotaSourcesModel
}

struct CardModel: Decodable, Identifiable, Sendable {
    let id: String
    let name: String
    let swatch: UInt32
    let look: String
    let defaultLook: Bool
    let phase: String
    let detail: String?
    let away: String?
    let loading: Bool
    let taskSummary: String?
    let taskSummaryState: String?
    let taskRows: [TaskRowModel]
    let quotaSources: QuotaSourcesModel?
    let warnings: [String]
    let tokens: TokensModel?
    let waiting: WaitingModel
}

struct CardsModel: Decodable, Sendable {
    let pixel: Bool
    let summary: String?
    let urgentSummary: String?
    let summaryState: String?
    let pinnedQuota: PinnedQuotaModel?
    let totalTokens: TokensModel?
    let cards: [CardModel]
}

extension Decodable {
    /// Decodes a bridge reply (a dictionary from CoreBridge.request).
    static func from(_ reply: [String: Any]) -> Self? {
        guard JSONSerialization.isValidJSONObject(reply),
              let data = try? JSONSerialization.data(withJSONObject: reply) else { return nil }
        return try? JSONDecoder().decode(Self.self, from: data)
    }
}

/// 0xRRGGBB as a Core Graphics colour.
func rgb(_ value: UInt32, alpha: CGFloat = 1) -> CGColor {
    CGColor(srgbRed: CGFloat((value >> 16) & 0xFF) / 255, green: CGFloat((value >> 8) & 0xFF) / 255,
            blue: CGFloat(value & 0xFF) / 255, alpha: alpha)
}
