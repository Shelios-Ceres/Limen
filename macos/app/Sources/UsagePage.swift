// Usage & cost (CostPage.cs + QuotaSection.cs parity): totals across six
// mutually exclusive model-family buckets, then one card per model for the
// chosen period with a chart, hero spend/tokens, top models, cold-start cache
// honesty (never fabricates $0.00), cross-day Awaiting sync, zero-history
// NoLogCard jumping to Sources, and official quota section below.
import SwiftUI

enum UsagePeriod: String, CaseIterable, Identifiable {
    case today, week, month
    var id: String { rawValue }
    var icon: String {
        switch self {
        case .today: return "clock"
        case .week: return "week"
        case .month: return "month"
        }
    }
    var key: String {
        switch self {
        case .today: return "Today"
        case .week: return "Last 7 days"
        case .month: return "This month"
        }
    }
}

struct UsagePage: View {
    @ObservedObject var store: SettingsStore
    @State private var period: UsagePeriod = .today

    var body: some View {
        let kit = Kit(store: store)
        let palette = store.palette
        PageTitle(store: store, key: "Usage & cost")
        let introBase = store.t("Estimated at API list prices from this computer's session logs — not a bill.")
        let intro = store.usage.map { introBase + " " + store.t("Prices as of {0}.", $0.pricesAsOf) } ?? introBase
        PageIntro(store: store, text: intro)
        HStack(alignment: .bottom, spacing: 14) {
            ForEach(UsagePeriod.allCases) { option in
                Button(action: { period = option }) {
                    if kit.pixel {
                        VStack(alignment: .leading, spacing: 3) {
                            HStack(spacing: 6) {
                                PixelIcon(name: option.icon, ink: period == option ? palette.color("Text") : palette.color("Text2"), cell: 2)
                                SkinText(pixel: true, text: store.t(option.key), pixelSize: 13, size: 13,
                                         color: period == option ? palette.color("Text") : palette.color("Text2"))
                            }
                            Rectangle().fill(period == option ? palette.color("Accent") : Color.clear).frame(height: 2)
                        }
                        .fixedSize()
                    } else {
                        Text(store.t(option.key)).font(kit.body())
                            .foregroundColor(period == option ? palette.color("OnAccent") : palette.color("Text"))
                            .padding(.horizontal, 12).padding(.vertical, 5)
                            .background(RoundedRectangle(cornerRadius: 6).fill(period == option ? palette.color("Accent") : palette.color("Field")))
                    }
                }
                .buttonStyle(.plain)
            }
            Spacer()
        }
        HStack(alignment: .top, spacing: 12) {
            VStack(alignment: .leading, spacing: 2) {
                SkinText(pixel: kit.pixel, text: store.t("{0} · Local time zone: {1}", periodCaption(), store.usage?.zone ?? ""), pixelSize: 13, size: 12, color: palette.color("Text2"))
                SkinText(pixel: kit.pixel, text: store.t("Today starts at this computer's midnight. Previous days stay in history."), pixelSize: 13, size: 12, color: palette.color("Text3"))
            }
            Spacer(minLength: 8)
            VStack(alignment: .trailing, spacing: 2) {
                KitButton(store: store, title: store.t("Scan now")) { store.send("rescan", [:]) }
                SkinText(pixel: kit.pixel, text: store.usage?.scannedAgo.map { store.t("Last scanned {0}", $0) } ?? store.t("Not scanned yet"), pixelSize: 13, size: 12, color: palette.color("Text3"))
            }
        }
        if let usage = store.usage {
            totals(usage, kit: kit, palette: palette)
            LazyVGrid(columns: [GridItem(.flexible(), spacing: 12, alignment: .top), GridItem(.flexible(), spacing: 12, alignment: .top)], spacing: 12) {
                ForEach(usage.models.filter { $0.shown }) { model in
                    if model.scanned && !model.hasHistory {
                        NoLogCard(store: store, model: model) {
                            store.page = .sources
                            store.refresh()
                        }
                    } else {
                        UsageModelCard(store: store, model: model, period: period)
                    }
                }
            }
        }
        quotaSection
    }

