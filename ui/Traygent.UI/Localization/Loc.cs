using System.Globalization;
using System.Text.Json;
using Traygent.UI.Components;

namespace Traygent.UI.Localization;

public sealed record LocaleOption(string Code, string NativeName, bool IsBuiltIn, string? Version = null, string? Author = null);

/// <summary>
/// Lightweight runtime JSON localization service supporting instant language switching without restart,
/// automatic fallback to en-US, built-in zh-CN/en-US bundles, and community locale-pack components.
/// </summary>
public static class Loc
{
    private static readonly object _lock = new();
    private static Dictionary<string, string> _current = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, string> _fallback = new(StringComparer.OrdinalIgnoreCase);
    private static string _activeLocale = "zh-CN";
    private static bool _initialized;

    public static string ActiveLocale => _activeLocale;

    public static IReadOnlyList<LocaleOption> GetAvailableLocales()
    {
        var list = new List<LocaleOption>
        {
            new("zh-CN", "简体中文", true),
            new("en-US", "English", true)
        };
        foreach (var ext in ComponentRegistry.ExternalLocales)
        {
            if (list.Any(x => string.Equals(x.Code, ext.Code, StringComparison.OrdinalIgnoreCase)))
                continue;
            list.Add(new LocaleOption(ext.Code, ext.NativeName, false, ext.Version, ext.Author));
        }
        return list;
    }

    public static bool IsKnownLocale(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode) || mode == "system") return true;
        return GetAvailableLocales().Any(x => string.Equals(x.Code, mode, StringComparison.OrdinalIgnoreCase));
    }

    public static void SetLanguage(string mode, bool forceReload = false)
    {
        var target = ResolveLocaleCode(mode);
        lock (_lock)
        {
            if (_initialized && !forceReload && string.Equals(_activeLocale, target, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (!_initialized || forceReload)
            {
                _fallback = LoadLocaleDictionary("en-US");
            }
            _activeLocale = target;
            _current = LoadLocaleDictionary(target);
            _initialized = true;
        }
    }

    public static string ResolveLocaleCode(string? mode)
    {
        if (!string.IsNullOrWhiteSpace(mode) && !string.Equals(mode, "system", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(mode, "zh-CN", StringComparison.OrdinalIgnoreCase)) return "zh-CN";
            if (string.Equals(mode, "en-US", StringComparison.OrdinalIgnoreCase)) return "en-US";
            var ext = ComponentRegistry.GetLocale(mode);
            if (ext is not null) return ext.Code;
        }

        var uiCulture = CultureInfo.CurrentUICulture.Name;
        var exactExt = ComponentRegistry.GetLocale(uiCulture);
        if (exactExt is not null) return exactExt.Code;
        return uiCulture.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh-CN" : "en-US";
    }

    public static string T(string key)
    {
        EnsureInitialized();
        lock (_lock)
        {
            if (_current.TryGetValue(key, out var val) && !string.IsNullOrEmpty(val))
                return val;
            if (_fallback.TryGetValue(key, out var fb) && !string.IsNullOrEmpty(fb))
                return fb;
        }
        return key;
    }

    public static string F(string key, params object[] args)
    {
        var fmt = T(key);
        try
        {
            return string.Format(fmt, args);
        }
        catch
        {
            return fmt;
        }
    }

    /// <summary>
    /// Converts Win32 pipe-delimited filter strings ("Label|*.ext|...") into NUL-terminated OPENFILENAME filters.
    /// </summary>
    public static string Win32Filter(string key)
        => T(key).Replace('|', '\0') + "\0\0";

    /// <summary>
    /// Translates backend semantic i18n keys ("i18n:status.running" or "i18n:title.invoke_tool:foo")
    /// while passing plain external plugin text through untouched.
    /// </summary>
    public static string TranslateBackendText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        if (!raw.StartsWith("i18n:", StringComparison.Ordinal)) return raw;

        var body = raw[5..];
        var sepIdx = body.IndexOf(':');
        if (sepIdx > 0)
        {
            var key = body[..sepIdx];
            var arg = body[(sepIdx + 1)..];
            return F(key, arg);
        }
        return T(body);
    }

    private static void EnsureInitialized()
    {
        if (_initialized) return;
        SetLanguage("system");
    }

    private static Dictionary<string, string> LoadLocaleDictionary(string locale)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 1. Built-in bundled locale JSON next to executable
        var bundledPath = Path.Combine(AppContext.BaseDirectory, "Locales", $"{locale}.json");
        MergeJsonFile(bundledPath, merged);

        // 2. Installed community/official locale-pack component
        var extComp = ComponentRegistry.GetLocale(locale);
        if (extComp is not null)
        {
            MergeJsonFile(extComp.StringsPath, merged);
        }

        // 3. Optional local translator override under <DataRoot>\locales\
        var overridePath = Path.Combine(ComponentRegistry.ResolveDataRoot(), "locales", $"{locale}.json");
        MergeJsonFile(overridePath, merged);

        return merged;
    }

    private static void MergeJsonFile(string path, Dictionary<string, string> target)
    {
        try
        {
            if (!File.Exists(path)) return;
            var json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (parsed is null) return;
            foreach (var kv in parsed)
            {
                target[kv.Key] = kv.Value;
            }
        }
        catch { }
    }
}
