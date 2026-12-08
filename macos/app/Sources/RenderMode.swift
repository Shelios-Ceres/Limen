// `Limen --render <folder>`: draws the app's screens offscreen from
// synthetic data and writes PNGs, so the design chats can check them next to
// the Windows renders and CI can prove the drawing works with no screen. No
// Core, no agent, no network and nothing of the user's is read.
import AppKit
import SwiftUI

enum RenderMode {
    @MainActor
    static func run(into folder: String) {
        let url = URL(fileURLWithPath: folder)
        try? FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
        PixelFace.register()
        RenderFlags.offscreen = true
        PixelFace.scale = 2
        NSLog("render: pixel face \(PixelFace.family ?? "missing")")
        var written = 0
        func save(_ image: NSImage?, _ name: String) {
            guard let image, let tiff = image.tiffRepresentation, let rep = NSBitmapImageRep(data: tiff),
                  let png = rep.representation(using: .png, properties: [:]) else {
                NSLog("render: \(name) failed")
                return
            }
            try? png.write(to: url.appendingPathComponent(name))
            written += 1
        }

        for theme in ["pixel", "classic"] {
            save(botSheet(theme: theme), "bots-\(theme).png")
        }
        // The cards and bubbles in both languages: the words come from Core's table in the language set, so the Chinese reads as the app does.
        for zh in [false, true] {
            AppController.shared.bridge?.request("set", ["language": zh ? "zh" : "en"])
            PixelFace.chinese = zh
            RenderText.chinese = zh
            AppStrings.loadNow(chinese: zh)
            for skin in [Skin.pixel, Skin.classic] {
                for dark in [false, true] {
                    let tag = "\(skin == .pixel ? "pixel" : "classic")-\(dark ? "dark" : "light")" + (zh ? "-zh" : "")
                    let palette = Palette(skin: skin, dark: dark)
                    save(snapshot(placedScene(palette: palette, cards: Sample.cards([Sample.claude(skin)]), bubble: RenderText.t("Done — your turn!")), dark: dark), "scene-one-\(tag).png")
                    save(snapshot(placedScene(palette: palette, cards: Sample.cards(Sample.all(skin)), bubble: nil), dark: dark), "scene-all-\(tag).png")
                    save(snapshot(bubbles(palette: palette), dark: dark), "bubbles-\(tag).png")
                }
            }
        }
        AppController.shared.bridge?.request("set", ["language": "en"])
        PixelFace.chinese = false
        RenderText.chinese = false
        AppStrings.loadNow(chinese: false)
        for pixel in [true, false] {
            for dark in [false, true] {
                for scale in [1, 2] {
                    save(menuBarStrip(pixel: pixel, dark: dark, scale: scale), "menubar-\(pixel ? "pixel" : "classic")-\(dark ? "dark" : "light")-\(scale)x.png")
                }
            }
        }
        for pixel in [true, false] {
            for dark in [false, true] {
                for film in ["reveal", "hide", "lift-drop", "refuse", "flip"] where !(pixel && film == "flip") {
                    save(RenderFilm.sheet(film, pixel: pixel, dark: dark), "film-\(film)-\(pixel ? "pixel" : "classic")-\(dark ? "dark" : "light").png")
                }
            }
        }
        RenderSettings.run(into: url, save: save)
        NSLog("render: wrote \(written) images to \(folder)")
    }

    // MARK: SwiftUI → PNG

    @MainActor
    private static func snapshot<V: View>(_ view: V, dark: Bool) -> NSImage? {
        let backdrop = dark ? Color(hex: 0x1C1C20) : Color(hex: 0xC9CDD4)
        let framed = ZStack { backdrop; view }.fixedSize()
        let renderer = ImageRenderer(content: framed)
        renderer.scale = 2
        return renderer.nsImage
    }

