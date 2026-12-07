// Settings > Models (ModelSection.cs parity): the 6 model-family characters in
// the drawer's order. Each card owns its drawer pin/hide toggle (strictly
// probe-isolated via setDrawer.shown -> DrawerStore.SetModelShown), reorder
// arrows, Look tiles, RoutedActivity live status, linked quota pools summary
// with a jump to Sources, and cross-host model tokens.
import SwiftUI
import AppKit

struct ModelsPage: View {
    @ObservedObject var store: SettingsStore

    var body: some View {
        PageTitle(store: store, key: "Models")
        PageIntro(store: store, text: store.t("Model-family characters in the drawer, in your chosen order. Drag a card by its grip or use its arrows to reorder; toggle one to pin or hide it in the drawer without touching host probes."))
        if let models = store.settings?.models {
            let shown = models.filter { $0.shown }.map(\.id)
            ForEach(models) { model in
                ModelCard(
                    store: store,
                    model: model,
                    index: shown.firstIndex(of: model.id),
                    count: shown.count,
                    move: { step in move(model.id, step, shown) },
                    openSources: { store.page = .sources; store.refresh() }
                )
            }
        }
    }

    private func move(_ id: String, _ step: Int, _ shown: [String]) {
        guard let from = shown.firstIndex(of: id) else { return }
        let to = from + step
        guard shown.indices.contains(to) else { return }
        var order = shown
        order.swapAt(from, to)
        store.setDrawer(["order": order])
    }
}

struct ModelCard: View {
    @ObservedObject var store: SettingsStore
    let model: ModelCardData
    let index: Int?
    let count: Int
    let move: (Int) -> Void
    let openSources: () -> Void

    private var theme: String { store.skin == .pixel ? "pixel" : "classic" }
    private var worn: String { store.skin == .pixel ? model.look.pixel : model.look.classic }

    var body: some View {
        let kit = Kit(store: store)
        let palette = store.palette
        VStack(alignment: .leading, spacing: 0) {
            header(kit: kit, palette: palette)
            if model.hasMultipleLooks {
                lookRow(kit: kit, palette: palette)
            }
            IconRow(store: store, glyph: "E9D9", symbol: "waveform.path.ecg", title: store.t("Right now"), subtitle: model.activity) {
                EmptyView()
            }
            if let linked = model.linkedQuota, !linked.isEmpty {
                IconRow(store: store, glyph: "E9D2", symbol: "chart.bar", title: store.t("Linked quota pools"), subtitle: linked) {
                    KitButton(store: store, title: store.t("Manage in Sources")) { openSources() }
                }
            }
            if let tokens = model.tokens {
                IconRow(store: store, glyph: "E8EF", symbol: "number", title: store.t("Tokens"), subtitle: store.quota.tokenModeLabel) {
                    SkinText(pixel: store.skin == .pixel, text: "\(tokens.today)  ·  \(tokens.month)", pixelSize: 12, size: 12, weight: .regular, color: palette.color("Text2"))
                }
            }
        }
        .padding(.horizontal, 16).padding(.vertical, 6)
        .modifier(CardSurface(store: store))
        .id(model.id)
        .onAppear {
            if model.hasMultipleLooks { store.loadLooks(for: model.id) }
        }
    }

