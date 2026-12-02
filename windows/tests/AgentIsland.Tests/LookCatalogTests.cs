using System.Text.Json;
using System.Text.RegularExpressions;
using AgentIsland.Model;
using Microsoft.ClearScript;
using Microsoft.ClearScript.JavaScript;
using Microsoft.ClearScript.V8;
using static AgentIsland.Tests.Check;

namespace AgentIsland.Tests;

/// LookCatalog (the looks each agent can wear, and their colours) against the
/// two engines the app ships, run in V8 as the drawer runs them: every look
/// the engine lists is in the catalog with its name and colour, default first,
/// and every look draws. Also the look keys in the settings file, the
/// fallback for an id no engine knows, and the pixel faces.
public static class LookCatalogTests
{
    private sealed record EngineLook(string Id, string Name, uint Swatch, bool Draws);

    public static void RunAll()
    {
        foreach (var (theme, file) in new[] { (CharacterTheme.Pixel, "characters.mjs"), (CharacterTheme.Classic, "classic.mjs") })
        {
            var engine = EngineLooks(file);
            Expect(engine.Count == 7, $"{theme}: the engine lists looks for all seven kinds");
            foreach (var provider in DisplayProviders.All)
            {
                var kind = DrawerLooks.Kind(provider);
                var mirror = LookCatalog.For(theme, provider);
                var listed = engine[kind];
                Expect(listed.Count > 0 && mirror.Count == listed.Count,
                    $"{theme} {kind}: the catalog has the engine's {listed.Count} looks, got {mirror.Count}");
                for (var i = 0; i < listed.Count; i++)
                {
                    Expect(mirror[i].Id == listed[i].Id && mirror[i].Name == listed[i].Name,
                        $"{theme} {kind} look {i}: the engine's '{listed[i].Id}' ({listed[i].Name}), got '{mirror[i].Id}' ({mirror[i].Name})");
                    Expect(mirror[i].Swatch == listed[i].Swatch,
                        $"{theme} {kind} '{listed[i].Id}': the engine's #{listed[i].Swatch:X6}, got #{mirror[i].Swatch:X6}");
                    Expect(listed[i].Draws, $"{theme} {kind} '{listed[i].Id}' draws a frame");
                    Expect(Regex.IsMatch(listed[i].Id, "^[a-z0-9-]+$"), $"{theme} {kind} '{listed[i].Id}' is a saveable id");
                }
                Expect(listed.Select(l => l.Id).Distinct().Count() == listed.Count, $"{theme} {kind}: ids are unique");
                Expect(LookCatalog.Resolve(theme, provider, null) == mirror[0]
                    && LookCatalog.Resolve(theme, provider, "withdrawn-look") == mirror[0]
                    && LookCatalog.Resolve(theme, provider, mirror[^1].Id) == mirror[^1],
                    $"{theme} {kind}: no id or an unknown one reads as the default; a known one as itself");
            }
            Expect(LookCatalog.For(theme, DisplayProvider.Cursor).Select(l => l.Id).SequenceEqual(LookCatalog.For(theme, DisplayProvider.Grok).Select(l => l.Id)),
                $"{theme}: Cursor's looks carry Grok's ids");
            Console.WriteLine($"PASS {theme}: every look, name and colour matches the engine, and each draws");
        }

        // The defaults are today's colours; Cursor wears Grok's in Pixel, its own black in Classic.
        Expect(LookCatalog.For(CharacterTheme.Pixel, DisplayProvider.Claude)[0].Swatch == 0xD77757
            && LookCatalog.For(CharacterTheme.Classic, DisplayProvider.Claude)[0].Swatch == 0xD97757
            && LookCatalog.For(CharacterTheme.Pixel, DisplayProvider.Cursor)[0].Swatch == LookCatalog.For(CharacterTheme.Pixel, DisplayProvider.Grok)[0].Swatch
            && LookCatalog.For(CharacterTheme.Classic, DisplayProvider.Cursor)[0].Swatch == 0x24252C,
            "the default looks keep today's colours");
        Console.WriteLine("PASS the default looks keep today's colours");

        var pixelKey = DrawerStore.LookKey(CharacterTheme.Pixel, DisplayProvider.Kimi);
        var classicKey = DrawerStore.LookKey(CharacterTheme.Classic, DisplayProvider.Kimi);
        Expect(pixelKey == "AgentIsland.drawer.look.pixel.kimi" && classicKey == "AgentIsland.drawer.look.classic.kimi",
            $"a pick is saved per set and agent, got {pixelKey} and {classicKey}");
        Expect(DrawerStore.LookKey(CharacterTheme.Pixel, DisplayProvider.Cursor) == DrawerStore.LookKey(CharacterTheme.Pixel, DisplayProvider.Grok),
            "Cursor shares Grok's pick");
        Expect(pixelKey != "AgentIsland.drawer.look.kimi", "the WPF app's shape/colour key stays its own");
        Console.WriteLine("PASS look keys are per set and agent, and apart from the WPF drawer's");

        foreach (var swatch in LookCatalog.AllSwatches())
        {
            foreach (var dark in new[] { false, true })
            {
                var color = LookCatalog.OnPaper(swatch, dark);
                var luma = Luma(color);
                Expect(dark ? luma >= 164.5 : luma <= 118.5, $"#{swatch:X6} on {(dark ? "dark" : "light")} paper reads as #{color:X6} (luma {luma:0})");
                var inBand = dark ? Luma(swatch) >= 165 : Luma(swatch) <= 118;
                Expect((swatch == color) == inBand, $"#{swatch:X6} already in band stays as is");
            }
        }
        Console.WriteLine("PASS every look's colour is pulled into the paper's lightness band");

        // Each pixel look but the default has a face (Cursor wears Grok's).
        var faces = Regex.Matches(File.ReadAllText(Source("Shell", "PixelIconData.Looks.cs")), @"\[\(DisplayProvider\.(\w+), ""([a-z0-9-]+)""\)\]")
            .Select(m => (Provider: m.Groups[1].Value, Id: m.Groups[2].Value))
            .ToHashSet();
        var wanted = DisplayProviders.All.Where(p => p.HasCharacter())
            .SelectMany(p => LookCatalog.For(CharacterTheme.Pixel, p).Skip(1).Select(l => (Provider: p.ToString(), l.Id)))
            .ToHashSet();
        Expect(faces.SetEquals(wanted),
            $"each pixel look but the default has one face: missing {string.Join(",", wanted.Except(faces))}, extra {string.Join(",", faces.Except(wanted))}");
        Console.WriteLine("PASS every non-default pixel look has a face");
        // Reduced motion holds the flickering offline of three Pixel looks still, besides
        // resting and Pixel's sleeping; nothing moves for others, or without reduced motion.
        Expect(DrawerLooks.HoldsStill("offline", CharacterTheme.Pixel, true, "terminal")
            && DrawerLooks.HoldsStill("offline", CharacterTheme.Pixel, true, "astronaut")
            && DrawerLooks.HoldsStill("offline", CharacterTheme.Pixel, true, "puff")
            && !DrawerLooks.HoldsStill("offline", CharacterTheme.Pixel, true, "notebook")
            && !DrawerLooks.HoldsStill("offline", CharacterTheme.Pixel, true, null)
            && !DrawerLooks.HoldsStill("offline", CharacterTheme.Classic, true, "terminal")
            && !DrawerLooks.HoldsStill("offline", CharacterTheme.Pixel, false, "terminal")
            && DrawerLooks.HoldsStill("resting", CharacterTheme.Classic, true, null)
            && DrawerLooks.HoldsStill("sleeping", CharacterTheme.Pixel, true, "ring")
            && !DrawerLooks.HoldsStill("sleeping", CharacterTheme.Classic, true, null),
            "reduced motion holds the flickering offline states, resting and Pixel's sleeping still");
        Console.WriteLine("PASS reduced motion holds the flickering offline states still");
        VerifyHagemiFrames();
        Console.WriteLine("PASS antigravity/hagemi draws all 24 phases and 3 fidgets within SAFE bounds");
        VerifyStarfoxFrames();
        Console.WriteLine("PASS grok/starfox draws all 24 phases and 3 fidgets within SAFE bounds");
        Console.WriteLine("LookCatalogTests GREEN");
    }

