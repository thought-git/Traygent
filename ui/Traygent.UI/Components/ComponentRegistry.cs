using System.Text.Json;
using System.Text.Json.Serialization;
using Windows.UI;

namespace Traygent.UI.Components;

public sealed class ComponentPointerDto
{
    [JsonPropertyName("active_version")] public string ActiveVersion { get; set; } = string.Empty;
    [JsonPropertyName("previous_version")] public string? PreviousVersion { get; set; }
    [JsonPropertyName("trust_tier")] public string TrustTier { get; set; } = "community";
    [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
    [JsonPropertyName("installed_at_unix_ms")] public ulong InstalledAtUnixMs { get; set; }
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
}

public sealed class ComponentAssetsDto
{
    [JsonPropertyName("icon")] public string? Icon { get; set; }
    [JsonPropertyName("icon_dark")] public string? IconDark { get; set; }
    [JsonPropertyName("host_icon_candidates")] public List<string>? HostIconCandidates { get; set; }
    [JsonPropertyName("appx_icon_dark_relative")] public string? AppxIconDarkRelative { get; set; }
    [JsonPropertyName("appx_icon_light_relative")] public string? AppxIconLightRelative { get; set; }
    [JsonPropertyName("appx_icon_fallback_relative")] public string? AppxIconFallbackRelative { get; set; }
}

public sealed class InstalledMarkerDto
{
    [JsonPropertyName("file")] public string File { get; set; } = string.Empty;
    [JsonPropertyName("contains")] public string? Contains { get; set; }
}

public sealed class ProbeStatusTextsDto
{
    [JsonPropertyName("missing")] public Dictionary<string, string>? Missing { get; set; }
    [JsonPropertyName("running")] public Dictionary<string, string>? Running { get; set; }
    [JsonPropertyName("stopped")] public Dictionary<string, string>? Stopped { get; set; }
}

public sealed class AgentDetectDto
{
    [JsonPropertyName("exe_hints")] public List<string>? ExeHints { get; set; }
    [JsonPropertyName("config_dir")] public string? ConfigDir { get; set; }
    [JsonPropertyName("installed_markers")] public List<InstalledMarkerDto>? InstalledMarkers { get; set; }
    [JsonPropertyName("status_texts")] public ProbeStatusTextsDto? StatusTexts { get; set; }
}

public sealed class IdentifyPathRuleDto
{
    [JsonPropertyName("process_name")] public string ProcessName { get; set; } = string.Empty;
    [JsonPropertyName("path_contains")] public string PathContains { get; set; } = string.Empty;
}

public sealed class WindowMatchDto
{
    [JsonPropertyName("process_names")] public List<string>? ProcessNames { get; set; }
    [JsonPropertyName("identify_process_names")] public List<string>? IdentifyProcessNames { get; set; }
    [JsonPropertyName("identify_path_rules")] public List<IdentifyPathRuleDto>? IdentifyPathRules { get; set; }
    [JsonPropertyName("path_bonus_keywords")] public List<string>? PathBonusKeywords { get; set; }
    [JsonPropertyName("deep_link_template")] public string? DeepLinkTemplate { get; set; }
    [JsonPropertyName("wake_uri")] public string? WakeUri { get; set; }
    [JsonPropertyName("appx_family_prefix")] public string? AppxFamilyPrefix { get; set; }
    [JsonPropertyName("appx_relative_exe")] public string? AppxRelativeExe { get; set; }
    [JsonPropertyName("supports_thread_deeplink")] public bool SupportsThreadDeepLink { get; set; }
}

public sealed class BridgeDto
{
    [JsonPropertyName("mode")] public string Mode { get; set; } = "hook-adapter";
    [JsonPropertyName("adapter_id")] public string? AdapterId { get; set; }
    [JsonPropertyName("entry")] public string? Entry { get; set; }
    [JsonPropertyName("install_strategy")] public string? InstallStrategy { get; set; }
    [JsonPropertyName("post_install_notice")] public Dictionary<string, string>? PostInstallNotice { get; set; }
}

public sealed class LocaleSpecDto
{
    [JsonPropertyName("code")] public string Code { get; set; } = string.Empty;
    [JsonPropertyName("native_name")] public string? NativeName { get; set; }
    [JsonPropertyName("fallback")] public string? Fallback { get; set; }
    [JsonPropertyName("strings_file")] public string StringsFile { get; set; } = "strings.json";
}

public sealed class ThemeSpecDto
{
    [JsonPropertyName("theme_file")] public string ThemeFile { get; set; } = "theme.json";
    [JsonPropertyName("base_mode")] public string? BaseMode { get; set; }
    [JsonPropertyName("preview_accent")] public string? PreviewAccent { get; set; }
}

public sealed class ExtensionSpecDto
{
    [JsonPropertyName("capabilities")] public List<string>? Capabilities { get; set; }
    [JsonPropertyName("entry")] public string? Entry { get; set; }
    [JsonPropertyName("config_file")] public string? ConfigFile { get; set; }
}

public sealed class ComponentManifestDto
{
    [JsonPropertyName("schema_version")] public int SchemaVersion { get; set; } = 1;
    [JsonPropertyName("kind")] public string Kind { get; set; } = string.Empty;
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("display_name")] public string DisplayName { get; set; } = string.Empty;
    [JsonPropertyName("version")] public string Version { get; set; } = "1.0.0";
    [JsonPropertyName("author")] public string Author { get; set; } = string.Empty;
    [JsonPropertyName("trust_tier")] public string TrustTier { get; set; } = "community";
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("usage_guide")] public Dictionary<string, string>? UsageGuide { get; set; }
    [JsonPropertyName("limitations")] public Dictionary<string, string>? Limitations { get; set; }
    [JsonPropertyName("homepage")] public string? Homepage { get; set; }
    [JsonPropertyName("min_core_version")] public string? MinCoreVersion { get; set; }
    [JsonPropertyName("protocol_version")] public int? ProtocolVersion { get; set; }
    [JsonPropertyName("tested_host_versions")] public string? TestedHostVersions { get; set; }
    [JsonPropertyName("accent_color")] public string? AccentColor { get; set; }
    [JsonPropertyName("assets")] public ComponentAssetsDto? Assets { get; set; }
    [JsonPropertyName("detect")] public AgentDetectDto? Detect { get; set; }
    [JsonPropertyName("window_match")] public WindowMatchDto? WindowMatch { get; set; }
    [JsonPropertyName("bridge")] public BridgeDto? Bridge { get; set; }
    [JsonPropertyName("locale")] public LocaleSpecDto? Locale { get; set; }
    [JsonPropertyName("theme")] public ThemeSpecDto? Theme { get; set; }
    [JsonPropertyName("extension")] public ExtensionSpecDto? Extension { get; set; }
}

