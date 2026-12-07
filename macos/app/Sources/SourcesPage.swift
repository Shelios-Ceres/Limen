// Settings > Sources (SourceSection.cs parity): the 7 host applications
// installed on this computer (Antigravity, Claude, Codex, Kimi, DeepSeek,
// Grok, Cursor), ordered detected-first. Shows official Plan badges, manual
// Refresh, full quota meters with reset countdowns, Notes, Sign in, and
// Claude/Grok permission-prompt hooks — completely independent of Models
// drawer visibility.
import SwiftUI

struct SourcesPage: View {
    @ObservedObject var store: SettingsStore

    var body: some View {
        PageTitle(store: store, key: "Sources")
        PageIntro(store: store, text: store.t("Host agent applications installed on this computer: detection status, official plans, quota pools, sign-in and notification hooks, independent of which models appear in the drawer."))
        if let sources = store.settings?.sources {
            ForEach(sources) { source in
                SourceCard(store: store, source: source)
            }
        }
    }
}

struct SourceCard: View {
    @ObservedObject var store: SettingsStore
    let source: SourceCardData

    var body: some View {
        let kit = Kit(store: store)
        let palette = store.palette
        let faceId = source.id == "cursor" ? "grok" : source.id
        let ink = palette.agentInk(id: faceId, swatch: source.swatch, defaultLook: source.defaultLook)
        VStack(alignment: .leading, spacing: 0) {
            header(kit: kit, palette: palette, ink: ink)
            ForEach(Array(source.meters.enumerated()), id: \.offset) { _, meter in
                meterRow(meter, ink: ink, kit: kit, palette: palette)
            }
            if let note = source.note, !note.isEmpty {
                IconRow(store: store, glyph: "E946", symbol: "info.circle", title: note) { EmptyView() }
            }
            if let warning = source.warning, !warning.isEmpty {
                IconRow(store: store, glyph: "E7BA", symbol: "exclamationmark.triangle", title: warning) { EmptyView() }
            }
            if source.canSignIn {
                IconRow(store: store, glyph: "E8D7", symbol: "key", title: store.t("Sign in"), subtitle: source.signInHint) {
                    KitButton(store: store,
                              title: store.t(source.signIn == "waiting" ? "Waiting for login…" : source.signIn == "available" ? "Sign in" : "Sign in again"),
                              prominent: source.signIn == "available",
                              enabled: source.signIn != "waiting") {
                        store.send("agent", ["action": "signIn", "id": source.id])
                    }
                }
            } else if !source.signInHint.isEmpty {
                IconRow(store: store, glyph: "E8D7", symbol: "key", title: store.t("Sign in"), subtitle: source.signInHint) {
                    EmptyView()
                }
            }
            if source.hasHook {
                hookRow(kit: kit)
            }
        }
        .padding(.horizontal, 16).padding(.vertical, 6)
        .modifier(CardSurface(store: store))
        .id("source-\(source.id)")
    }

    private func header(kit: Kit, palette: Palette, ink: Color) -> some View {
        HStack(spacing: 12) {
            ProviderMark(store: store, id: source.id, lookPixel: "", swatch: source.swatch, defaultLook: source.defaultLook)
                .opacity(source.detected ? 1 : 0.65)
            VStack(alignment: .leading, spacing: 1) {
                HStack(spacing: 8) {
                    SkinText(pixel: kit.pixel, text: source.name, pixelSize: 13, size: 14, weight: .regular,
                             color: source.detected ? palette.color("Text") : palette.color("Text2"))
                    if let plan = source.plan, !plan.isEmpty {
                        SkinText(pixel: kit.pixel, text: plan, pixelSize: 13, size: 10, weight: .semibold,
                                 color: kit.pixel ? ink : palette.color("Text"))
                            .padding(.horizontal, 6).padding(.vertical, 1)
                            .background(kit.pixel ? AnyView(Rectangle().fill(palette.tint(source.swatch))) : AnyView(Capsule().fill(palette.tint(source.swatch))))
                    }
                }
                SkinText(pixel: kit.pixel, text: source.status, pixelSize: 12, size: 12, weight: .regular, color: palette.color("Text2"))
            }
            Spacer(minLength: 8)
            if source.canRefresh && source.detected {
                KitButton(store: store, title: store.t("Refresh"), enabled: source.refreshEnabled) {
                    store.send("agent", ["action": "refresh", "id": source.id])
                }
            }
        }
        .padding(.vertical, 10)
    }

    private func meterRow(_ meter: MeterModel, ink: Color, kit: Kit, palette: Palette) -> some View {
        let warn = (meter.used ?? 0) >= 0.9
        return IconRow(store: store, glyph: "E9D2", symbol: "chart.bar", title: meter.title ?? meter.label, subtitle: meter.resets) {
            HStack(spacing: 12) {
                Group {
                    if kit.pixel { PixelBar(share: meter.shown, color: warn ? palette.color("Critical") : ink, blocks: 30) }
                    else { ClassicBar(share: meter.shown, color: warn ? palette.color("Critical") : ink, track: palette.tint(source.swatch)).frame(width: 180) }
                }
                SkinText(pixel: kit.pixel, text: meter.value, pixelSize: 13, size: 12, weight: warn && !kit.pixel ? .semibold : .regular,
                         color: warn ? palette.color("Critical") : palette.color("Text2"))
                    .frame(minWidth: kit.pixel ? 64 : 40, alignment: .trailing)
            }
        }
    }

    private func hookRow(kit: Kit) -> some View {
        let on = source.hookInstalled
        let conflict = source.hookConflict
        let description = source.id == "claude"
            ? store.t("Shows when Claude Code waits for you to approve a tool. Adds a small hook to Claude Code's settings.json that records only the session and the prompt type; sessions started afterwards pick it up.")
            : conflict
                ? store.t("A file named agentisland-notify.json is already in ~/.grok/hooks and isn't Limen's, so this stays off.")
                : store.t("Shows when Grok waits for you to approve a tool. Adds one hook file, agentisland-notify.json, to ~/.grok/hooks that records only the session and the prompt type; sessions started afterwards pick it up.")
        return IconRow(store: store, glyph: "E8D7", symbol: "lock.shield", title: store.t("Permission prompts"), subtitle: description) {
            KitToggle(store: store, isOn: on) { wanted in
                store.send("agent", ["action": "hook", "id": source.id, "on": wanted])
            }
            .disabled(conflict)
        }
    }
}