    private func slice(_ model: UsageModelData) -> PeriodUsage {
        switch period {
        case .today: return model.today
        case .week: return model.week
        case .month: return model.month
        }
    }

    private func periodCaption() -> String {
        guard let usage = store.usage else { return dateLine() }
        let shown = usage.models.filter { $0.shown }
        let slices = shown.map(slice)
        let anyFresh = slices.contains { !$0.stale && ($0.hasLiveSpend || $0.cachedOnly) }
        let anyStale = slices.contains { $0.stale }
        if !anyFresh && anyStale { return store.t("Awaiting sync") }
        return dateLine()
    }

    private func dateLine() -> String {
        let formatter = DateFormatter()
        formatter.dateFormat = "yyyy-MM-dd"
        let end = Date()
        let start: Date
        switch period {
        case .today: return formatter.string(from: end)
        case .week: start = Calendar.current.date(byAdding: .day, value: -6, to: end) ?? end
        case .month: start = Calendar.current.date(from: Calendar.current.dateComponents([.year, .month], from: end)) ?? end
        }
        return formatter.string(from: start) + " – " + formatter.string(from: end)
    }

    @ViewBuilder private func totals(_ usage: UsageModel, kit: Kit, palette: Palette) -> some View {
        let shown = usage.models.filter { $0.shown }
        let slices = shown.map { (model: $0, data: slice($0)) }
        let anyLiveSpend = slices.contains { $0.data.hasLiveSpend }
        let anyFreshTokens = slices.contains { !$0.data.stale && ($0.data.hasLiveSpend || $0.data.cachedOnly) }
        let anyStale = slices.contains { $0.data.stale }
        let spend = slices.filter { $0.model.dollars && $0.data.hasLiveSpend }.reduce(0.0) { $0 + $1.data.dollars }
        let tokens = slices.filter { !$0.data.stale }.reduce(Int64(0)) { $0 + $1.data.tokens }
        let busiest = slices.filter { !$0.data.stale }.max { $0.data.tokens < $1.data.tokens }
        let busiestTokens = busiest?.data.tokens ?? 0

        let liveSlices = slices.filter { $0.model.dollars && $0.data.hasLiveSpend }
        let activeLiveSlices = liveSlices.filter { $0.data.tokens > 0 || !$0.data.models.isEmpty }
        let allActiveUnpriced = !activeLiveSlices.isEmpty && activeLiveSlices.allSatisfy { $0.data.allUnpriced }
        let spendValue: String
        if !anyLiveSpend {
            spendValue = "—"
        } else if allActiveUnpriced {
            spendValue = store.t("Unpriced")
        } else {
            spendValue = money(spend)
        }
        let tokensValue = anyFreshTokens ? compact(tokens) : "—"
        let busiestValue = busiestTokens > 0 ? (busiest?.model.name ?? "—") : "—"
        let busiestCaption: String
        if busiestTokens > 0 {
            busiestCaption = store.t("{0} tokens", compact(busiestTokens))
        } else if !anyFreshTokens && anyStale {
            busiestCaption = store.t("Awaiting sync")
        } else if anyLiveSpend {
            busiestCaption = store.t("No activity yet")
        } else {
            busiestCaption = store.t("Not scanned yet")
        }

        HStack(alignment: .top, spacing: 10) {
            stat(store.t("Estimated cost"), spendValue, store.t("At API list prices"), kit: kit, palette: palette)
            stat(store.t("Tokens"), tokensValue, store.quota.tokenModeLabel, kit: kit, palette: palette)
            stat(store.t("Busiest model"), busiestValue, busiestCaption, kit: kit, palette: palette)
        }
        .fixedSize(horizontal: false, vertical: true)
    }

    private func stat(_ label: String, _ value: String, _ caption: String, kit: Kit, palette: Palette) -> some View {
        VStack(alignment: .leading, spacing: 3) {
            SkinText(pixel: store.skin == .pixel, text: label, pixelSize: 12, size: 12, weight: .regular, color: palette.color("Text2"))
            SkinText(pixel: store.skin == .pixel, text: value, pixelSize: 22, size: 22, weight: .semibold, color: palette.color("Text"))
            SkinText(pixel: store.skin == .pixel, text: caption, pixelSize: 11, size: 11, weight: .regular, color: palette.color("Text3")).fixedSize(horizontal: false, vertical: true)
        }
        .padding(14).frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .modifier(CardSurface(store: store))
    }