    /// Antigravity's Hagemi look draws every phase and fidget with gaze/poke inside the 22x22 SAFE circle.
    private static void VerifyHagemiFrames()
    {
        var directory = Path.GetDirectoryName(Source("Drawer", "Characters", "characters.mjs"))!;
        using var v8 = new V8ScriptEngine();
        v8.DocumentSettings.AccessFlags = DocumentAccessFlags.EnableFileLoading;
        v8.Execute(new DocumentInfo(new Uri(Path.Combine(directory, "hagemi-probe.mjs"))) { Category = ModuleCategory.Standard }, """
            import * as lib from './characters.mjs';
            const far = v => (v <= 10 ? 11 - v : v - 10);
            const inside = (x, y) => x >= 0 && y >= 0 && x < 22 && y < 22 && (far(x) ** 2 + far(y) ** 2 <= 121);
            const SAFE = Array.from({ length: 22 }, (_, y) =>
                Array.from({ length: 22 }, (_, x) =>
                    [-1, 0, 1].every(i => [-1, 0, 1].every(j => inside(x + i, y + j)))
                )
            );
            const fidgets = lib.fidgetsOf('antigravity', 'hagemi');
            const states = [...lib.PHASES, ...fidgets];
            const pathRe = /<path\s+d="([^"]*)"\s+fill="([^"]*)"/g;
            const subRe = /M(-?\d+(?:\.\d+)?) (-?\d+(?:\.\d+)?)H(-?\d+(?:\.\d+)?)V(-?\d+(?:\.\d+)?)H\1Z/g;
            let frames = 0, cells = 0, bad = '';
            const scanSvg = (svg, tag) => {
                if (!svg.startsWith('<svg')) { bad = `${tag}: not svg`; return null; }
                pathRe.lastIndex = 0;
                let pm, count = 0, bodyMinY = 99;
                while ((pm = pathRe.exec(svg)) !== null) {
                    const d = pm[1], fill = pm[2];
                    const leftover = d.replace(subRe, '');
                    if (leftover.length > 0) { bad = `${tag}: unparsed path "${leftover}"`; return null; }
                    subRe.lastIndex = 0;
                    let m;
                    while ((m = subRe.exec(d)) !== null) {
                        const x1 = Number(m[1]) / 2, y1 = Number(m[2]) / 2, x2 = Number(m[3]) / 2, y2 = Number(m[4]) / 2;
                        if (![x1, y1, x2, y2].every(Number.isInteger) || x2 <= x1 || y2 <= y1) {
                            bad = `${tag}: non-grid rect (${x1},${y1})-(${x2},${y2})`;
                            return null;
                        }
                        for (let gy = y1; gy < y2; gy++) for (let gx = x1; gx < x2; gx++) {
                            count++; cells++;
                            if (fill === '#677CED' && gy < bodyMinY) bodyMinY = gy;
                            if (!(Number.isInteger(gx) && Number.isInteger(gy) && gx >= 0 && gx < 22 && gy >= 0 && gy < 22 && SAFE[gy][gx])) {
                                bad = `${tag}: unsafe (${gx},${gy})`;
                                return null;
                            }
                        }
                    }
                }
                if (count === 0) { bad = `${tag}: empty`; return null; }
                return { count, bodyMinY };
            };
            for (const state of states) {
                const bot = lib.createBot('antigravity', { seed: 42, tempo: 1, rim: false, look: 'hagemi' });
                bot.setState(state, 0);
                for (let step = 0; step < 28; step++) {
                    if (step === 4) bot.setGaze(-200, -200);
                    if (step === 8) bot.setGaze(200, 200);
                    if (step === 12) bot.setGaze(30, 80);
                    if (step === 16) bot.poke();
                    if (step === 22) bot.clearGaze();
                    bot.advance(0.15);
                    frames++;
                    if (!scanSvg(bot.svg(44, 'h'), `${state}#${step}`)) break;
                }
                if (bad) break;
            }
            // Transition idle -> resting must settle monotonically without bouncing back up.
            if (!bad) {
                const tbot = lib.createBot('antigravity', { seed: 42, tempo: 1, rim: false, look: 'hagemi' });
                tbot.setState('idle', 0);
                tbot.advance(0.1);
                tbot.setState('resting', 0);
                let prevBodyY = -1;
                for (const dt of [0.08, 0.08, 0.08, 0.08]) {
                    tbot.advance(dt);
                    frames++;
                    const r = scanSvg(tbot.svg(44, 'h'), `idle->resting@${dt}`);
                    if (!r) break;
                    if (r.bodyMinY === 99) { bad = 'idle->resting: missing body fill'; break; }
                    if (prevBodyY >= 0 && r.bodyMinY < prevBodyY) {
                        bad = `idle->resting bounced: bodyMinY ${prevBodyY} -> ${r.bodyMinY}`;
                        break;
                    }
                    prevBodyY = r.bodyMinY;
                }
            }
            // Key transitions hitting w=0.5 (0.16s of BLEND=0.32s) and mid-blend re-interrupts must stay 100% SAFE.
            if (!bad) {
                const pairs = [
                    ['resting', 'failed'], ['resting', 'broken'], ['resting', 'idle'], ['resting', 'stretch'],
                    ['sleeping', 'failed'], ['sleeping', 'broken'], ['sleeping', 'idle'], ['sleeping', 'stretch'],
                ];
                for (const [from, to] of pairs) {
                    const pbot = lib.createBot('antigravity', { seed: 42, tempo: 1, rim: false, look: 'hagemi' });
                    pbot.setState(from, 0);
                    pbot.advance(0.2); pbot.advance(0.2);
                    pbot.setState(to, 0);
                    for (let i = 0; i < 6; i++) {
                        pbot.advance(0.08);
                        frames++;
                        if (!scanSvg(pbot.svg(44, 'h'), `${from}->${to}#${i}`)) break;
                    }
                    if (bad) break;
                }
            }
            if (!bad) {
                // Mid-blend re-interrupt: resting -> broken@0.16s -> resting.
                const ibot = lib.createBot('antigravity', { seed: 42, tempo: 1, rim: false, look: 'hagemi' });
                ibot.setState('resting', 0);
                ibot.advance(0.2); ibot.advance(0.2);
                ibot.setState('broken', 0);
                for (let i = 0; i < 2; i++) {
                    ibot.advance(0.08);
                    frames++;
                    if (!scanSvg(ibot.svg(44, 'h'), `reint-a#${i}`)) break;
                }
                if (!bad) {
                    ibot.setState('resting', 0);
                    for (let i = 0; i < 5; i++) {
                        ibot.advance(0.08);
                        frames++;
                        if (!scanSvg(ibot.svg(44, 'h'), `reint-b#${i}`)) break;
                    }
                }
            }
            // Custom-prop core states must not stamp #FFFFFF backing boxes over ears/highlights when rim is off.
            if (!bad) {
                for (const st of ['resting', 'asking', 'offline', 'thinking', 'finished']) {
                    const cbot = lib.createBot('antigravity', { seed: 42, tempo: 1, rim: false, look: 'hagemi' });
                    cbot.setState(st, 0);
                    for (let i = 0; i < 8; i++) {
                        cbot.advance(0.2);
                        const svg = cbot.svg(44, 'h');
                        if (svg.includes('#FFFFFF')) {
                            bad = `${st}#${i}: unexpected #FFFFFF halo box without rim`;
                            break;
                        }
                    }
                    if (bad) break;
                }
            }
            globalThis.hagemiAudit = JSON.stringify({ phaseCount: lib.PHASES.length, fidgets, frames, cells, bad });
            """);
        using var json = JsonDocument.Parse((string)v8.Script.hagemiAudit);
        var root = json.RootElement;
        Expect(root.GetProperty("phaseCount").GetInt32() == 24, "characters.mjs has all 24 phases");
        var fidgets = root.GetProperty("fidgets").EnumerateArray().Select(e => e.GetString()).ToArray();
        Expect(fidgets.SequenceEqual(new[] { "swish", "stretch", "float" }), "Hagemi exposes its 3 fidgets");
        Expect(root.GetProperty("cells").GetInt32() > 0, "Hagemi renders pixel cells");
        var bad = root.GetProperty("bad").GetString();
        Expect(string.IsNullOrEmpty(bad), $"Hagemi SAFE check failed: {bad}");
    }