    /// The menu-bar icon on a bar, at 1x or 2x, tinted as the system tints a template.
    @MainActor
    private static func menuBarStrip(pixel: Bool, dark: Bool, scale: Int) -> NSImage? {
        let icon = MenuBarIcon.image(pixel: pixel)
        let width = 120 * scale, height = 24 * scale
        guard let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: width, pixelsHigh: height, bitsPerSample: 8, samplesPerPixel: 4,
                                         hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0),
              let context = NSGraphicsContext(bitmapImageRep: rep) else { return nil }
        NSGraphicsContext.saveGraphicsState()
        NSGraphicsContext.current = context
        (dark ? NSColor(white: 0.16, alpha: 1) : NSColor(white: 0.93, alpha: 1)).setFill()
        NSRect(x: 0, y: 0, width: width, height: height).fill()
        let tint: NSColor = dark ? .white : .black
        let tinted = NSImage(size: icon.size, flipped: false) { rect in
            icon.draw(in: rect)
            tint.set()
            rect.fill(using: .sourceAtop)
            return true
        }
        let s = CGFloat(scale)
        tinted.draw(in: NSRect(x: 50 * s, y: (24 * s - icon.size.height * s) / 2, width: icon.size.width * s, height: icon.size.height * s))
        // A system icon beside it, for scale.
        if let system = NSImage(systemSymbolName: "wifi", accessibilityDescription: nil)?.withSymbolConfiguration(.init(pointSize: 13, weight: .regular)) {
            let beside = NSImage(size: system.size, flipped: false) { rect in
                system.draw(in: rect)
                tint.set()
                rect.fill(using: .sourceAtop)
                return true
            }
            beside.draw(in: NSRect(x: 76 * s, y: (24 * s - beside.size.height * s) / 2, width: beside.size.width * s, height: beside.size.height * s))
        }
        NSGraphicsContext.restoreGraphicsState()
        let image = NSImage(size: NSSize(width: width, height: height))
        image.addRepresentation(rep)
        return image
    }

    // MARK: Scenes

    /// The drawer, its card and a bubble placed by the same functions the real drawer uses: a screen
    /// 800 x 380 with the column on its right edge, the card at the first character, the bubble at the last.
    @MainActor
    private static func placedScene(palette: Palette, cards: CardsModel, bubble: String?) -> some View {
        let pixel = palette.skin == .pixel
        let area = NSRect(x: 0, y: 0, width: 800, height: cards.cards.count > 1 ? 700 : 380)
        let count = 4
        let panelHeight = 24 + CGFloat(count) * 44 + CGFloat(count - 1) * 10
        let panelTop: CGFloat = cards.cards.count > 1 ? 230 : 70
        let panelX = area.maxX - 56
        func anchor(_ index: Int) -> NSRect {
            NSRect(x: panelX + 6, y: area.maxY - (panelTop + 12 + CGFloat(index) * 54) - 44, width: 44, height: 44)
        }
        let single = cards.cards.count == 1
        let cardAnchor = single ? anchor(0) : NSRect(x: panelX + 6, y: area.maxY - panelTop - panelHeight / 2 - 22, width: 44, height: 44)
        let columns = CardPresenter.columns(cards, pixel: pixel, area: area, anchor: cardAnchor, rightEdge: true)
        let cardSize = NSHostingView(rootView: CardView(model: cards, palette: palette, columns: columns, tailY: nil, rightEdge: true)).fittingSize
        let cardPlace = CardPresenter.placement(size: cardSize, anchor: cardAnchor, area: area, rightEdge: true, pixel: pixel)
        let backdrop = palette.dark ? Color(hex: 0x1C1C20) : Color(hex: 0xC9CDD4)
        var bubbleView: AnyView?
        if let bubble {
            let probe = BubbleView(line: bubble, kind: "done", swatch: 0xD97757, palette: palette, rightEdge: true, tailY: 0)
            let size = NSHostingView(rootView: probe).fittingSize
            let place = BubblePresenter.placement(size: size, anchor: anchor(3), area: area, rightEdge: true, pixel: pixel)
            bubbleView = AnyView(BubbleView(line: bubble, kind: "done", swatch: 0xD97757, palette: palette, rightEdge: true, tailY: place.tailY)
                .offset(x: place.origin.x, y: area.height - (place.origin.y + size.height)))
        }
        return ZStack(alignment: .topLeading) {
            backdrop
            DrawerColumn(pixel: pixel, count: count).offset(x: panelX, y: panelTop)
            CardView(model: cards, palette: palette, columns: columns, tailY: single ? cardPlace.tailY : nil, rightEdge: true)
                .offset(x: cardPlace.origin.x, y: area.height - (cardPlace.origin.y + cardSize.height))
            if let bubbleView { bubbleView }
        }
        .frame(width: area.width, height: area.height, alignment: .topLeading)
    }

    /// A bit of desktop: the card (or cards) beside the drawer column, a bubble beside the top character.
    private static func scene(palette: Palette, cards: CardsModel, columns: [[Int]], bubble: String?) -> some View {
        let pixel = palette.skin == .pixel
        return HStack(alignment: .center, spacing: 0) {
            CardView(model: cards, palette: palette, columns: columns, tailY: 60, rightEdge: true)
            if let bubble {
                BubbleView(line: bubble, kind: "done", swatch: 0xD97757, palette: palette, rightEdge: true, tailY: 22)
            }
            DrawerColumn(pixel: pixel, count: min(cards.cards.count == 1 ? 4 : 6, 6))
        }
        .padding(24)
    }

    private static func bubbles(palette: Palette) -> some View {
        VStack(alignment: .trailing, spacing: 6) {
            BubbleView(line: RenderText.t("Done — your turn!"), kind: "done", swatch: 0xD97757, palette: palette, rightEdge: true, tailY: 22)
            BubbleView(line: RenderText.t("Can I run this? Needs your OK."), kind: "waiting", swatch: 0x5AA8F0, palette: palette, rightEdge: true, tailY: 22)
            BubbleView(line: RenderText.t("{0} sessions need you.", "3"), kind: "waiting", swatch: 0x4285F4, palette: palette, rightEdge: true, tailY: 22)
            BubbleView(line: RenderText.t("Something broke…"), kind: "error", swatch: 0xE05C4B, palette: palette, rightEdge: true, tailY: 22)
            BubbleView(line: RenderText.t("Locked in place.\nRight-click to unlock."), kind: "plain", swatch: 0xD97757, palette: palette, rightEdge: true, tailY: 22)
        }
        .padding(16)
    }

    // MARK: The characters

    /// Every state of every character in a set, as the engine draws it after a short run.
    @MainActor
    private static func botSheet(theme: String) -> NSImage? {
        guard let engine = try? CharacterEngine(theme: theme, directory: AppController.enginesDirectory()) else {
            NSLog("render: engine \(theme) did not load")
            return nil
        }
        let kinds = ["claude", "codex", "antigravity", "grok", "kimi", "deepseek"]
        let states = ["idle", "thinking", "reading", "writing", "running", "asking", "approving", "finished", "failed", "offline", "sleeping", "resting"]
        var indexes: [Int] = []
        for (position, kind) in kinds.enumerated() {
            indexes.append(engine.addBot(kind: kind, tempo: 1, seed: 7 + position * 13, look: ""))
        }
        let cell = 52
        let scale = 2
        let width = (states.count + 1) * cell * scale, height = kinds.count * cell * scale
        let space = CGColorSpace(name: CGColorSpace.sRGB)!
        guard let ctx = CGContext(data: nil, width: width, height: height, bitsPerComponent: 8, bytesPerRow: width * 4,
                                  space: space, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return nil }
        ctx.setFillColor(CGColor(srgbRed: 0.93, green: 0.92, blue: 0.9, alpha: 1))
        ctx.fill(CGRect(x: 0, y: 0, width: width, height: height))
        let canvas = SvgCanvas()
        for (column, state) in states.enumerated() {
            for index in indexes where engine.draws(state) || state == "idle" { engine.setState(index, state, phase: 0) }
            var frames: [EngineFrame?] = []
            for _ in 0..<8 { frames = engine.tick([Double?](repeating: 0.1, count: kinds.count), size: 44) }
            for (row, index) in indexes.enumerated() {
                guard let frame = frames[index] else { continue }
                ctx.saveGState()
                ctx.translateBy(x: CGFloat((column + 1) * cell * scale + 4 * scale), y: CGFloat((kinds.count - row) * cell * scale - 4 * scale))
                ctx.scaleBy(x: CGFloat(scale), y: -CGFloat(scale))
                try? canvas.render(svg: frame.svg, into: ctx, antialias: theme != "pixel")
                ctx.restoreGState()
            }
        }
        guard let image = ctx.makeImage() else { return nil }
        return NSImage(cgImage: image, size: NSSize(width: width / scale, height: height / scale))
    }
}