    private var quotaSection: some View {
        VStack(alignment: .leading, spacing: 10) {
            SectionLabel(store: store, text: store.t("Quota"))
            PageIntro(store: store, text: store.t("Each app's own quota report, refreshed on the interval below"))
            if let quotas = store.usage?.quotas, !quotas.isEmpty {
                ForEach(quotas) { card in
                    UsageQuotaSummaryCard(store: store, card: card)
                }
            } else {
                SkinText(pixel: store.skin == .pixel,
                         text: store.t("No quota to show yet. Claude, Codex, Kimi and Antigravity show theirs here once detected and synced."),
                         pixelSize: 12, size: 12, color: store.palette.color("Text3"))
                    .fixedSize(horizontal: false, vertical: true)
            }
            if let quota = store.settings?.quota {
                SettingRow(store: store, glyph: "E895", symbol: "clock.arrow.circlepath", title: store.t("Refresh interval"), subtitle: store.t("Providers rate-limit their usage endpoints, so nothing shorter than five minutes is offered")) {
                    KitMenu(store: store, options: quota.presets.map { store.t("Every {0} minutes", $0 / 60) }, selected: quota.presets.firstIndex(of: quota.interval) ?? 0) { index in
                        store.send("set", ["interval": quota.presets[index]])
                    }
                }
                SettingRow(store: store, glyph: "E9D2", symbol: "percent", title: store.t("Quota shows"), subtitle: store.t("How the bars and percentages read on the drawer's cards and in Settings")) {
                    KitMenu(store: store, options: [store.t("Used"), store.t("Remaining")], selected: quota.showsRemaining ? 1 : 0) { index in
                        store.send("set", ["showsRemaining": index == 1])
                    }
                }
                SectionLabel(store: store, text: store.t("Tokens"))
                SettingRow(store: store, glyph: "E8EF", symbol: "number", title: store.t("Token counting"), subtitle: store.t("Excludes cache reads; new input written to cache still counts. History is kept.")) {
                    KitMenu(store: store, options: [store.t("All tokens (including cache)"), store.t("Input + output (excluding cache reads)")], selected: quota.tokenMode == "all" ? 0 : 1) { index in
                        store.send("set", ["tokenMode": index == 0 ? "all" : "billable"])
                    }
                }
            }
        }
    }
}

struct UsageQuotaSummaryCard: View {
    @ObservedObject var store: SettingsStore
    let card: UsageQuotaCard

    var body: some View {
        let kit = Kit(store: store)
        let palette = store.palette
        let faceId = card.id == "cursor" ? "grok" : card.id
        let ink = palette.agentInk(id: faceId, swatch: card.swatch, defaultLook: card.defaultLook)
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 8) {
                SkinText(pixel: kit.pixel, text: card.name, pixelSize: 13, size: 13, weight: .semibold, color: palette.color("Text"))
                if let plan = card.plan, !plan.isEmpty {
                    SkinText(pixel: kit.pixel, text: plan, pixelSize: 13, size: 10, weight: .semibold, color: kit.pixel ? ink : palette.color("Text"))
                        .padding(.horizontal, 6).padding(.vertical, 1)
                        .background(kit.pixel ? AnyView(Rectangle().fill(palette.tint(card.swatch))) : AnyView(Capsule().fill(palette.tint(card.swatch))))
                }
                Spacer(minLength: 4)
                SkinText(pixel: kit.pixel, text: card.status, pixelSize: 12, size: 12, color: palette.color("Text3"))
            }
            ForEach(Array(card.meters.enumerated()), id: \.offset) { _, meter in
                let warn = (meter.used ?? 0) >= 0.9
                HStack(spacing: 10) {
                    VStack(alignment: .leading, spacing: 1) {
                        SkinText(pixel: kit.pixel, text: meter.title ?? meter.label, pixelSize: 12, size: 12, color: palette.color("Text"))
                        if let resets = meter.resets, !resets.isEmpty {
                            SkinText(pixel: kit.pixel, text: resets, pixelSize: 11, size: 11, color: palette.color("Text3"))
                        }
                    }
                    Spacer(minLength: 8)
                    if kit.pixel {
                        PixelBar(share: meter.shown, color: warn ? palette.color("Critical") : ink, blocks: 24)
                    } else {
                        ClassicBar(share: meter.shown, color: warn ? palette.color("Critical") : ink, track: palette.tint(card.swatch)).frame(width: 140)
                    }
                    SkinText(pixel: kit.pixel, text: meter.value, pixelSize: 12, size: 12,
                             weight: warn && !kit.pixel ? .semibold : .regular,
                             color: warn ? palette.color("Critical") : palette.color("Text2"))
                        .frame(minWidth: kit.pixel ? 58 : 40, alignment: .trailing)
                }
            }
            if let note = card.note, !note.isEmpty {
                SkinText(pixel: kit.pixel, text: note, pixelSize: 12, size: 11, color: palette.color("Text3"))
            }
            if let warning = card.warning, !warning.isEmpty {
                SkinText(pixel: kit.pixel, text: warning, pixelSize: 12, size: 11, color: palette.color("Text2"))
            }
        }
        .padding(14).frame(maxWidth: .infinity, alignment: .leading)
        .modifier(CardSurface(store: store))
    }
}