    /// Grok's Starfox look draws every phase and fidget with gaze/poke/transitions inside the 22x22 SAFE circle.
    private static void VerifyStarfoxFrames()
    {
        var directory = Path.GetDirectoryName(Source("Drawer", "Characters", "characters.mjs"))!;
        using var v8 = new V8ScriptEngine();
        v8.DocumentSettings.AccessFlags = DocumentAccessFlags.EnableFileLoading;
        v8.Execute(new DocumentInfo(new Uri(Path.Combine(directory, "starfox-probe.mjs"))) { Category = ModuleCategory.Standard }, """
            import * as lib from './characters.mjs';
            const far = v => (v <= 10 ? 11 - v : v - 10);
            const inside = (x, y) => x >= 0 && y >= 0 && x < 22 && y < 22 && (far(x) ** 2 + far(y) ** 2 <= 121);
            const SAFE = Array.from({ length: 22 }, (_, y) =>
                Array.from({ length: 22 }, (_, x) =>
                    [-1, 0, 1].every(i => [-1, 0, 1].every(j => inside(x + i, y + j)))
                )
            );
            const fidgets = lib.fidgetsOf('grok', 'starfox');
            const states = [...lib.PHASES, ...fidgets];
            const pathRe = /<path\s+d="([^"]*)"\s+fill="([^"]*)"/g;
            const subRe = /M(-?\d+(?:\.\d+)?) (-?\d+(?:\.\d+)?)H(-?\d+(?:\.\d+)?)V(-?\d+(?:\.\d+)?)H\1Z/g;
            let frames = 0, cells = 0, bad = '';
            const scanSvg = (svg, tag) => {
                if (!svg.startsWith('<svg')) { bad = `${tag}: not svg`; return null; }
                pathRe.lastIndex = 0;
                let pm, count = 0, bodyMinY = 99;
                while ((pm = pathRe.exec(svg)) !== null) {
                    const d = pm[1], fill = pm[2];
                    const leftover = d.replace(subRe, '');
                    if (leftover.length > 0) { bad = `${tag}: unparsed path "${leftover}"`; return null; }
                    subRe.lastIndex = 0;
                    let m;
                    while ((m = subRe.exec(d)) !== null) {
                        const x1 = Number(m[1]) / 2, y1 = Number(m[2]) / 2, x2 = Number(m[3]) / 2, y2 = Number(m[4]) / 2;
                        if (![x1, y1, x2, y2].every(Number.isInteger) || x2 <= x1 || y2 <= y1) {
                            bad = `${tag}: non-grid rect (${x1},${y1})-(${x2},${y2})`;
                            return null;
                        }
                        for (let gy = y1; gy < y2; gy++) for (let gx = x1; gx < x2; gx++) {
                            count++; cells++;
                            if (fill === '#5A6278' && gy < bodyMinY) bodyMinY = gy;
                            if (!(Number.isInteger(gx) && Number.isInteger(gy) && gx >= 0 && gx < 22 && gy >= 0 && gy < 22 && SAFE[gy][gx])) {
                                bad = `${tag}: unsafe (${gx},${gy})`;
                                return null;
                            }
                        }
                    }
                }
                if (count === 0) { bad = `${tag}: empty`; return null; }
                return { count, bodyMinY };
            };
            for (const state of states) {
                const bot = lib.createBot('grok', { seed: 42, tempo: 1, rim: false, look: 'starfox' });
                bot.setState(state, 0);
                for (let step = 0; step < 28; step++) {
                    if (step === 4) bot.setGaze(-200, -200);
                    if (step === 8) bot.setGaze(200, 200);
                    if (step === 12) bot.setGaze(30, 80);
                    if (step === 16) bot.poke();
                    if (step === 22) bot.clearGaze();
                    bot.advance(0.15);
                    frames++;
                    if (!scanSvg(bot.svg(44, 's'), `${state}#${step}`)) break;
                }
                if (bad) break;
            }
            // Transition idle -> resting must settle monotonically without bouncing back up.
            if (!bad) {
                const tbot = lib.createBot('grok', { seed: 42, tempo: 1, rim: false, look: 'starfox' });
                tbot.setState('idle', 0);
                tbot.advance(0.1);
                tbot.setState('resting', 0);
                let prevBodyY = -1;
                for (const dt of [0.08, 0.08, 0.08, 0.08]) {
                    tbot.advance(dt);
                    frames++;
                    const r = scanSvg(tbot.svg(44, 's'), `idle->resting@${dt}`);
                    if (!r) break;
                    if (r.bodyMinY === 99) { bad = 'idle->resting: missing body fill'; break; }
                    if (prevBodyY >= 0 && r.bodyMinY < prevBodyY) {
                        bad = `idle->resting bounced: bodyMinY ${prevBodyY} -> ${r.bodyMinY}`;
                        break;
                    }
                    prevBodyY = r.bodyMinY;
                }
            }
            // Key transitions hitting w=0.5 (0.16s of BLEND=0.32s) and mid-blend re-interrupts must stay 100% SAFE.
            if (!bad) {
                const pairs = [
                    ['resting', 'failed'], ['resting', 'broken'], ['resting', 'idle'], ['resting', 'finished'], ['resting', 'earTwitch'], ['resting', 'tailFluff'],
                    ['sleeping', 'failed'], ['sleeping', 'broken'], ['sleeping', 'idle'], ['sleeping', 'finished'], ['sleeping', 'earTwitch'], ['sleeping', 'tailFluff'],
                ];
                for (const [from, to] of pairs) {
                    const pbot = lib.createBot('grok', { seed: 42, tempo: 1, rim: false, look: 'starfox' });
                    pbot.setState(from, 0);
                    pbot.advance(0.2); pbot.advance(0.2);
                    pbot.setState(to, 0);
                    for (let i = 0; i < 6; i++) {
                        pbot.advance(0.08);
                        frames++;
                        if (!scanSvg(pbot.svg(44, 's'), `${from}->${to}#${i}`)) break;
                    }
                    if (bad) break;
                }
            }
            if (!bad) {
                // Mid-blend re-interrupt: resting -> broken@0.16s -> resting.
                const ibot = lib.createBot('grok', { seed: 42, tempo: 1, rim: false, look: 'starfox' });
                ibot.setState('resting', 0);
                ibot.advance(0.2); ibot.advance(0.2);
                ibot.setState('broken', 0);
                for (let i = 0; i < 2; i++) {
                    ibot.advance(0.08);
                    frames++;
                    if (!scanSvg(ibot.svg(44, 's'), `reint-a#${i}`)) break;
                }
                if (!bad) {
                    ibot.setState('resting', 0);
                    for (let i = 0; i < 5; i++) {
                        ibot.advance(0.08);
                        frames++;
                        if (!scanSvg(ibot.svg(44, 's'), `reint-b#${i}`)) break;
                    }
                }
            }
            // Custom-prop core states must not stamp #FFFFFF backing boxes over fox ears/stud when rim is off.
            if (!bad) {
                for (const st of ['working', 'thinking', 'approving', 'asking', 'finished', 'resting', 'offline']) {
                    const cbot = lib.createBot('grok', { seed: 42, tempo: 1, rim: false, look: 'starfox' });
                    cbot.setState(st, 0);
                    for (let i = 0; i < 8; i++) {
                        cbot.advance(0.2);
                        const svg = cbot.svg(44, 's');
                        if (svg.includes('#FFFFFF')) {
                            bad = `${st}#${i}: unexpected #FFFFFF halo box without rim`;
                            break;
                        }
                    }
                    if (bad) break;
                }
            }
            globalThis.starfoxAudit = JSON.stringify({ phaseCount: lib.PHASES.length, fidgets, frames, cells, bad });
            """);
        using var json = JsonDocument.Parse((string)v8.Script.starfoxAudit);
        var root = json.RootElement;
        Expect(root.GetProperty("phaseCount").GetInt32() == 24, "characters.mjs has all 24 phases");
        var fidgets = root.GetProperty("fidgets").EnumerateArray().Select(e => e.GetString()).ToArray();
        Expect(fidgets.SequenceEqual(new[] { "earTwitch", "tailFluff", "peek" }), "Starfox exposes its 3 fidgets");
        Expect(root.GetProperty("cells").GetInt32() > 0, "Starfox renders pixel cells");
        var bad = root.GetProperty("bad").GetString();
        Expect(string.IsNullOrEmpty(bad), $"Starfox SAFE check failed: {bad}");
    }