/// The drawer column of round characters, each in its default look at rest.
struct DrawerColumn: View {
    let pixel: Bool
    let count: Int

    var body: some View {
        let kinds = ["claude", "codex", "antigravity", "grok", "kimi", "deepseek"]
        VStack(spacing: 10) {
            ForEach(0..<min(count, kinds.count), id: \.self) { index in
                if let image = DrawerColumn.bot(kind: kinds[index], pixel: pixel, index: index) {
                    Image(decorative: image, scale: 2).interpolation(pixel ? .none : .high).frame(width: 44, height: 44)
                } else {
                    Circle().fill(Color.gray).frame(width: 44, height: 44)
                }
            }
        }
        .padding(.vertical, 12).padding(.horizontal, 6)
    }

    static func bot(kind: String, pixel: Bool, index: Int, scale: Int = 2, look: String = "") -> CGImage? {
        guard let engine = try? CharacterEngine(theme: pixel ? "pixel" : "classic", directory: AppController.enginesDirectory()) else { return nil }
        let bot = engine.addBot(kind: kind, tempo: 1, seed: 7 + index * 13, look: look)
        var svg: String?
        for _ in 0..<6 { svg = engine.tick([Double?](repeating: 0.1, count: 1), size: 44).first.flatMap { $0 }?.svg }
        guard let svg else { return nil }
        _ = bot
        let side = 88
        let space = CGColorSpace(name: CGColorSpace.sRGB)!
        guard let ctx = CGContext(data: nil, width: side, height: side, bitsPerComponent: 8, bytesPerRow: side * 4, space: space,
                                  bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return nil }
        ctx.translateBy(x: 0, y: CGFloat(side))
        ctx.scaleBy(x: 2, y: -2)
        try? SvgCanvas().render(svg: svg, into: ctx, antialias: !pixel)
        return ctx.makeImage()
    }
}