    private func header(kit: Kit, palette: Palette) -> some View {
        HStack(spacing: 12) {
            ProviderMark(store: store, id: model.id, lookPixel: model.look.pixel, swatch: model.swatch, defaultLook: model.defaultLook)
                .opacity(model.shown ? 1 : 0.5)
            VStack(alignment: .leading, spacing: 1) {
                SkinText(pixel: store.skin == .pixel, text: model.name, pixelSize: 13, size: 14, weight: .regular,
                         color: model.shown ? palette.color("Text") : palette.color("Text3"))
                SkinText(pixel: store.skin == .pixel, text: model.status, pixelSize: 12, size: 12, weight: .regular, color: palette.color("Text2"))
            }
            Spacer(minLength: 8)
            if let index {
                arrow("chevron.up", enabled: index > 0) { move(-1) }
                arrow("chevron.down", enabled: index < count - 1) { move(1) }
            }
            SkinText(pixel: store.skin == .pixel, text: store.t(model.shown ? "Shown" : "Hidden"), pixelSize: 12, size: 12, weight: .regular, color: palette.color("Text2"))
            KitToggle(store: store, isOn: model.shown, showsLabel: false) { on in
                store.setDrawer(["shown": ["id": model.id, "on": on]])
            }
        }
        .padding(.vertical, 10)
    }