/// Zero-history scanned model card (CostPage.NoLogCard parity) with jump to Sources.
struct NoLogCard: View {
    @ObservedObject var store: SettingsStore
    let model: UsageModelData
    let openSources: () -> Void

    var body: some View {
        let kit = Kit(store: store)
        let palette = store.palette
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                AgentFace(id: model.id, look: model.look, swatch: model.swatch, skin: kit.pixel ? .pixel : .classic, size: kit.pixel ? 20 : 22)
                SkinText(pixel: kit.pixel, text: model.name, pixelSize: 14, size: 14, weight: .semibold, color: palette.color("Text"))
                Spacer()
            }
            SkinText(pixel: kit.pixel, text: store.t("{0} has no conversations to count yet.", model.name), pixelSize: 12, size: 12, color: palette.color("Text2"))
                .fixedSize(horizontal: false, vertical: true)
            KitButton(store: store, title: store.t("See its quota on the Sources page")) { openSources() }
        }
        .padding(16).frame(maxWidth: .infinity, alignment: .leading)
        .modifier(CardSurface(store: store))
    }
}

func compact(_ tokens: Int64) -> String {
    let value = Double(tokens)
    switch value {
    case 1_000_000_000...: return String(format: "%.1fB", value / 1_000_000_000)
    case 1_000_000...: return String(format: "%.1fM", value / 1_000_000)
    case 10_000...: return String(format: "%.0fK", value / 1_000)
    case 1_000...: return String(format: "%.1fK", value / 1_000)
    default: return "\(tokens)"
    }
}

func money(_ dollars: Double) -> String { String(format: "$%.2f", dollars) }

struct UsageModelCard: View {
    @ObservedObject var store: SettingsStore
    let model: UsageModelData
    let period: UsagePeriod