/// The worn look's id and colour for each agent, as Core's LookCatalog has them (the defaults).
enum SampleLooks {
    static func look(_ id: String, _ skin: Skin) -> (id: String, swatch: UInt32) {
        let pixel: [String: (String, UInt32)] = ["claude": ("clawd", 0xD77757), "codex": ("notebook", 0x9EA1AB), "antigravity": ("balloon", 0x3D7BF5),
                                                  "kimi": ("blob", 0x2B8BFF), "grok": ("ring", 0x0B0B0C), "deepseek": ("whale", 0x4D6BFE)]
        let classic: [String: (String, UInt32)] = ["claude": ("succulent", 0xD97757), "codex": ("desk-computer", 0x2D8CFF), "antigravity": ("flying-saucer", 0x8E63F5),
                                                    "kimi": ("astronaut-helmet", 0x1D4E9E), "grok": ("ringed-planet", 0x6E7480), "deepseek": ("submarine", 0x4D6BFE)]
        let pair = (skin == .pixel ? pixel : classic)[id] ?? ("", 0x888888)
        return (pair.0, pair.1)
    }
}

/// The words of the render fixtures: resolved through Core's L10n table in both English and Chinese.
enum RenderText {
    static var chinese = false
    private static var cache: [String: String] = [:]

    static func t(_ key: String, _ arguments: String...) -> String {
        let cacheKey = "\(chinese ? "zh" : "en")|\(key)"
        var text: String
        if let known = cache[cacheKey] {
            text = known
        } else if let reply = AppController.shared.bridge?.request("tr", ["keys": [key]]),
                  let value = (reply["strings"] as? [String: String])?[key] {
            text = value
            cache[cacheKey] = value
        } else {
            text = key
        }
        for (index, argument) in arguments.enumerated() { text = text.replacingOccurrences(of: "{\(index)}", with: argument) }
        return text
    }
}