public sealed record InstalledThemeComponent(
    string Id,
    string DisplayName,
    string Version,
    string Author,
    string TrustTier,
    string RootDir,
    string ThemeFilePath,
    string? BaseMode,
    Color AccentColor);

public sealed record InstalledExtensionComponent(
    string Id,
    string DisplayName,
    string Version,
    string Author,
    string TrustTier,
    string RootDir,
    IReadOnlyList<string> Capabilities,
    string? Entry);

public sealed record InstalledAgentComponent(
    string Id,
    string DisplayName,
    string Version,
    string Author,
    string TrustTier,
    string RootDir,
    Color AccentColor,
    ComponentManifestDto Manifest);

public sealed record InstalledLocaleComponent(
    string Code,
    string DisplayName,
    string NativeName,
    string Version,
    string Author,
    string TrustTier,
    string StringsPath);

/// <summary>
/// Dynamic runtime registry for both Agent adapter components (`agent-adapter`)
/// and community language pack components (`locale-pack`).
/// Mirrors `dock_protocol::resolve_data_root()` for consistent storage paths.
/// </summary>
public static class ComponentRegistry
{
    private static readonly object _lock = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static List<InstalledAgentComponent> _agents = [];
    private static Dictionary<string, InstalledAgentComponent> _agentMap = new(StringComparer.OrdinalIgnoreCase);
    private static List<InstalledLocaleComponent> _locales = [];
    private static Dictionary<string, InstalledLocaleComponent> _localeMap = new(StringComparer.OrdinalIgnoreCase);
    private static List<InstalledThemeComponent> _themes = [];
    private static Dictionary<string, InstalledThemeComponent> _themeMap = new(StringComparer.OrdinalIgnoreCase);
    private static List<InstalledExtensionComponent> _extensions = [];
    private static volatile bool _loaded;