    private static double Luma(uint rgb) => 0.2126 * (rgb >> 16 & 0xFF) + 0.7152 * (rgb >> 8 & 0xFF) + 0.0722 * (rgb & 0xFF);

    /// The engine's own list, as the drawer's host module reads it: per kind,
    /// each look's id, name and swatchOf, and whether a bot in it draws.
    private static Dictionary<string, List<EngineLook>> EngineLooks(string file)
    {
        var directory = Path.GetDirectoryName(Source("Drawer", "Characters", file))!;
        using var v8 = new V8ScriptEngine();
        v8.DocumentSettings.AccessFlags = DocumentAccessFlags.EnableFileLoading;
        v8.Execute(new DocumentInfo(new Uri(Path.Combine(directory, "probe.mjs"))) { Category = ModuleCategory.Standard }, $$"""
            import * as lib from './{{file}}';
            globalThis.probe = JSON.stringify(Object.fromEntries(lib.KINDS.map(kind => [kind, lib.LOOKS[kind].map(({ id, name }) => {
                const bot = lib.createBot(kind, { seed: 7, tempo: 1, rim: true, look: id });
                bot.advance(0.1);
                return { id, name, swatch: lib.swatchOf(kind, id), draws: bot.svg(44, 'p').startsWith('<svg') };
            })])));
            """);
        using var json = JsonDocument.Parse((string)v8.Script.probe);
        return json.RootElement.EnumerateObject().ToDictionary(kind => kind.Name,
            kind => kind.Value.EnumerateArray()
                .Select(look => new EngineLook(look.GetProperty("id").GetString()!, look.GetProperty("name").GetString()!,
                    look.GetProperty("swatch").GetUInt32(), look.GetProperty("draws").GetBoolean()))
                .ToList());
    }

    /// A source file of the WinUI app, found from the test binaries up to the repo.
    private static string Source(params string[] path)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(new[] { dir.FullName, "src", "AgentIsland.WinUI" }.Concat(path).ToArray());
            if (File.Exists(file)) return file;
        }
        throw new FileNotFoundException(string.Join("/", path));
    }
}
