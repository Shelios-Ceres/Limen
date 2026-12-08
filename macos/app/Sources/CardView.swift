// The hover card's content in both skins (HoverCard.Content.cs + HoverCard.Tasks.cs + QuotaBattery.cs):
// wide card (Pixel 336pt / Classic 324pt), Head (avatar + pure ModelDisplayName + right urgent
// summary/away), QuotaBrow light strip with 10-cell PixelBattery / capsule ClassicBattery and Plan C
// adaptive multi-source stacking (sunk PlanChip, 8pt inter-source divider, zero 3P), TaskRows
// (HostGroupHeader, main conversation + optional sourceBadge, indented subtasks, inline/wrapped
// metrics), independent secondary-ink Warnings, TokenLine, and all-agents PanelHead + pinnedQuota +
// spanning Total token row.
import SwiftUI

/// Text with each of `numbers`, found in order, lifted to the strong ink.
func emphasised(_ phrase: String, numbers: [String], strong: Color, bold: Bool) -> Text {
    var result = Text("")
    var rest = Substring(phrase)
    for number in numbers where !number.isEmpty {
        guard let range = rest.range(of: number) else { continue }
        result = result + Text(String(rest[rest.startIndex..<range.lowerBound]))
        var lifted = Text(number).foregroundColor(strong)
        if bold { lifted = lifted.fontWeight(.semibold) }
        result = result + lifted
        rest = rest[range.upperBound...]
    }
    return result + Text(String(rest))
}

enum CardMetrics {
    /// Wide card width matching Windows HoverCardLayout (Pixel 336pt, Classic 324pt).
    static func cardWidth(_ pixel: Bool) -> CGFloat { pixel ? 336 : 324 }
    static func paddingH(_ pixel: Bool) -> CGFloat { 16 }
    static func paddingTop(_ pixel: Bool) -> CGFloat { pixel ? 14 : 13 }
    static func paddingBottom(_ pixel: Bool) -> CGFloat { 14 }
    static func columnWidth(_ pixel: Bool) -> CGFloat { cardWidth(pixel) - paddingH(pixel) * 2 }
    /// How far the pointer or tail reaches past the plate.
    static func reach(_ pixel: Bool) -> CGFloat { pixel ? 4 : 9 }
    /// Room around the plate for the shadow (Classic) or a margin (Pixel).
    static func inset(_ pixel: Bool) -> CGFloat { pixel ? 4 : 20 }
    /// Work-area 78% dynamic max height with 120pt lower bound (HoverCardLayout.MaxCardHeight).
    static let maxHeightRatio: CGFloat = 0.78
    static let minMaxHeight: CGFloat = 120
    static let areaMargin: CGFloat = 6

    static func maxCardHeight(areaHeight: CGFloat) -> CGFloat {
        let usable = max(0, areaHeight - areaMargin * 2)
        return max(minMaxHeight, floor(usable * maxHeightRatio))
    }
}

// MARK: Battery bars (QuotaBattery.cs parity)

/// 2-pt pixel-grid battery: 10 cells (4×6 each, 2pt gap), 2pt stepped border + 2pt right cap (68×14pt).
struct PixelBatteryView: View {
    let ratio: Double?
    let color: Color
    let warn: Bool
    let stale: Bool
    let palette: Palette
    var cells: Int = 10

    private var filledCells: Int {
        guard let ratio, ratio.isFinite else { return 0 }
        let clamped = min(max(ratio, 0), 1)
        if clamped <= 0 { return 0 }
        return min(max(Int((clamped * Double(cells)).rounded()), 1), cells)
    }

    var body: some View {
        let cell: CGFloat = 2
        let barW: CGFloat = 4
        let barH: CGFloat = 6
        let barGap: CGFloat = 2
        let barStep: CGFloat = barW + barGap
        let innerW = CGFloat(cells) * barW + CGFloat(max(0, cells - 1)) * barGap
        let bodyW = innerW + 4 * cell
        let totalW = bodyW + cell
        let totalH = 7 * cell
        let critical = palette.color("Critical")
        let frameInk = warn ? critical : palette.color("Line")
        let fillInk = warn ? critical : color
        let trackInk = fillInk.opacity(palette.dark ? 0.25 : 0.18)
        let filled = filledCells
        let alpha: Double = ratio == nil ? 0.5 : (stale ? 0.62 : 1.0)

        Canvas { context, _ in
            // Stepped outer frame + right positive cap
            let frameRects: [CGRect] = [
                CGRect(x: cell, y: 0, width: bodyW - 2 * cell, height: cell),
                CGRect(x: cell, y: 6 * cell, width: bodyW - 2 * cell, height: cell),
                CGRect(x: 0, y: cell, width: cell, height: 5 * cell),
                CGRect(x: bodyW - cell, y: cell, width: cell, height: 5 * cell),
                CGRect(x: bodyW, y: 2 * cell, width: cell, height: 3 * cell),
            ]
            for rect in frameRects {
                context.fill(Path(rect), with: .color(frameInk))
            }
            for i in 0..<cells {
                let rect = CGRect(x: 2 * cell + CGFloat(i) * barStep, y: 2 * cell, width: barW, height: barH)
                context.fill(Path(rect), with: .color(i < filled ? fillInk : trackInk))
            }
        }
        .frame(width: totalW, height: totalH)
        .opacity(alpha)
    }
}