    public static event Action? Changed;

    /// <summary>
    /// Resolves the Traygent data root:
    /// 1. TRAYGENT_DATA_DIR env var
    /// 2. Portable mode: portable.flag beside exe -> exeDir/data
    /// 3. Installed release default: %LOCALAPPDATA%\Traygent
    /// </summary>
    public static string ResolveDataRoot()
    {
        var envDir = Environment.GetEnvironmentVariable("TRAYGENT_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            return envDir.Trim();
        }
        var baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrEmpty(baseDir) && File.Exists(Path.Combine(baseDir, "portable.flag")))
        {
            return Path.Combine(baseDir, "data");
        }
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            return Path.Combine(localAppData, "Traygent");
        }
        return Path.Combine(baseDir, "data");
    }

    public static string ComponentsRoot => Path.Combine(ResolveDataRoot(), "components");
    public static string AgentComponentsRoot => Path.Combine(ComponentsRoot, "agent-adapter");
    public static string LocaleComponentsRoot => Path.Combine(ComponentsRoot, "locale-pack");
    public static string ThemeComponentsRoot => Path.Combine(ComponentsRoot, "theme-pack");
    public static string ExtensionComponentsRoot => Path.Combine(ComponentsRoot, "extension-pack");

    public static IReadOnlyList<InstalledAgentComponent> Agents
    {
        get { EnsureLoaded(); lock (_lock) { return _agents; } }
    }

    public static IReadOnlyList<InstalledLocaleComponent> ExternalLocales
    {
        get { EnsureLoaded(); lock (_lock) { return _locales; } }
    }

    public static IReadOnlyList<InstalledThemeComponent> Themes
    {
        get { EnsureLoaded(); lock (_lock) { return _themes; } }
    }

    public static IReadOnlyList<InstalledExtensionComponent> Extensions
    {
        get { EnsureLoaded(); lock (_lock) { return _extensions; } }
    }

    public static InstalledThemeComponent? GetTheme(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        EnsureLoaded();
        lock (_lock)
        {
            return _themeMap.TryGetValue(id, out var t) ? t : null;
        }
    }

    public static InstalledAgentComponent? GetAgent(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        EnsureLoaded();
        lock (_lock)
        {
            return _agentMap.TryGetValue(id, out var comp) ? comp : null;
        }
    }

    public static InstalledLocaleComponent? GetLocale(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        EnsureLoaded();
        lock (_lock)
        {
            return _localeMap.TryGetValue(code, out var loc) ? loc : null;
        }
    }

    public static (string Key, string Name)[] GetAgentKeyNames()
    {
        EnsureLoaded();
        lock (_lock)
        {
            return _agents.Select(a => (a.Id, a.DisplayName)).ToArray();
        }
    }

    public static string GetAgentDisplayName(string id)
    {
        var comp = GetAgent(id);
        if (comp is not null) return comp.DisplayName;
        return id switch
        {
            "antigravity" => "Antigravity",
            "codex" => "Codex",
            "deepseek_harness" => "DeepSeek Harness",
            _ => string.IsNullOrWhiteSpace(id) ? "Agent" : id
        };
    }

    public static Color GetAgentBrandColor(string id)
    {
        var comp = GetAgent(id);
        if (comp is not null) return comp.AccentColor;
        return ComputeFallbackColor(id);
    }

    public static string ExpandEnvPath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var expanded = Environment.ExpandEnvironmentVariables(raw);
        if (expanded.Contains("%USERPROFILE%", StringComparison.OrdinalIgnoreCase))
        {
            expanded = expanded.Replace("%USERPROFILE%", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase);
        }
        if (expanded.Contains("%LOCALAPPDATA%", StringComparison.OrdinalIgnoreCase))
        {
            expanded = expanded.Replace("%LOCALAPPDATA%", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), StringComparison.OrdinalIgnoreCase);
        }
        return expanded;
    }

    // Initial publication never sends worker-thread notifications to UI subscribers.
    internal static void LoadInitial()
    {
        if (_loaded) return;
        lock (_lock)
        {
            if (_loaded) return;
            try { LoadComponents(); }
            catch
            {
                // Continue with empty defaults if the component directory cannot be read.
                // An explicit Reload can recover after access is restored.
                _loaded = true;
                throw;
            }
        }
    }

    public static void Reload()
    {
        LoadComponents();
        Changed?.Invoke();
    }

    private static void LoadComponents()
    {
        var agents = LoadAgents();
        var locales = LoadLocales();
        var themes = LoadThemes();
        var extensions = LoadExtensions();
        lock (_lock)
        {
            _agents = agents;
            _agentMap = agents.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
            _locales = locales;
            _localeMap = locales.ToDictionary(l => l.Code, StringComparer.OrdinalIgnoreCase);
            _themes = themes;
            _themeMap = themes.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
            _extensions = extensions;
            _loaded = true;
        }
    }

    private static List<InstalledThemeComponent> LoadThemes()
    {
        var list = new List<InstalledThemeComponent>();
        if (!Directory.Exists(ThemeComponentsRoot)) return list;
        foreach (var compDir in Directory.EnumerateDirectories(ThemeComponentsRoot))
        {
            try
            {
                var versionDir = ResolveActiveVersionDir(compDir, out var ptr);
                if (versionDir is null || (ptr is not null && !ptr.Enabled)) continue;
                var manifestPath = Path.Combine(versionDir, "manifest.json");
                if (!File.Exists(manifestPath)) continue;
                var manifest = JsonSerializer.Deserialize<ComponentManifestDto>(File.ReadAllText(manifestPath), JsonOpts);
                if (manifest is null || !string.Equals(manifest.Kind, "theme-pack", StringComparison.OrdinalIgnoreCase)) continue;
                var themeFile = manifest.Theme?.ThemeFile ?? "theme.json";
                var themePath = Path.Combine(versionDir, themeFile);
                if (!File.Exists(themePath)) continue;
                var accent = TryParseHexColor(manifest.Theme?.PreviewAccent ?? manifest.AccentColor) ?? ComputeFallbackColor(manifest.Id);
                var trust = !string.IsNullOrWhiteSpace(ptr?.TrustTier) ? ptr!.TrustTier : manifest.TrustTier;
                list.Add(new InstalledThemeComponent(
                    manifest.Id,
                    string.IsNullOrWhiteSpace(manifest.DisplayName) ? manifest.Id : manifest.DisplayName,
                    manifest.Version,
                    manifest.Author,
                    trust,
                    versionDir,
                    themePath,
                    manifest.Theme?.BaseMode,
                    accent));
            }
            catch { }
        }
        return list.OrderBy(t => t.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<InstalledExtensionComponent> LoadExtensions()
    {
        var list = new List<InstalledExtensionComponent>();
        if (!Directory.Exists(ExtensionComponentsRoot)) return list;
        foreach (var compDir in Directory.EnumerateDirectories(ExtensionComponentsRoot))
        {
            try
            {
                var versionDir = ResolveActiveVersionDir(compDir, out var ptr);
                if (versionDir is null || (ptr is not null && !ptr.Enabled)) continue;
                var manifestPath = Path.Combine(versionDir, "manifest.json");
                if (!File.Exists(manifestPath)) continue;
                var manifest = JsonSerializer.Deserialize<ComponentManifestDto>(File.ReadAllText(manifestPath), JsonOpts);
                if (manifest is null || !string.Equals(manifest.Kind, "extension-pack", StringComparison.OrdinalIgnoreCase)) continue;
                var trust = !string.IsNullOrWhiteSpace(ptr?.TrustTier) ? ptr!.TrustTier : manifest.TrustTier;
                list.Add(new InstalledExtensionComponent(
                    manifest.Id,
                    string.IsNullOrWhiteSpace(manifest.DisplayName) ? manifest.Id : manifest.DisplayName,
                    manifest.Version,
                    manifest.Author,
                    trust,
                    versionDir,
                    (manifest.Extension?.Capabilities ?? []).ToList(),
                    manifest.Extension?.Entry));
            }
            catch { }
        }
        return list.OrderBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void EnsureLoaded()
    {
        LoadInitial();
    }

    private static List<InstalledAgentComponent> LoadAgents()
    {
        var byId = new Dictionary<string, InstalledAgentComponent>(StringComparer.OrdinalIgnoreCase);

        // 1. Primary source: runtime installed components (<DataRoot>/components/agent-adapter/<id>/)
        var runtimeDir = AgentComponentsRoot;
        if (Directory.Exists(runtimeDir))
        {
            foreach (var compDir in Directory.EnumerateDirectories(runtimeDir))
            {
                var loaded = TryLoadAgentFromDir(compDir);
                if (loaded is not null)
                {
                    byId[loaded.Id] = loaded;
                }
            }
        }

        // 2. Fallback bootstrap: bundled DefaultComponents beside executable when runtime dir is empty
        if (byId.Count == 0)
        {
            var bundledDir = Path.Combine(AppContext.BaseDirectory, "DefaultComponents", "agent-adapter");
            if (Directory.Exists(bundledDir))
            {
                foreach (var compDir in Directory.EnumerateDirectories(bundledDir))
                {
                    var loaded = TryLoadAgentFromDir(compDir);
                    if (loaded is not null)
                    {
                        byId[loaded.Id] = loaded;
                    }
                }
            }
        }

        return byId.Values
            .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static InstalledAgentComponent? TryLoadAgentFromDir(string compDir)
    {
        try
        {
            var versionDir = ResolveActiveVersionDir(compDir, out var ptr);
            if (versionDir is null || (ptr is not null && !ptr.Enabled)) return null;

            var manifestPath = Path.Combine(versionDir, "manifest.json");
            if (!File.Exists(manifestPath)) return null;

            var manifest = JsonSerializer.Deserialize<ComponentManifestDto>(File.ReadAllText(manifestPath), JsonOpts);
            if (manifest is null || string.IsNullOrWhiteSpace(manifest.Id)) return null;
            if (!string.Equals(manifest.Kind, "agent-adapter", StringComparison.OrdinalIgnoreCase)) return null;

            var accent = TryParseHexColor(manifest.AccentColor) ?? ComputeFallbackColor(manifest.Id);
            var displayName = string.IsNullOrWhiteSpace(manifest.DisplayName) ? manifest.Id : manifest.DisplayName;
            var trust = !string.IsNullOrWhiteSpace(ptr?.TrustTier) ? ptr!.TrustTier : manifest.TrustTier;

            return new InstalledAgentComponent(
                manifest.Id,
                displayName,
                manifest.Version,
                manifest.Author,
                trust,
                versionDir,
                accent,
                manifest);
        }
        catch
        {
            return null;
        }
    }

    private static List<InstalledLocaleComponent> LoadLocales()
    {
        var byCode = new Dictionary<string, InstalledLocaleComponent>(StringComparer.OrdinalIgnoreCase);

        // 1. Standard locale-pack components (<DataRoot>/components/locale-pack/<code>/)
        var localeRoot = LocaleComponentsRoot;
        if (Directory.Exists(localeRoot))
        {
            foreach (var compDir in Directory.EnumerateDirectories(localeRoot))
            {
                var loaded = TryLoadLocaleFromDir(compDir);
                if (loaded is not null)
                {
                    byCode[loaded.Code] = loaded;
                }
            }
        }

        // 2. Drop-in loose community JSON files under <DataRoot>/locales/<code>.json
        var looseDir = Path.Combine(ResolveDataRoot(), "locales");
        if (Directory.Exists(looseDir))
        {
            foreach (var file in Directory.EnumerateFiles(looseDir, "*.json"))
            {
                var code = Path.GetFileNameWithoutExtension(file);
                if (string.IsNullOrWhiteSpace(code) || byCode.ContainsKey(code)) continue;
                byCode[code] = new InstalledLocaleComponent(
                    code,
                    code,
                    code,
                    "local",
                    "Local Override",
                    "community",
                    file);
            }
        }

        return byCode.Values
            .OrderBy(l => l.NativeName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static InstalledLocaleComponent? TryLoadLocaleFromDir(string compDir)
    {
        try
        {
            var versionDir = ResolveActiveVersionDir(compDir, out var ptr);
            if (versionDir is null || (ptr is not null && !ptr.Enabled)) return null;

            var manifestPath = Path.Combine(versionDir, "manifest.json");
            if (!File.Exists(manifestPath)) return null;

            var manifest = JsonSerializer.Deserialize<ComponentManifestDto>(File.ReadAllText(manifestPath), JsonOpts);
            if (manifest is null || !string.Equals(manifest.Kind, "locale-pack", StringComparison.OrdinalIgnoreCase))
                return null;

            var code = !string.IsNullOrWhiteSpace(manifest.Locale?.Code) ? manifest.Locale!.Code : manifest.Id;
            if (string.IsNullOrWhiteSpace(code)) return null;

            var stringsRel = string.IsNullOrWhiteSpace(manifest.Locale?.StringsFile) ? "strings.json" : manifest.Locale!.StringsFile;
            var stringsPath = Path.Combine(versionDir, stringsRel);
            if (!File.Exists(stringsPath)) return null;

            var native = !string.IsNullOrWhiteSpace(manifest.Locale?.NativeName)
                ? manifest.Locale!.NativeName!
                : (string.IsNullOrWhiteSpace(manifest.DisplayName) ? code : manifest.DisplayName);
            var trust = !string.IsNullOrWhiteSpace(ptr?.TrustTier) ? ptr!.TrustTier : manifest.TrustTier;

            return new InstalledLocaleComponent(
                code,
                manifest.DisplayName,
                native,
                manifest.Version,
                manifest.Author,
                trust,
                stringsPath);
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveActiveVersionDir(string compDir, out ComponentPointerDto? pointer)
    {
        pointer = null;
        var ptrPath = Path.Combine(compDir, "current.json");
        if (File.Exists(ptrPath))
        {
            pointer = JsonSerializer.Deserialize<ComponentPointerDto>(File.ReadAllText(ptrPath), JsonOpts);
            if (pointer is not null && !string.IsNullOrWhiteSpace(pointer.ActiveVersion))
            {
                var candidate = Path.Combine(compDir, pointer.ActiveVersion);
                if (Directory.Exists(candidate)) return candidate;
            }
        }
        // Fallback: direct manifest.json inside compDir (used by DefaultComponents or dev templates)
        if (File.Exists(Path.Combine(compDir, "manifest.json")))
        {
            return compDir;
        }
        return null;
    }

    private static Color? TryParseHexColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        var s = hex.Trim().TrimStart('#');
        try
        {
            if (s.Length == 6)
            {
                var r = Convert.ToByte(s[0..2], 16);
                var g = Convert.ToByte(s[2..4], 16);
                var b = Convert.ToByte(s[4..6], 16);
                return Color.FromArgb(255, r, g, b);
            }
            if (s.Length == 8)
            {
                var a = Convert.ToByte(s[0..2], 16);
                var r = Convert.ToByte(s[2..4], 16);
                var g = Convert.ToByte(s[4..6], 16);
                var b = Convert.ToByte(s[6..8], 16);
                return Color.FromArgb(a, r, g, b);
            }
        }
        catch { }
        return null;
    }

    private static Color ComputeFallbackColor(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return Color.FromArgb(255, 148, 163, 184);
        Color[] palette =
        [
            Color.FromArgb(255, 66, 153, 255),
            Color.FromArgb(255, 118, 134, 255),
            Color.FromArgb(255, 56, 189, 248),
            Color.FromArgb(255, 16, 185, 129),
            Color.FromArgb(255, 245, 158, 11),
            Color.FromArgb(255, 236, 72, 153)
        ];
        uint hash = 2166136261;
        foreach (var ch in id.ToLowerInvariant())
        {
            hash = (hash ^ ch) * 16777619;
        }
        return palette[hash % (uint)palette.Length];
    }
}