/// Synthetic cards, as Core would send them under the Model-First contract.
enum Sample {
    static func cards(_ list: [CardModel]) -> CardsModel {
        let isAll = list.count > 1
        let pinned: PinnedQuotaModel? = isAll ? list.first.flatMap { first in
            first.quotaSources.map { PinnedQuotaModel(provider: first.id, label: first.name, swatch: first.swatch, defaultLook: first.defaultLook, quota: $0) }
        } : nil
        let total: TokensModel? = isAll ? TokensModel(
            label: RenderText.t("Total"),
            today: RenderText.t("today") + " 1.5M",
            todayNumber: "1.5M",
            month: RenderText.t("{0} this month", "60.9M"),
            monthNumber: "60.9M"
        ) : nil
        return CardsModel(
            pixel: false,
            summary: isAll ? RenderText.t("{0} need you", "1") + " · " + RenderText.t("{0} running (tasks)", "2") : nil,
            urgentSummary: isAll ? RenderText.t("{0} need you", "1") : nil,
            summaryState: isAll ? "waiting" : nil,
            pinnedQuota: pinned,
            totalTokens: total,
            cards: list
        )
    }

    static func claude(_ skin: Skin) -> CardModel {
        let look = SampleLooks.look("claude", skin)
        return CardModel(
            id: "claude", name: "Claude", swatch: look.swatch, look: look.id, defaultLook: true,
            phase: RenderText.t("Running commands"), detail: "Bash", away: nil, loading: false,
            taskSummary: RenderText.t("{0} running (tasks)", "2"), taskSummaryState: "running",
            taskRows: [
                TaskRowModel(id: "host:claude", kind: "hostGroupHeader", depth: 0, name: "Claude", state: "running", word: "", activity: nil, object: nil, sourceBadge: nil, metrics: nil),
                TaskRowModel(id: "s1", kind: "task", depth: 0, name: "Refactor bridge contract", state: "running", word: RenderText.t("Running commands (short)"),
                             activity: RenderText.t("Running commands (card)"), object: "Bash", sourceBadge: nil,
                             metrics: TaskMetricsModel(cache: 92, speed: "41", speedAveraged: false)),
                TaskRowModel(id: "s1/sub1", kind: "task", depth: 1, name: "Run unit tests", state: "running", word: RenderText.t("Working (short)"), activity: nil, object: nil, sourceBadge: nil, metrics: nil),
            ],
            quotaSources: QuotaSourcesModel(
                showsSourceHeaders: true, stale: false,
                sources: [
                    QuotaSourceModel(poolId: "claude", sourceLabel: "Claude", plan: "MAX", isNativeDirect: true, stale: false,
                                     windows: [
                                         QuotaWindowModel(label: RenderText.t("5h (card)"), value: "62%", ratio: 0.62, used: 0.38, warn: false),
                                         QuotaWindowModel(label: RenderText.t("Wk"), value: "88%", ratio: 0.88, used: 0.12, warn: false),
                                     ]),
                    QuotaSourceModel(poolId: "agy-3p", sourceLabel: "Antigravity", plan: nil, isNativeDirect: false, stale: false,
                                     windows: [
                                         QuotaWindowModel(label: RenderText.t("5h (card)"), value: "75%", ratio: 0.75, used: 0.25, warn: false),
                                         QuotaWindowModel(label: RenderText.t("Wk"), value: "90%", ratio: 0.90, used: 0.10, warn: false),
                                     ]),
                ]
            ),
            warnings: [],
            tokens: TokensModel(label: RenderText.t("Tokens"), today: RenderText.t("today") + " 1.2M", todayNumber: "1.2M", month: RenderText.t("{0} this month", "48M"), monthNumber: "48M"),
            waiting: WaitingModel(more: 0, rows: [])
        )
    }