/// Rounded Classic battery: 62×14pt body + 2.5×5pt right cap (65.5×14pt total), macOS 13 compatible.
struct ClassicBatteryView: View {
    let ratio: Double?
    let color: Color
    let warn: Bool
    let stale: Bool
    let palette: Palette

    private let bodyWidth: CGFloat = 62
    private let bodyHeight: CGFloat = 14
    private let borderWidth: CGFloat = 1.4
    private let innerPad: CGFloat = 1.6

    private var fillWidth: CGFloat {
        let innerMax = bodyWidth - 2 * borderWidth - 2 * innerPad
        guard let ratio, ratio.isFinite, ratio > 0 else { return 0 }
        let clamped = CGFloat(min(max(ratio, 0), 1))
        return min(innerMax, max(4, (clamped * innerMax).rounded()))
    }

    var body: some View {
        let critical = palette.color("Critical")
        let ink = warn ? critical : color
        let frameInk = warn ? critical : palette.color("Text3")
        let trackInk = ink.opacity(palette.dark ? 0.25 : 0.18)
        let alpha: Double = ratio == nil ? 0.45 : (stale ? 0.65 : 1.0)
        let width = fillWidth

        HStack(spacing: 1) {
            ZStack(alignment: .leading) {
                RoundedRectangle(cornerRadius: 1.5).fill(trackInk)
                if width > 0 {
                    RoundedRectangle(cornerRadius: 1.5).fill(ink).frame(width: width)
                }
            }
            .padding(innerPad + borderWidth)
            .frame(width: bodyWidth, height: bodyHeight)
            .overlay(RoundedRectangle(cornerRadius: 3).stroke(frameInk, lineWidth: borderWidth))

            RoundedRectangle(cornerRadius: 1.2)
                .fill(frameInk)
                .frame(width: 2.5, height: 5)
        }
        .opacity(alpha)
    }
}

// MARK: QuotaBrow (Plan C adaptive multi-source stacking)

struct QuotaBrowView: View {
    let quota: QuotaSourcesModel
    let id: String
    let swatch: UInt32
    let defaultLook: Bool
    let palette: Palette
    var allowHeaders: Bool = true

    private var pixel: Bool { palette.skin == .pixel }
    private var ink: Color { palette.agentInk(id: id, swatch: swatch, defaultLook: defaultLook) }
    private var stripColor: Color {
        if pixel { return Color(hex: palette.dark ? 0x262731 : 0xF4EFE3) }
        return Color(hex: palette.dark ? 0x32333B : 0xF4F5F8)
    }

    var body: some View {
        let showHeaders = allowHeaders && quota.showsSourceHeaders
        VStack(alignment: .leading, spacing: 0) {
            ForEach(Array(quota.sources.enumerated()), id: \.offset) { index, source in
                if index > 0 {
                    Rectangle()
                        .fill(palette.color("LineSoft"))
                        .opacity(pixel ? 0.55 : 0.65)
                        .frame(height: pixel ? 2 : 1)
                        .padding(.vertical, 4)
                }
                if showHeaders {
                    HStack(spacing: 6) {
                        SkinText(pixel: pixel, text: source.sourceLabel, pixelSize: 13, size: 10,
                                 weight: pixel ? .regular : .semibold,
                                 color: palette.color(source.stale ? "Text3" : "Text2"), lines: 1)
                        Spacer(minLength: 4)
                        if let plan = source.plan, !plan.isEmpty {
                            planChip(plan, stale: source.stale)
                        }
                    }
                    .padding(.bottom, 4)
                }
                windowsRow(source)
            }
        }
        .padding(.horizontal, pixel ? 6 : 9)
        .padding(.vertical, 6)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(pixel ? AnyView(Rectangle().fill(stripColor)) : AnyView(RoundedRectangle(cornerRadius: 6).fill(stripColor)))
    }