    var body: some View {
        let kit = Kit(store: store)
        let palette = store.palette
        let identity = palette.agentInk(id: model.id, swatch: model.swatch, defaultLook: model.defaultLook)
        let data = slice()
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                AgentFace(id: model.id, look: model.look, swatch: model.swatch, skin: kit.pixel ? .pixel : .classic, size: kit.pixel ? 20 : 22)
                SkinText(pixel: kit.pixel, text: model.name, pixelSize: 14, size: 14, weight: .semibold, color: palette.color("Text"))
                Spacer()
                if data.hasLiveSpend || data.cachedOnly {
                    hero(data, kit: kit, palette: palette)
                } else {
                    SkinText(pixel: kit.pixel, text: "—", pixelSize: 20, size: 22, weight: .semibold, color: palette.color("Text3"))
                }
            }
            if data.stale {
                SkinText(pixel: kit.pixel, text: store.t("Awaiting sync"), pixelSize: 12, size: 12, color: palette.color("Text3"))
            } else if data.cachedOnly {
                SkinText(pixel: kit.pixel, text: store.t("Not scanned yet"), pixelSize: 12, size: 12, color: palette.color("Text3"))
            } else if !model.scanned {
                SkinText(pixel: kit.pixel, text: store.t("Not scanned yet"), pixelSize: 12, size: 12, color: palette.color("Text3"))
            } else {
                let (values, tokenFallback) = series()
                if values.contains(where: { $0 > 0 }) {
                    if tokenFallback {
                        SkinText(pixel: kit.pixel, text: store.t(period == .today ? "Tokens per hour (unpriced)" : "Tokens per day (unpriced)"),
                                 pixelSize: 12, size: 11, color: palette.color("Text3"))
                    }
                    if kit.pixel {
                        BlockChart(values: values, color: identity, baseline: palette.color("Disabled"))
                    } else {
                        BarChart(values: values, color: identity, track: palette.tint(model.swatch), pixel: false)
                    }
                }
                if period == .today && !data.models.isEmpty {
                    SkinText(pixel: kit.pixel, text: store.t("Models, last 5 hours"), pixelSize: 13, size: 12, color: palette.color("Text2"))
                }
                if data.models.isEmpty {
                    SkinText(pixel: kit.pixel, text: store.t("No sessions in this period"), pixelSize: 12, size: 12, weight: .regular, color: palette.color("Text3"))
                } else {
                    ForEach(Array(data.models.enumerated()), id: \.offset) { _, row in
                        HStack {
                            SkinText(pixel: kit.pixel, text: row.name, pixelSize: 12, size: 12, weight: .regular, color: palette.color("Text"), lines: 1)
                            Spacer()
                            let price = !model.dollars ? "" : row.unpriced ? "  ·  " + store.t("no price")
                                : "  ·  " + money(row.dollars) + (row.free == true ? " " + store.t("free") : "")
                            SkinText(pixel: kit.pixel, text: compact(row.tokens) + price, pixelSize: 12, size: 12, weight: .regular, color: palette.color("Text2"))
                        }
                    }
                }
            }
        }
        .padding(16).frame(maxWidth: .infinity, alignment: .leading)
        .modifier(CardSurface(store: store))
    }

    private func slice() -> PeriodUsage {
        switch period {
        case .today: return model.today
        case .week: return model.week
        case .month: return model.month
        }
    }

    /// Chart series: prefers priced dollars, falls back to tokens when unpriced.
    private func series() -> (values: [Double], tokenFallback: Bool) {
        let dollarValues: [Double]
        let tokenValues: [Double]
        switch period {
        case .today:
            dollarValues = differences(model.hourlyDollars)
            tokenValues = model.hourly
        case .week:
            dollarValues = model.days.map { $0.dollars }
            tokenValues = model.days.map { Double($0.tokens) }
        case .month:
            dollarValues = model.monthDays.map { $0.dollars }
            tokenValues = model.monthDays.map { Double($0.tokens) }
        }
        if model.dollars && dollarValues.contains(where: { $0 > 0 }) {
            return (dollarValues, false)
        }
        if tokenValues.contains(where: { $0 > 0 }) {
            return (tokenValues, model.dollars)
        }
        return ([], false)
    }

    private func differences(_ cumulative: [Double]) -> [Double] {
        var previous = 0.0
        return cumulative.map { value in defer { previous = value }; return max(0, value - previous) }
    }

    /// Cold-start disk cache keeps dollar headline as "—" (never fabricates $0.00);
    /// all-unpriced live spend displays "Unpriced".
    private func hero(_ data: PeriodUsage, kit: Kit, palette: Palette) -> some View {
        let headline: String
        if data.cachedOnly || !data.hasLiveSpend {
            headline = "—"
        } else if data.allUnpriced {
            headline = store.t("Unpriced")
        } else {
            headline = model.dollars ? money(data.dollars) : compact(data.tokens)
        }
        return VStack(alignment: .trailing, spacing: 1) {
            SkinText(pixel: kit.pixel, text: headline, pixelSize: 20, size: 22,
                     weight: .semibold, color: data.hasLiveSpend ? palette.color("Text") : palette.color("Text3"))
            SkinText(pixel: kit.pixel, text: store.t("{0} tokens", compact(data.tokens)),
                     pixelSize: 13, size: 12, color: palette.color("Text2"))
        }
    }
}