    static func codex(_ skin: Skin) -> CardModel {
        let look = SampleLooks.look("codex", skin)
        let pixel = skin == .pixel
        return CardModel(
            id: "codex", name: "GPT", swatch: look.swatch, look: look.id, defaultLook: true,
            phase: RenderText.t("Waiting for your approval"), detail: nil, away: nil, loading: false,
            taskSummary: RenderText.t("{0} need you", "1"), taskSummaryState: "waiting",
            taskRows: [
                TaskRowModel(id: "c1", kind: "task", depth: 0, name: "Fix schema migration", state: "needsYou", word: RenderText.t("Needs OK (short)"),
                             activity: RenderText.t("Waiting for your approval (card)"), object: nil, sourceBadge: nil, metrics: nil,
                             canAck: true, ackKey: "codex|c1|turn:sample",
                             replyPreview: "Updated the migration script and verified all tests pass locally."),
            ],
            quotaSources: QuotaSourcesModel(
                showsSourceHeaders: false, stale: false,
                sources: [
                    QuotaSourceModel(poolId: "codex", sourceLabel: "Codex", plan: "PRO", isNativeDirect: true, stale: false,
                                     windows: [
                                         QuotaWindowModel(label: RenderText.t("5h (card)"), value: "7%", ratio: 0.07, used: 0.93, warn: true),
                                         QuotaWindowModel(label: RenderText.t("Wk"), value: "39%", ratio: 0.39, used: 0.61, warn: false),
                                     ]),
                ]
            ),
            warnings: [],
            tokens: TokensModel(label: RenderText.t("Tokens"), today: RenderText.t("today") + " 310K", todayNumber: "310K", month: RenderText.t("{0} this month", "9.8M"), monthNumber: "9.8M"),
            waiting: WaitingModel(more: 1, rows: [WaitingRowModel(title: "A session", word: RenderText.t(pixel ? "Approval" : "Needs OK"), kind: "approval"),
                                                  WaitingRowModel(title: "Another session", word: RenderText.t(pixel ? "Question" : "Asking"), kind: "question")])
        )
    }

    static func antigravity(_ skin: Skin) -> CardModel {
        let look = SampleLooks.look("antigravity", skin)
        return CardModel(
            id: "antigravity", name: "Gemini", swatch: look.swatch, look: look.id, defaultLook: true,
            phase: RenderText.t("Idle"), detail: nil, away: nil, loading: false,
            taskSummary: nil, taskSummaryState: nil,
            taskRows: [],
            quotaSources: QuotaSourcesModel(
                showsSourceHeaders: false, stale: true,
                sources: [
                    QuotaSourceModel(poolId: "agy-gemini", sourceLabel: "AGY", plan: nil, isNativeDirect: true, stale: true,
                                     windows: [
                                         QuotaWindowModel(label: RenderText.t("5h (card)"), value: "80%", ratio: 0.80, used: 0.20, warn: false),
                                         QuotaWindowModel(label: RenderText.t("Wk"), value: RenderText.t("syncing"), ratio: nil, used: nil, warn: false),
                                     ]),
                ]
            ),
            warnings: [RenderText.t("Quota updated {0}", RenderText.chinese ? "12分钟前" : "12 min ago")],
            tokens: TokensModel(label: RenderText.t("Tokens"), today: RenderText.t("Not scanned yet"), todayNumber: "", month: "—", monthNumber: ""),
            waiting: WaitingModel(more: 0, rows: [])
        )
    }

    static func kimi(_ skin: Skin) -> CardModel {
        let look = SampleLooks.look("kimi", skin)
        return CardModel(
            id: "kimi", name: "Kimi", swatch: look.swatch, look: look.id, defaultLook: true,
            phase: RenderText.t(skin == .pixel ? "Sleeping" : "Resting"), detail: RenderText.t("In the tray"), away: RenderText.t("In the tray"), loading: false,
            taskSummary: nil, taskSummaryState: nil,
            taskRows: [],
            quotaSources: QuotaSourcesModel(
                showsSourceHeaders: false, stale: false,
                sources: [
                    QuotaSourceModel(poolId: "kimi", sourceLabel: "Kimi", plan: nil, isNativeDirect: true, stale: false,
                                     windows: [
                                         QuotaWindowModel(label: RenderText.t("5h (card)"), value: "56%", ratio: 0.56, used: 0.44, warn: false),
                                     ]),
                ]
            ),
            warnings: [],
            tokens: TokensModel(label: RenderText.t("Tokens"), today: RenderText.t("today") + " 0", todayNumber: "0", month: RenderText.t("{0} this month", "3.1M"), monthNumber: "3.1M"),
            waiting: WaitingModel(more: 0, rows: [])
        )
    }

    static func all(_ skin: Skin) -> [CardModel] { [claude(skin), codex(skin), antigravity(skin), kimi(skin)] }
}
