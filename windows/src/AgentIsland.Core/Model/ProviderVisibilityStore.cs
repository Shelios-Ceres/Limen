using System.Collections.Concurrent;
using System.ComponentModel;
using AgentIsland.Core;
using AgentIsland.Usage;

namespace AgentIsland.Model;

/// Which providers are on screen. The side drawer is the only surface: a
/// provider shows when this machine has its footprint, unless the user
/// overrides that from the drawer menu or Settings (DrawerStore). Quota
/// refreshes and usage attention follow the same answer.
///
/// Detection: Claude/Codex are probed once at launch; the zero-intrusion
/// guests re-probe on the refresh cadence, so a sign-in made while the app
/// runs shows up without a relaunch.
public sealed class ProviderVisibilityStore : INotifyPropertyChanged
{
    public static ProviderVisibilityStore Shared { get; } = new();

    // Written by the scan thread (RedetectGuests), read by the UI thread.
    private readonly ConcurrentDictionary<DisplayProvider, bool> _detected = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    private ProviderVisibilityStore()
    {
        foreach (var provider in DisplayProviders.All)
        {
            _detected[provider] = Probe(provider);
        }
        DrawerStore.Shared.PropertyChanged += (_, e) =>
        {
            // 模型抽屉显隐偏好（未安装宿主固定/隐藏）严格与原生宿主探针隔离，不惊动 UsageStore。
            if (e.PropertyName == DrawerStore.ModelVisibilityProperty) return;
            Raise();
        };
    }

    /// CLI or login footprint on this machine.
    public bool IsDetected(DisplayProvider provider) =>
        _detected.TryGetValue(provider, out var detected) && detected;

    /// The provider's character has something here: Grok's while either
    /// Grok or Cursor is (DisplayProviderExtensions.Character).
    public bool IsCharacterDetected(DisplayProvider provider) => provider.Character() == DisplayProvider.Grok
        ? IsDetected(DisplayProvider.Grok) || IsDetected(DisplayProvider.Cursor)
        : IsDetected(provider);

    /// Windows 端为纯宿主数据源启停（已安装默认启用、未安装恒禁用，不将 Cursor 耦合到 Grok）；
    /// macOS 端保留旧的字符折叠语义（Cursor 跟随 Grok）。
    public bool IsShown(DisplayProvider provider) => OperatingSystem.IsMacOS()
        ? DrawerStore.Shared.IsShown(provider.Character(), IsCharacterDetected(provider))
        : DrawerStore.Shared.IsShown(provider, IsDetected(provider));

    /// Single accessor for call sites holding a TriggerTool.
    public bool IsVisible(TriggerTool tool) => IsShown(tool.ToDisplayProvider());

    public void SetShown(DisplayProvider provider, bool shown) =>
        DrawerStore.Shared.SetShown(OperatingSystem.IsMacOS() ? provider.Character() : provider, shown);

    /// Hidden by the user: out of the drawer, its menus, Usage & cost and
    /// the Agents page's own groups.
    public bool IsHidden(DisplayProvider provider) =>
        DrawerStore.Shared.IsHidden(OperatingSystem.IsMacOS() ? provider.Character() : provider);

    public bool ClaudeDetected => IsDetected(DisplayProvider.Claude);
    public bool CodexDetected => IsDetected(DisplayProvider.Codex);

    /// Re-probe the zero-intrusion guests (macOS redetectGuests).
    public void RedetectGuests()
    {
        var changed = false;
        foreach (var provider in DisplayProviders.Guests)
        {
            var detected = Probe(provider);
            if (_detected.TryGetValue(provider, out var known) && known == detected) continue;
            _detected[provider] = detected;
            changed = true;
        }
        if (changed) Raise();
    }

    internal static bool Probe(DisplayProvider provider) => provider switch
    {
        DisplayProvider.Claude => IslandPaths.ClaudeConfigRoots.Any(Directory.Exists)
            || IslandPaths.ClaudeProjectRoots.Any(Directory.Exists),
        DisplayProvider.Codex => Directory.Exists(IslandPaths.CodexHome),
        // 只看文件或目录在不在，不读内容。
        // Antigravity：运行过 agy 或 IDE 就会建数据目录。
        DisplayProvider.Antigravity => AntigravityCredentials.Detected,
        // Grok：会话目录、auth.json 或 Grok Bot 安装路径在不在。
        DisplayProvider.Grok => DetectGrok(Directory.Exists, File.Exists, GrokBot.Installed),
        // Cursor：编辑器状态库在不在。
        DisplayProvider.Cursor => File.Exists(IslandPaths.CursorStateDb),
        // Kimi Code 和 DeepSeek 首次使用时会写会话目录。
        DisplayProvider.Kimi => Directory.Exists(IslandPaths.KimiSessionsRoot) || Directory.Exists(IslandPaths.KimiWorkSessionsRoot),
        DisplayProvider.DeepSeek => Directory.Exists(IslandPaths.DeepSeekSessionsRoot),
        _ => false,
    };

    internal static bool DetectGrok(Func<string, bool> dirExists, Func<string, bool> fileExists, bool botInstalled) =>
        dirExists(IslandPaths.GrokSessionsRoot) || fileExists(IslandPaths.GrokAuthFilePath) || botInstalled;

    /// Everything here derives from detection plus DrawerStore, so one
    /// "all properties" notification covers every reader.
    private void Raise() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}