    private func arrow(_ symbol: String, enabled: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Group {
                if store.skin == .pixel {
                    PixelIcon(name: symbol == "chevron.up" ? "up" : "down", ink: enabled ? store.palette.color("Text") : store.palette.color("Disabled"), cell: 2)
                } else {
                    Image(systemName: symbol).font(.system(size: 10, weight: .bold)).foregroundColor(store.palette.color("Text"))
                }
            }
            .frame(width: 28, height: 28)
            .background(store.skin == .pixel
                ? AnyView(PixelPlateBackground(palette: store.palette, outline: enabled ? store.palette.color("LineControl") : store.palette.color("Disabled"),
                                               fill: enabled ? store.palette.color("Field") : store.palette.color("DisabledFill")))
                : AnyView(RoundedRectangle(cornerRadius: 6).fill(store.palette.color("Field"))))
        }
        .buttonStyle(.plain).disabled(!enabled).opacity(enabled || store.skin == .pixel ? 1 : 0.35)
    }

    private func lookRow(kit: Kit, palette: Palette) -> some View {
        let choices = store.looks["\(model.id)-\(theme)"] ?? []
        let name = choices.first { $0.id == worn }?.name ?? ""
        let description = kit.pixel ? store.t("{0}. What {1} wears in the drawer, on its card and in menus", name, model.name) : name
        return VStack(spacing: 0) {
            if kit.pixel { DottedRule(color: palette.color("LineSoft"), vertical: false) } else { Rectangle().fill(palette.color("LineSoft")).frame(height: 1) }
            ViewThatFits(in: .horizontal) {
                HStack(alignment: .center, spacing: 12) {
                    lookLabel(description)
                    Spacer(minLength: 8)
                    if !choices.isEmpty { tiles(choices) }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                VStack(alignment: .leading, spacing: 8) {
                    lookLabel(description)
                    if !choices.isEmpty { tiles(choices).padding(.leading, kit.pixel ? 32 : 44) }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            .padding(.vertical, 10)
        }
    }

    private func lookLabel(_ description: String) -> some View {
        HStack(spacing: 12) {
            RowIcon(store: store, glyph: "E771", symbol: "paintpalette", bare: true)
            VStack(alignment: .leading, spacing: 1) {
                SkinText(pixel: store.skin == .pixel, text: store.t("Look"), pixelSize: 13, size: 13, color: store.palette.color("Text"))
                SkinText(pixel: store.skin == .pixel, text: description, pixelSize: 13, size: 12, color: store.palette.color("Text2"))
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }

    private func tiles(_ choices: [LookChoice]) -> some View {
        HStack(alignment: .top, spacing: 8) {
            ForEach(choices) { choice in
                LookTile(store: store, ownerId: model.id, choice: choice, worn: choice.id == worn) {
                    store.setDrawer(["look": ["id": model.id, "theme": theme, "look": choice.id]])
                }
            }
        }
    }
}

// MARK: Shared Settings card building blocks

/// A row: a leading icon, a title over a description, a control on the right.
struct IconRow<Control: View>: View {
    @ObservedObject var store: SettingsStore
    let glyph: String
    let symbol: String
    let title: String
    var subtitle: String?
    var divider = true
    @ViewBuilder var control: Control

    var body: some View {
        let kit = Kit(store: store)
        let palette = store.palette
        VStack(spacing: 0) {
            if divider {
                if kit.pixel { DottedRule(color: palette.color("LineSoft"), vertical: false) }
                else { Rectangle().fill(palette.color("LineSoft")).frame(height: 1).padding(.leading, 44) }
            }
            HStack(alignment: .center, spacing: 12) {
                RowIcon(store: store, glyph: glyph, symbol: symbol, bare: true)
                VStack(alignment: .leading, spacing: 1) {
                    SkinText(pixel: store.skin == .pixel, text: title, pixelSize: 13, size: 13, weight: .regular, color: palette.color("Text"))
                    if let subtitle, !subtitle.isEmpty {
                        SkinText(pixel: store.skin == .pixel, text: subtitle, pixelSize: 12, size: 12, weight: .regular, color: palette.color("Text2")).fixedSize(horizontal: false, vertical: true)
                    }
                }
                Spacer(minLength: 8)
                control
            }
            .padding(.vertical, 10)
        }
    }
}

/// The leading icon of a row: a Pixel kit icon, or an SF Symbol in a round puck.
struct RowIcon: View {
    @ObservedObject var store: SettingsStore
    let glyph: String
    let symbol: String
    /// Inside a card Classic's icon is a bare symbol in a 32-pt slot, so titles line up under the name.
    var bare = false

    var body: some View {
        if store.skin == .pixel {
            Group {
                if let name = PixelArt.glyphs[glyph] { PixelIcon(name: name, ink: store.palette.color("Text2"), cell: 2) }
                else { Color.clear }
            }
            .frame(width: 20, height: 20)
        } else if bare {
            Image(systemName: symbol).font(.system(size: 16)).foregroundColor(store.palette.color("Text2")).frame(width: 32, height: 32)
        } else {
            ZStack {
                Circle().fill(store.palette.color("Hover")).frame(width: 32, height: 32)
                Image(systemName: symbol).font(.system(size: 14)).foregroundColor(store.palette.color("Text2"))
            }
        }
    }
}

/// The header's mark: Pixel's face for the look worn, Classic's brand mark on the provider's tint.
struct ProviderMark: View {
    @ObservedObject var store: SettingsStore
    let id: String
    let lookPixel: String
    let swatch: UInt32
    let defaultLook: Bool

    var body: some View {
        let faceId = id == "cursor" ? "grok" : id
        if store.skin == .pixel {
            AgentFace(id: faceId, look: lookPixel, swatch: swatch, skin: .pixel, size: 30)
        } else {
            ZStack {
                Circle().fill(store.palette.tint(swatch)).frame(width: 32, height: 32)
                if let image = BrandMarks.image(id) {
                    if ["antigravity", "kimi"].contains(id) {
                        Image(nsImage: image).resizable().interpolation(.high).scaledToFit().frame(width: 18, height: 18)
                    } else {
                        Image(nsImage: image).renderingMode(.template).resizable().interpolation(.high).scaledToFit().frame(width: 18, height: 18)
                            .foregroundColor(store.palette.agentInk(id: faceId, swatch: swatch, defaultLook: defaultLook))
                    }
                } else {
                    FaceChip(swatch: swatch, size: 18)
                }
            }
        }
    }
}

/// The agents' brand marks (the PNGs the Windows app ships), from Resources/Marks.
enum BrandMarks {
    private static var cache: [String: NSImage] = [:]

    static func image(_ id: String) -> NSImage? {
        if let known = cache[id] { return known }
        let file = id == "codex" ? "openai" : id
        let base = ProcessInfo.processInfo.environment["LIMEN_MARKS"] ?? ProcessInfo.processInfo.environment["EDGELINGS_MARKS"] ?? Bundle.main.resourceURL?.appendingPathComponent("Marks").path ?? ""
        guard let image = NSImage(contentsOfFile: base + "/mark-\(file).png") else { return nil }
        cache[id] = image
        return image
    }
}

/// One look to pick: Pixel's 44-pt tile with the look's face, Classic's 80-pt
/// tile with the look's desk companion over its name.
struct LookTile: View {
    @ObservedObject var store: SettingsStore
    let ownerId: String
    let choice: LookChoice
    let worn: Bool
    let pick: () -> Void

    var body: some View {
        let palette = store.palette
        Button(action: pick) {
            if store.skin == .pixel {
                AgentFace(id: ownerId, look: choice.id, swatch: choice.swatch, skin: .pixel, size: 30)
                    .frame(width: 44, height: 44)
                    .background(PixelPlateBackground(palette: palette, outline: worn ? palette.color("Accent") : palette.color("Line"), fill: palette.color("Paper")))
                    .overlay(alignment: .bottomTrailing) {
                        if worn {
                            PixelIcon(name: "check", ink: palette.color("OnAccent"), cell: 1)
                                .frame(width: 10, height: 10)
                                .padding(2)
                                .background(Rectangle().fill(palette.color("Accent")))
                                .padding(2)
                        }
                    }
            } else {
                VStack(spacing: 2) {
                    if let image = BotPreview.image(theme: "classic", kind: ownerId, look: choice.id) {
                        Image(decorative: image, scale: 2).interpolation(.high).frame(width: 44, height: 44)
                    } else {
                        FaceChip(swatch: choice.swatch, size: 30).frame(width: 44, height: 44)
                    }
                    Text(choice.name)
                        .font(.system(size: 11, weight: worn ? .semibold : .regular))
                        .foregroundColor(worn ? palette.color("AccentText") : palette.color("Text"))
                        .multilineTextAlignment(.center).lineLimit(2).fixedSize(horizontal: false, vertical: true)
                        .padding(.horizontal, 6)
                }
                .padding(.top, 6).padding(.bottom, 8)
                .frame(width: 80, alignment: .top)
                .background(RoundedRectangle(cornerRadius: 10).fill(worn ? palette.color("AccentTint") : palette.color("Paper")))
                .overlay(RoundedRectangle(cornerRadius: 10).stroke(worn ? palette.color("Accent") : palette.hairline, lineWidth: worn ? 2 : 1))
            }
        }
        .buttonStyle(.plain)
    }
}

/// A character's resting frame in a look, drawn by the engine, cached.
enum BotPreview {
    private static var engines: [String: CharacterEngine] = [:]
    private static var cache: [String: CGImage] = [:]

    static func image(theme: String, kind: String, look: String) -> CGImage? {
        let key = "\(theme)/\(kind)/\(look)"
        if let known = cache[key] { return known }
        if engines[theme] == nil { engines[theme] = try? CharacterEngine(theme: theme, directory: AppController.enginesDirectory()) }
        guard let engine = engines[theme] else { return nil }
        let index = engine.addBot(kind: kind, tempo: 1, seed: 7, look: look)
        guard index >= 0 else { return nil }
        var dts = [Double?](repeating: nil, count: index + 1)
        dts[index] = 0.1
        var svg: String?
        for _ in 0..<6 { svg = engine.tick(dts, size: 44)[index]?.svg ?? svg }
        guard let svg else { return nil }
        let side = 88
        let space = CGColorSpace(name: CGColorSpace.sRGB)!
        guard let ctx = CGContext(data: nil, width: side, height: side, bitsPerComponent: 8, bytesPerRow: side * 4, space: space,
                                  bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return nil }
        ctx.translateBy(x: 0, y: CGFloat(side))
        ctx.scaleBy(x: 2, y: -2)
        try? SvgCanvas().render(svg: svg, into: ctx, antialias: theme != "pixel")
        let image = ctx.makeImage()
        if let image { cache[key] = image }
        return image
    }
}