    private func planChip(_ plan: String, stale: Bool) -> some View {
        let tint = pixel ? ink.opacity(palette.dark ? 0.25 : 0.18) : palette.tint(swatch)
        return SkinText(pixel: pixel, text: plan, pixelSize: 13, size: 9, weight: .semibold,
                        color: pixel ? ink : palette.color("Text"))
            .padding(.horizontal, pixel ? 4 : 5)
            .padding(.vertical, pixel ? 0 : 1)
            .background(pixel ? AnyView(Rectangle().fill(tint)) : AnyView(Capsule().fill(tint)))
            .opacity(stale ? 0.65 : 1.0)
    }

    private func windowsRow(_ source: QuotaSourceModel) -> some View {
        let shown = Array(source.windows.prefix(2))
        return HStack(spacing: pixel ? 8 : 10) {
            ForEach(Array(shown.enumerated()), id: \.offset) { _, window in
                HStack(spacing: pixel ? 4 : 5) {
                    SkinText(pixel: pixel, text: window.label, pixelSize: 13, size: 11, color: palette.color("Text3"), lines: 1)
                    if pixel {
                        PixelBatteryView(ratio: window.ratio, color: ink, warn: window.warn, stale: source.stale, palette: palette)
                    } else {
                        ClassicBatteryView(ratio: window.ratio, color: ink, warn: window.warn, stale: source.stale, palette: palette)
                    }
                    Spacer(minLength: 2)
                    SkinText(pixel: pixel, text: window.value, pixelSize: 13, size: 11,
                             weight: window.warn && !pixel ? .semibold : .regular,
                             color: window.warn ? palette.color("Critical")
                                : palette.color((source.stale || window.used == nil) ? "Text3" : "Text2"),
                             lines: 1)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            if shown.count == 1 {
                Spacer(minLength: 0).frame(maxWidth: .infinity)
            }
        }
    }
}

// MARK: CardSection (single model family section)

struct CardSection: View {
    let card: CardModel
    let palette: Palette
    let single: Bool
    var expandedRows: Set<String> = []
    var ackedRows: Set<String> = []
    var onToggleExpand: ((String) -> Void)? = nil
    var onAckRow: ((String) -> Void)? = nil

    private var pixel: Bool { palette.skin == .pixel }
    private var indent: CGFloat { pixel ? 14 : 24 }
    private var markWidth: CGFloat { 12 }
    private var labelWidth: CGFloat { pixel ? 52 : 40 }
    private var secondary: Color { palette.color("Text2") }
    private var tertiary: Color { palette.color("Text3") }
    private var primary: Color { palette.color("Text") }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            headRow
            if single, let quota = card.quotaSources, !quota.sources.isEmpty {
                QuotaBrowView(quota: quota, id: card.id, swatch: card.swatch, defaultLook: card.defaultLook, palette: palette)
                    .padding(.top, 8)
            }
            if !card.taskRows.isEmpty {
                taskRowsView.padding(.leading, indent).padding(.top, 8)
            } else if card.loading {
                SkinText(pixel: pixel, text: AppStrings.t("Reading sessions…"), pixelSize: 13, size: 12, color: tertiary)
                    .padding(.leading, indent).padding(.top, 8)
            }
            if !card.warnings.isEmpty {
                warningsRow.padding(.leading, indent).padding(.top, 8)
            }
            if single, let tokens = card.tokens {
                TokenLineView(tokens: tokens, palette: palette, labelWidth: labelWidth)
                    .padding(.leading, indent).padding(.top, card.taskRows.isEmpty ? 8 : 12)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .fixedSize(horizontal: false, vertical: true)
    }

    /// Head: avatar + pure ModelDisplayName on the left (PlanChip sunk into QuotaBrow);
    /// urgent summary (when tasks exist) or away / Idle on the right.
    private var headRow: some View {
        HStack(spacing: 8) {
            HStack(spacing: 8) {
                if pixel {
                    Rectangle().fill(Color(hex: card.swatch)).frame(width: 6, height: 6).padding(.top, 1)
                } else {
                    FaceChip(swatch: card.swatch, size: 16)
                }
                SkinText(pixel: pixel, text: card.name, pixelSize: 13, size: 13, weight: .semibold, color: primary, lines: 1)
            }
            Spacer(minLength: 4)
            if !card.taskRows.isEmpty, let summary = card.taskSummary {
                SkinText(pixel: pixel, text: summary, pixelSize: 13, size: 12,
                         color: summaryInk(card.taskSummaryState), lines: 1)
            } else if !card.loading {
                SkinText(pixel: pixel, text: card.away ?? AppStrings.t("Idle"), pixelSize: 13, size: 12, color: tertiary, lines: 1)
            }
        }
    }

    private func summaryInk(_ state: String?) -> Color {
        switch state {
        case "error": return palette.color("Critical")
        case "waiting": return palette.color("Caution")
        default: return secondary
        }
    }

    private func stateInk(_ state: String) -> Color {
        switch state {
        case "needsYou": return palette.color("Caution")
        case "error": return palette.color("Critical")
        case "done": return palette.color("Success")
        default: return secondary
        }
    }

    private var taskRowsView: some View {
        VStack(alignment: .leading, spacing: 0) {
            ForEach(Array(card.taskRows.enumerated()), id: \.offset) { index, row in
                let prevIsHeader = index > 0 && card.taskRows[index - 1].kind == "hostGroupHeader"
                let top: CGFloat = index == 0 ? 0
                    : row.kind == "hostGroupHeader" ? 8
                    : prevIsHeader ? 4
                    : (row.isMain || row.kind == "moreConversations") ? 8 : 2
                rowView(row)
                    .padding(.leading, CGFloat(row.depth) * markWidth)
                    .padding(.top, top)
            }
        }
    }

    @ViewBuilder private func rowView(_ row: TaskRowModel) -> some View {
        switch row.kind {
        case "hostGroupHeader":
            SkinText(pixel: pixel, text: row.name, pixelSize: 13, size: 11,
                     weight: pixel ? .regular : .semibold, color: tertiary, lines: 1)
        case "task" where row.isMain:
            mainTaskRow(row)
        case "task":
            subTaskRow(row)
        default:
            SkinText(pixel: pixel, text: row.name, pixelSize: 13, size: 12, color: tertiary, lines: 1)
        }
    }

    private func mainTaskRow(_ row: TaskRowModel) -> some View {
        let ackKey = (row.canAck == true) ? row.ackKey : nil
        let isAcked = ackKey.map { ackedRows.contains($0) } ?? false
        return VStack(alignment: .leading, spacing: 2) {
            HStack(alignment: .center, spacing: 0) {
                if let key = ackKey, !key.isEmpty {
                    ackButton(row: row, ackKey: key, isAcked: isAcked)
                } else {
                    taskMarker(row.state).frame(width: markWidth, alignment: .leading)
                }
                // Use system font for task names under Pixel English so CJK titles render cleanly (D6).
                if pixel && !PixelFace.chinese {
                    Text(row.name).font(.system(size: 12, weight: .semibold)).foregroundColor(primary).lineLimit(1)
                        .padding(.leading, 2)
                } else {
                    SkinText(pixel: pixel, text: row.name, pixelSize: 13, size: 12, weight: .semibold, color: primary, lines: 1)
                        .padding(.leading, pixel ? 2 : 0)
                }
                Spacer(minLength: 4)
                if let badge = row.sourceBadge, !badge.isEmpty {
                    sourceBadgeView(badge)
                }
            }
            if let metrics = row.metrics, metrics.cache != nil || metrics.speed != nil {
                ViewThatFits(in: .horizontal) {
                    HStack(spacing: 8) {
                        activityText(row, withObject: false)
                        Spacer(minLength: 4)
                        metricsLine(metrics)
                    }
                    VStack(alignment: .leading, spacing: 1) {
                        activityText(row, withObject: false)
                        metricsLine(metrics)
                    }
                }
                .padding(.leading, markWidth)
            } else {
                activityText(row, withObject: true)
                    .padding(.leading, markWidth)
            }
            if let preview = row.replyPreview, !preview.isEmpty {
                replyPreviewButton(rowId: row.id, text: preview)
                    .padding(.leading, markWidth)
                    .padding(.top, 2)
            }
        }
        .opacity(isAcked ? 0.35 : 1.0)
    }

    /// Left-edge local ack checkbox (□ -> ✓) isolated from the preview expand hit area.
    private func ackButton(row: TaskRowModel, ackKey: String, isAcked: Bool) -> some View {
        let color = isAcked ? palette.color("Success") : stateInk(row.state)
        return Button(action: { onAckRow?(ackKey) }) {
            ackVisual(color: color, isAcked: isAcked)
                .frame(width: markWidth + 4, height: 16, alignment: .leading)
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .frame(width: markWidth, alignment: .leading)
        .help(AppStrings.t(isAcked ? "Marked as read" : "Mark as read"))
    }

    @ViewBuilder private func ackVisual(color: Color, isAcked: Bool) -> some View {
        if pixel {
            if isAcked {
                PixelIcon(name: "check", ink: color, cell: 1)
            } else {
                Rectangle().stroke(color, lineWidth: 2).frame(width: 8, height: 8)
            }
        } else {
            if isAcked {
                Image(systemName: "checkmark").font(.system(size: 9, weight: .bold)).foregroundColor(color)
            } else {
                RoundedRectangle(cornerRadius: 2).stroke(color, lineWidth: 1.5).frame(width: 9, height: 9)
            }
        }
    }

    /// Compact redacted reply preview: 2 lines by default, click to toggle 4 lines.
    private func replyPreviewButton(rowId: String, text: String) -> some View {
        let expanded = expandedRows.contains(rowId)
        let limit = expanded ? 4 : 2
        return Button(action: { onToggleExpand?(rowId) }) {
            replyPreviewText(text: text, limit: limit)
                .frame(maxWidth: .infinity, alignment: .leading)
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(AppStrings.t(expanded ? "Click to collapse" : "Click to expand"))
    }

    @ViewBuilder private func replyPreviewText(text: String, limit: Int) -> some View {
        if pixel && PixelFace.chinese {
            SkinText(pixel: true, text: text, pixelSize: 13, size: 11, color: tertiary, lines: limit)
                .fixedSize(horizontal: false, vertical: true)
        } else {
            Text(text)
                .font(.system(size: 11))
                .foregroundColor(tertiary)
                .lineLimit(limit)
                .truncationMode(.tail)
                .multilineTextAlignment(.leading)
                .fixedSize(horizontal: false, vertical: true)
        }
    }

    private func subTaskRow(_ row: TaskRowModel) -> some View {
        HStack(alignment: .center, spacing: 0) {
            taskMarker(row.state).frame(width: markWidth, alignment: .leading)
            if pixel && !PixelFace.chinese {
                Text(row.name).font(.system(size: 12)).foregroundColor(secondary).lineLimit(1)
                    .padding(.leading, 2)
            } else {
                SkinText(pixel: pixel, text: row.name, pixelSize: 13, size: 12,
                         color: pixel ? secondary : primary, lines: 1)
                    .padding(.leading, pixel ? 2 : 0)
            }
            Spacer(minLength: 8)
            SkinText(pixel: pixel, text: row.word, pixelSize: 13, size: 12, color: stateInk(row.state), lines: 1)
        }
    }

    @ViewBuilder private func activityText(_ row: TaskRowModel, withObject: Bool) -> some View {
        let said = row.activity ?? row.word
        let detail = withObject ? row.object : nil
        let color = stateInk(row.state)
        if pixel {
            let runs = detail.map { [PixelRun(text: said, color: color), PixelRun(text: " · " + $0, color: secondary)] }
                ?? [PixelRun(text: said, color: color)]
            PixelText(runs: runs, dip: 13, lines: 1)
        } else {
            (Text(said).foregroundColor(color) + Text(detail.map { " · " + $0 } ?? "").foregroundColor(secondary))
                .font(.system(size: 12))
                .lineLimit(1)
                .truncationMode(.tail)
        }
    }

    private func metricsLine(_ metrics: TaskMetricsModel) -> some View {
        HStack(spacing: 4) {
            if let cache = metrics.cache {
                SkinText(pixel: pixel, text: AppStrings.t("Cache"), pixelSize: 13, size: 11, color: tertiary, lines: 1)
                SkinText(pixel: pixel, text: "\(cache)%", pixelSize: 13, size: 11, color: secondary, lines: 1)
            }
            if metrics.cache != nil && metrics.speed != nil {
                SkinText(pixel: pixel, text: "·", pixelSize: 13, size: 11, color: tertiary, lines: 1)
            }
            if let speed = metrics.speed {
                let speedLabel = metrics.speedAveraged ? "~\(speed)" : speed
                SkinText(pixel: pixel, text: speedLabel, pixelSize: 13, size: 11, color: secondary, lines: 1)
                SkinText(pixel: pixel, text: "tok/s", pixelSize: 13, size: 11, color: tertiary, lines: 1)
            }
        }
        .fixedSize(horizontal: true, vertical: false)
    }

    private func sourceBadgeView(_ text: String) -> some View {
        SkinText(pixel: pixel, text: text, pixelSize: 13, size: 10, color: tertiary, lines: 1)
            .padding(.horizontal, pixel ? 4 : 5)
            .padding(.vertical, pixel ? 0 : 1)
            .overlay(
                pixel
                    ? AnyView(Rectangle().stroke(palette.color("LineSoft"), lineWidth: 1))
                    : AnyView(RoundedRectangle(cornerRadius: 4).stroke(palette.color("LineSoft"), lineWidth: 1))
            )
    }

    @ViewBuilder private func taskMarker(_ state: String) -> some View {
        let color = stateInk(state)
        if pixel {
            switch state {
            case "needsYou":
                Rectangle().stroke(color, lineWidth: 2).frame(width: 8, height: 8)
            case "error":
                PixelIcon(name: "warning", ink: color, cell: 1)
            case "done":
                PixelIcon(name: "check", ink: color, cell: 1)
            default:
                Rectangle().fill(secondary).frame(width: 6, height: 6)
            }
        } else {
            switch state {
            case "needsYou":
                Circle().stroke(color, lineWidth: 1.5).frame(width: 7, height: 7)
            case "error":
                Image(systemName: "exclamationmark.triangle.fill").font(.system(size: 9)).foregroundColor(color)
            case "done":
                Image(systemName: "checkmark").font(.system(size: 9, weight: .bold)).foregroundColor(color)
            default:
                Circle().fill(secondary).frame(width: 6, height: 6)
            }
        }
    }

    /// Independent secondary-ink warnings (never red — these are agent notices, not failed tasks).
    private var warningsRow: some View {
        HStack(alignment: .top, spacing: 6) {
            if pixel {
                PixelIcon(name: "warning", ink: secondary, cell: 1).padding(.top, 2)
            } else {
                Image(systemName: "exclamationmark.triangle").font(.system(size: 11)).foregroundColor(secondary).padding(.top, 2)
            }
            SkinText(pixel: pixel, text: card.warnings.joined(separator: " · "), pixelSize: 13, size: 12, color: secondary)
                .fixedSize(horizontal: false, vertical: true)
        }
    }
}

// MARK: TokenLineView

struct TokenLineView: View {
    let tokens: TokensModel
    let palette: Palette
    let labelWidth: CGFloat

    private var pixel: Bool { palette.skin == .pixel }
    private var primary: Color { palette.color("Text") }
    private var secondary: Color { palette.color("Text2") }
    private var tertiary: Color { palette.color("Text3") }

    var body: some View {
        HStack(alignment: .top, spacing: 8) {
            SkinText(pixel: pixel, text: tokens.label, pixelSize: 13, size: 12, color: secondary)
                .frame(width: labelWidth, alignment: .leading)
            if tokens.todayNumber.isEmpty {
                SkinText(pixel: pixel, text: tokens.today, pixelSize: 13, size: 12, color: tertiary)
            } else {
                ViewThatFits(in: .horizontal) {
                    EmphasisedText(pixel: pixel, phrase: "\(tokens.today) · \(tokens.month)",
                                   numbers: [tokens.todayNumber, tokens.monthNumber],
                                   strong: primary, base: secondary, pixelSize: 13, size: 12)
                        .fixedSize(horizontal: true, vertical: false)
                    VStack(alignment: .leading, spacing: 2) {
                        HStack {
                            SkinText(pixel: pixel, text: AppStrings.t("Today"), pixelSize: 13, size: 12, color: secondary)
                            Spacer(minLength: 4)
                            EmphasisedText(pixel: pixel, phrase: tokens.todayNumber, numbers: [tokens.todayNumber],
                                           strong: primary, base: primary, pixelSize: 13, size: 12)
                        }
                        HStack {
                            SkinText(pixel: pixel, text: AppStrings.t("This month"), pixelSize: 13, size: 12, color: secondary)
                            Spacer(minLength: 4)
                            EmphasisedText(pixel: pixel, phrase: tokens.monthNumber, numbers: [tokens.monthNumber],
                                           strong: primary, base: primary, pixelSize: 13, size: 12)
                        }
                    }
                }
            }
        }
    }
}

// MARK: PanelHead (all-agents card header)

struct PanelHeadView: View {
    let model: CardsModel
    let palette: Palette
    let width: CGFloat

    private var pixel: Bool { palette.skin == .pixel }

    private var summaryColor: Color {
        switch model.summaryState {
        case "error": return palette.color("Critical")
        case "waiting": return palette.color("Caution")
        default: return palette.color("Text2")
        }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 8) {
                ViewThatFits(in: .horizontal) {
                    SkinText(pixel: pixel, text: model.summary ?? AppStrings.t("All idle"), pixelSize: 13, size: 12, color: summaryColor, lines: 1)
                    SkinText(pixel: pixel, text: model.urgentSummary ?? model.summary ?? AppStrings.t("All idle"), pixelSize: 13, size: 12, color: summaryColor, lines: 1)
                }
                Spacer(minLength: 4)
                if let pinned = model.pinnedQuota {
                    SkinText(pixel: pixel, text: pinned.label, pixelSize: 13, size: 12, color: palette.color("Text3"), lines: 1)
                }
            }
            if let pinned = model.pinnedQuota, !pinned.quota.sources.isEmpty {
                QuotaBrowView(quota: pinned.quota, id: pinned.provider, swatch: pinned.swatch,
                              defaultLook: pinned.defaultLook, palette: palette, allowHeaders: false)
            }
        }
        .frame(width: width, alignment: .leading)
        .padding(.bottom, 10)
    }
}

// MARK: CardView

/// The hover card: sections in columns that fit the room, with 78% work-area max height and
/// internal scrolling when overflowing. A one-character card has a pointer/tail; the all-agents
/// card has a top PanelHead (cross-model summary + pinnedQuota) and a bottom spanning Total row.
struct CardView: View {
    let model: CardsModel
    let palette: Palette
    /// Columns of section indexes, chosen by CardPresenter.
    let columns: [[Int]]
    var tailY: CGFloat?
    var rightEdge = true
    var maxBodyHeight: CGFloat? = nil
    var expandedRows: Set<String> = []
    var ackedRows: Set<String> = []
    var onToggleExpand: ((String) -> Void)? = nil
    var onAckRow: ((String) -> Void)? = nil

    private var pixel: Bool { palette.skin == .pixel }
    private var pointed: Bool { model.cards.count == 1 }

    var column: CGFloat { CardMetrics.columnWidth(pixel) }

    var body: some View {
        let reach = CardMetrics.reach(pixel)
        let inset = CardMetrics.inset(pixel)
        let padH = CardMetrics.paddingH(pixel)
        let padTop = CardMetrics.paddingTop(pixel)
        let padBottom = CardMetrics.paddingBottom(pixel)
        let totalInnerWidth = CGFloat(columns.count) * column + CGFloat(max(0, columns.count - 1)) * (padH * 2 + (pixel ? 2 : 1))
        let isAllAgents = !pointed

        let inner = VStack(alignment: .leading, spacing: 0) {
            if isAllAgents && (model.summary != nil || model.pinnedQuota != nil) {
                PanelHeadView(model: model, palette: palette, width: column)
            }
            HStack(alignment: .top, spacing: 0) {
                ForEach(Array(columns.enumerated()), id: \.offset) { position, indexes in
                    if position > 0 { verticalRule }
                    VStack(alignment: .leading, spacing: 0) {
                        ForEach(Array(indexes.enumerated()), id: \.offset) { row, index in
                            if row > 0 { rule.padding(.vertical, pixel ? 9 : 10) }
                            CardSection(card: model.cards[index], palette: palette, single: pointed,
                                        expandedRows: expandedRows, ackedRows: ackedRows,
                                        onToggleExpand: onToggleExpand, onAckRow: onAckRow)
                        }
                    }
                    .frame(width: column, alignment: .topLeading)
                    .padding(.leading, position > 0 ? padH : 0)
                    .padding(.trailing, position < columns.count - 1 ? padH : 0)
                }
            }
            .fixedSize(horizontal: false, vertical: true)
            if isAllAgents, let total = model.totalTokens {
                rule.padding(.vertical, pixel ? 9 : 10)
                TokenLineView(tokens: total, palette: palette, labelWidth: pixel ? 52 : 40)
                    .frame(width: totalInnerWidth, alignment: .leading)
            }
        }

        return bodyContainer(inner: inner, totalInnerWidth: totalInnerWidth)
            .padding(.leading, padH).padding(.trailing, padH).padding(.top, padTop).padding(.bottom, padBottom)
            .background(plate)
            .padding(.leading, rightEdge ? 0 : reach).padding(.trailing, rightEdge ? reach : 0)
            .padding(inset)
    }

    @ViewBuilder private func bodyContainer<Content: View>(inner: Content, totalInnerWidth: CGFloat) -> some View {
        if let maxBodyHeight {
            ScrollView(.vertical, showsIndicators: true) {
                inner
            }
            .frame(width: totalInnerWidth, height: maxBodyHeight, alignment: .topLeading)
        } else {
            inner
        }
    }

    @ViewBuilder private var plate: some View {
        if pixel {
            PixelPlateBackground(palette: palette, pointerY: pointed ? tailY : nil, pointLeft: !rightEdge)
        } else {
            ClassicPlate(palette: palette, radius: 16, tailY: pointed ? tailY : nil, pointsRight: rightEdge)
        }
    }

    @ViewBuilder private var rule: some View {
        if pixel {
            DottedRule(color: palette.color("LineSoft"), vertical: false)
        } else {
            Rectangle().fill(palette.color("LineSoft")).frame(height: 1)
        }
    }

    @ViewBuilder private var verticalRule: some View {
        if pixel {
            DottedRule(color: palette.color("LineSoft"), vertical: true)
        } else {
            Rectangle().fill(palette.color("LineSoft")).frame(width: 1)
        }
    }
}

/// A faint dotted divider: one-cell dots, one cell apart.
struct DottedRule: View {
    let color: Color
    let vertical: Bool
    var dash: [CGFloat] = [2, 2]

    var body: some View {
        Canvas { context, size in
            var path = Path()
            if vertical {
                path.move(to: CGPoint(x: 1, y: 0)); path.addLine(to: CGPoint(x: 1, y: size.height))
            } else {
                path.move(to: CGPoint(x: 0, y: 1)); path.addLine(to: CGPoint(x: size.width, y: 1))
            }
            context.stroke(path, with: .color(color), style: StrokeStyle(lineWidth: 2, dash: dash))
        }
        .frame(width: vertical ? 2 : nil, height: vertical ? nil : 2)
    }
}

/// The plate and its soft tail as one outline, so the hairline runs round the tail and not across its base.
struct ClassicPlateShape: Shape {
    var radius: CGFloat
    var tailY: CGFloat?
    var pointsRight: Bool
    var half: CGFloat
    var reach: CGFloat

    func path(in rect: CGRect) -> Path {
        let r = min(radius, rect.height / 2)
        var p = Path()
        let l = rect.minX, t = rect.minY, rr = rect.maxX, b = rect.maxY
        // The tail's centre, clamped at the radius and half the base from the corners.
        let centre = tailY.map { min(max($0, r + half), max(r + half, rect.height - r - half)) + t }
        p.move(to: CGPoint(x: l + r, y: t))
        p.addLine(to: CGPoint(x: rr - r, y: t))
        p.addArc(tangent1End: CGPoint(x: rr, y: t), tangent2End: CGPoint(x: rr, y: t + r), radius: r)
        if pointsRight, let c = centre {
            p.addLine(to: CGPoint(x: rr, y: c - half))
            p.addQuadCurve(to: CGPoint(x: rr + reach, y: c - 1.2), control: CGPoint(x: rr + 3, y: c - 2))
            p.addQuadCurve(to: CGPoint(x: rr + reach, y: c + 1.2), control: CGPoint(x: rr + reach + 1.5, y: c))
            p.addQuadCurve(to: CGPoint(x: rr, y: c + half), control: CGPoint(x: rr + 3, y: c + 2))
        }
        p.addLine(to: CGPoint(x: rr, y: b - r))
        p.addArc(tangent1End: CGPoint(x: rr, y: b), tangent2End: CGPoint(x: rr - r, y: b), radius: r)
        p.addLine(to: CGPoint(x: l + r, y: b))
        p.addArc(tangent1End: CGPoint(x: l, y: b), tangent2End: CGPoint(x: l, y: b - r), radius: r)
        if !pointsRight, let c = centre {
            p.addLine(to: CGPoint(x: l, y: c + half))
            p.addQuadCurve(to: CGPoint(x: l - reach, y: c + 1.2), control: CGPoint(x: l - 3, y: c + 2))
            p.addQuadCurve(to: CGPoint(x: l - reach, y: c - 1.2), control: CGPoint(x: l - reach - 1.5, y: c))
            p.addQuadCurve(to: CGPoint(x: l, y: c - half), control: CGPoint(x: l - 3, y: c - 2))
        }
        p.addLine(to: CGPoint(x: l, y: t + r))
        p.addArc(tangent1End: CGPoint(x: l, y: t), tangent2End: CGPoint(x: l + r, y: t), radius: r)
        p.closeSubpath()
        return p
    }
}

/// Classic's paper plate: a rounded card with a hairline, the soft tail where
/// there is one, and the two shadows Windows gives it.
struct ClassicPlate: View {
    let palette: Palette
    var radius: CGFloat
    var tailY: CGFloat?
    var pointsRight: Bool

    var body: some View {
        let shape = ClassicPlateShape(radius: radius, tailY: tailY, pointsRight: pointsRight, half: radius > 12 ? 10 : 6, reach: radius > 12 ? 9 : 7)
        ZStack {
            shape.fill(palette.color("Paper"))
                .shadow(color: .black.opacity(palette.dark ? 0.45 : 0.13), radius: palette.dark ? 8 : 7, x: 0, y: 8)
                .shadow(color: .black.opacity(palette.dark ? 0.35 : 0.10), radius: 1, x: 0, y: 1)
            shape.stroke(palette.hairline, lineWidth: 1)
        }
    }
}
