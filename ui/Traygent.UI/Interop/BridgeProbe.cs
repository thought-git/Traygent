using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Traygent.UI.Interop;

// Configuration is evidence of installation only. A running host is not a handshake.
internal static class BridgeProbe
{
    internal enum DiagnosticStatus
    {
        Pass,
        ActionNeeded,
        Warn,
        Unknown
    }

    internal sealed record DiagnosticCheckItem(
        string Id,
        string TitleKey,
        DiagnosticStatus Status,
        string DetailKey,
        string? DetailArg = null,
        string? ActionHintKey = null);

    internal sealed record AgentDiagnosticReport(
        string AgentId,
        string DisplayName,
        string ComponentVersion,
        string OverallState,
        bool HostRunning,
        DateTimeOffset? LastEventUtc,
        string? LastEventKind,
        List<DiagnosticCheckItem> Checks);
    internal static string? Check(string id, string profile, string? codexHome)
    {
        try
        {
            if (id == "codex")
                return Codex(string.IsNullOrWhiteSpace(codexHome) ? Path.Combine(profile, ".codex") : codexHome);
            if (id == "deepseek_harness")
                return Dsh(Path.Combine(profile, ".dsh", "profiles", "desktop"));
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or ArgumentException or RegexMatchTimeoutException)
        {
            return "unknown";
        }
    }

    private static bool Disabled(JsonElement item) =>
        (item.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False)
        || (item.TryGetProperty("disabled", out var disabled) && disabled.ValueKind == JsonValueKind.True);

    private static string Codex(string home)
    {
        var path = Path.GetFullPath(Path.Combine(home, "hooks.json"));
        if (!File.Exists(path)) return "missing";
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        if (!doc.RootElement.TryGetProperty("hooks", out var hooks)) return "missing";
        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var evt in hooks.EnumerateObject())
        {
            var name = Regex.Replace(evt.Name, "([a-z])([A-Z])", "$1_$2").ToLowerInvariant();
            int groupIndex = -1;
            foreach (var group in evt.Value.EnumerateArray())
            {
                groupIndex++;
                if (!group.TryGetProperty("hooks", out var entries)) continue;
                int index = -1;
                foreach (var hook in entries.EnumerateArray())
                {
                    index++;
                    if (!hook.TryGetProperty("command", out var cmd)) continue;
                    var command = cmd.GetString() ?? "";
                    if (!command.Contains("adapter-codex", StringComparison.OrdinalIgnoreCase)
                        && !(command.Contains("dock-hook", StringComparison.OrdinalIgnoreCase)
                             && command.Contains("codex", StringComparison.OrdinalIgnoreCase))) continue;
                    if (Disabled(group) || Disabled(hook)) return "disabled";
                    required.Add($"{path}:{name}:{groupIndex}:{index}");
                }
            }
        }
        if (required.Count == 0) return "missing";
        var config = Path.Combine(home, "config.toml");
        if (!File.Exists(config)) return "review";
        var reviewed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string section = "";
        foreach (var raw in File.ReadLines(config))
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                section = line.Split('#')[0].Trim().Trim('[', ']');
                continue;
            }
            if (section == "features" && Regex.IsMatch(line, @"^(?:codex_)?hooks\s*=\s*false\b"))
                return "disabled";
            if (!section.StartsWith("hooks.state.", StringComparison.Ordinal)) continue;
            var key = section["hooks.state.".Length..].Trim('\'','"').Replace(@"\\", @"\").Replace('/', Path.DirectorySeparatorChar);
            if (!required.Contains(key)) continue;
            if (Regex.IsMatch(line, @"^enabled\s*=\s*false\b")) return "disabled";
            if (Regex.IsMatch(line, @"^trusted_hash\s*=\s*[""']sha256:[a-fA-F0-9]{64}[""']\s*(?:#.*)?$"))
                reviewed.Add(key);
        }
        // Presence of a review record doesn't prove it still matches the current command.
        return reviewed.Count != required.Count ? "review" : "configured";
    }

    private static string Dsh(string dir)
    {
        const string plugin = "dsh-traygent";
        var package = Path.Combine(dir, "package.json");
        if (!File.Exists(package)) return "missing";
        using var doc = JsonDocument.Parse(File.ReadAllText(package));
        var root = doc.RootElement;
        if (!root.TryGetProperty("dependencies", out var deps) || !deps.TryGetProperty(plugin, out _))
            return "missing";
        if (!root.TryGetProperty("dsh", out var dsh) || !dsh.TryGetProperty("profile", out var profile)
            || !profile.TryGetProperty("bundles", out var bundles)
            || !bundles.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == plugin))
            return "disabled";
        var cordis = CheckDshCordis(dir);
        if (cordis == "disabled") return "disabled";
        if (cordis == "unknown") return "unknown";
        return File.Exists(Path.Combine(dir, "node_modules", plugin, "package.json")) ? "configured" : "unavailable";
    }

    /// Parses cordis.yml / cordis.patch.yml per YAML list entry so field order
    /// (e.g. `config: { enabled: false }` before or after `name: dsh-traygent`)
    /// does not affect detection. Returns "enabled", "disabled", or "unknown".
    internal static string CheckDshCordis(string dir)
    {
        foreach (var file in new[] { "cordis.yml", "cordis.patch.yml" })
        {
            var path = Path.Combine(dir, file);
            if (!File.Exists(path)) continue;
            var status = InspectCordisYamlFile(path);
            if (status != "enabled") return status;
        }
        return "enabled";
    }

    private static string InspectCordisYamlFile(string path)
    {
        var rawLines = File.ReadAllLines(path);
        var entries = new List<List<(int Indent, string Text)>>();
        int? listIndent = null;
        List<(int Indent, string Text)>? current = null;

        foreach (var raw in rawLines)
        {
            if (raw.Contains('\t')) return "unknown";
            var stripped = StripYamlComment(raw);
            if (string.IsNullOrWhiteSpace(stripped)) continue;

            var indent = 0;
            while (indent < stripped.Length && stripped[indent] == ' ') indent++;
            var trimmed = stripped[indent..].TrimEnd();

            // Flow-style YAML referencing dsh-traygent cannot be reliably parsed with line rules -> conservative unknown
            if ((trimmed.Contains('{') || trimmed.Contains('['))
                && trimmed.Contains("dsh-traygent", StringComparison.OrdinalIgnoreCase))
            {
                return "unknown";
            }

            // Detect top-level plugin list item (`- ...` at listIndent)
            var isListItem = trimmed == "-" || trimmed.StartsWith("- ", StringComparison.Ordinal);
            if (isListItem && (listIndent is null || indent <= listIndent.Value))
            {
                listIndent ??= indent;
                if (indent < listIndent.Value) listIndent = indent;
                current = [];
                entries.Add(current);
                var afterDash = trimmed.Length > 2 ? trimmed[2..].TrimStart() : "";
                if (!string.IsNullOrEmpty(afterDash))
                {
                    current.Add((indent + 2, afterDash));
                }
                continue;
            }

            if (current is not null && listIndent.HasValue && indent > listIndent.Value)
            {
                current.Add((indent, trimmed));
            }
            else if (listIndent is null && trimmed.EndsWith(':'))
            {
                // Top-level mapping key such as `plugins:` preceding list items
                continue;
            }
            else if (trimmed.StartsWith("---", StringComparison.Ordinal)
                || trimmed.StartsWith("...", StringComparison.Ordinal)
                || trimmed is "[]" or "{}")
            {
                continue;
            }
            else
            {
                // Unrecognized top-level structure -> conservative unknown if it mentions dsh-traygent or looks malformed
                if (trimmed.Contains("dsh-traygent", StringComparison.OrdinalIgnoreCase)
                    || !trimmed.Contains(':'))
                {
                    return "unknown";
                }
                current = null;
            }
        }

        foreach (var entry in entries)
        {
            if (entry.Count == 0) continue;
            var propIndent = entry.Min(x => x.Indent);
            bool isTarget = false;
            bool hasDisabled = false;
            bool hasAmbiguousToggle = false;
            bool inConfig = false;
            int? configChildIndent = null;

            foreach (var (indent, text) in entry)
            {
                if (indent == propIndent)
                {
                    inConfig = false;
                    configChildIndent = null;
                    if (text.StartsWith("- ", StringComparison.Ordinal) || text == "-") continue;

                    if (TryParseYamlKeyValue(text, out var key, out var val))
                    {
                        if (key is "id" or "name")
                        {
                            if (string.Equals(UnquoteYaml(val), "dsh-traygent", StringComparison.OrdinalIgnoreCase))
                                isTarget = true;
                        }
                        else if (key == "config")
                        {
                            if (string.IsNullOrEmpty(val))
                            {
                                inConfig = true;
                                configChildIndent = null;
                            }
                            else
                            {
                                hasAmbiguousToggle = true;
                            }
                        }
                        else if (key == "enabled")
                        {
                            if (string.Equals(val, "false", StringComparison.OrdinalIgnoreCase)) hasDisabled = true;
                            else if (!string.Equals(val, "true", StringComparison.OrdinalIgnoreCase)) hasAmbiguousToggle = true;
                        }
                        else if (key == "disabled")
                        {
                            if (string.Equals(val, "true", StringComparison.OrdinalIgnoreCase)) hasDisabled = true;
                            else if (!string.Equals(val, "false", StringComparison.OrdinalIgnoreCase)) hasAmbiguousToggle = true;
                        }
                    }
                    else
                    {
                        hasAmbiguousToggle = true;
                    }
                }
                else if (inConfig && indent > propIndent)
                {
                    // Ignore deeper nested lists/mappings inside config (e.g. `tags:\n  - foo`)
                    if (text.StartsWith("- ", StringComparison.Ordinal) || text == "-") continue;
                    configChildIndent ??= indent;
                    if (indent != configChildIndent.Value) continue;

                    if (TryParseYamlKeyValue(text, out var cKey, out var cVal))
                    {
                        if (cKey == "enabled")
                        {
                            if (string.Equals(cVal, "false", StringComparison.OrdinalIgnoreCase)) hasDisabled = true;
                            else if (!string.Equals(cVal, "true", StringComparison.OrdinalIgnoreCase)) hasAmbiguousToggle = true;
                        }
                        else if (cKey == "disabled")
                        {
                            if (string.Equals(cVal, "true", StringComparison.OrdinalIgnoreCase)) hasDisabled = true;
                            else if (!string.Equals(cVal, "false", StringComparison.OrdinalIgnoreCase)) hasAmbiguousToggle = true;
                        }
                    }
                }
            }

            if (isTarget)
            {
                if (hasDisabled) return "disabled";
                if (hasAmbiguousToggle) return "unknown";
            }
        }

        return "enabled";
    }

    private static string StripYamlComment(string line)
    {
        bool inSingle = false, inDouble = false;
        for (int i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == '"' && !inSingle) inDouble = !inDouble;
            else if (c == '#' && !inSingle && !inDouble && (i == 0 || line[i - 1] == ' '))
                return line[..i];
        }
        return line;
    }

    private static bool TryParseYamlKeyValue(string text, out string key, out string val)
    {
        key = "";
        val = "";
        var colon = text.IndexOf(':');
        if (colon <= 0) return false;
        key = text[..colon].Trim();
        val = text[(colon + 1)..].Trim();
        return !string.IsNullOrEmpty(key);
    }

    private static string UnquoteYaml(string s)
    {
        if (s.Length >= 2 && ((s[0] == '\'' && s[^1] == '\'') || (s[0] == '"' && s[^1] == '"')))
            return s[1..^1];
        return s;
    }

    internal static AgentDiagnosticReport InspectAgent(
        string id,
        string displayName,
        string componentVersion,
        string profile,
        string? codexHome,
        bool componentInstalled,
        bool componentEnabled,
        bool hostRunning,
        DateTimeOffset? lastEventUtc,
        string? lastEventKind,
        Func<bool>? fallbackMarkersCheck = null)
    {
        var checks = new List<DiagnosticCheckItem>();

        // 1. Component installation & enabled state
        if (!componentInstalled)
        {
            checks.Add(new DiagnosticCheckItem(
                "component", "diag.chk_component", DiagnosticStatus.ActionNeeded,
                "diag.detail_comp_missing", null, "diag.hint_install_comp"));
        }
        else if (!componentEnabled)
        {
            checks.Add(new DiagnosticCheckItem(
                "component", "diag.chk_component", DiagnosticStatus.ActionNeeded,
                "diag.detail_comp_disabled", null, "diag.hint_enable_comp"));
        }
        else
        {
            checks.Add(new DiagnosticCheckItem(
                "component", "diag.chk_component", DiagnosticStatus.Pass,
                "diag.detail_comp_ok", componentVersion));
        }

        // 2. Host-specific read-only config checks
        string overall;
        if (!componentInstalled)
        {
            overall = "missing";
        }
        else if (!componentEnabled)
        {
            overall = "disabled";
        }
        else if (id == "codex")
        {
            overall = InspectCodex(
                string.IsNullOrWhiteSpace(codexHome) ? Path.Combine(profile, ".codex") : codexHome,
                checks);
        }
        else if (id == "deepseek_harness")
        {
            overall = InspectDsh(Path.Combine(profile, ".dsh", "profiles", "desktop"), checks);
        }
        else
        {
            var ok = false;
            try { ok = fallbackMarkersCheck?.Invoke() ?? false; }
            catch { overall = "unknown"; goto AfterConfig; }
            checks.Add(new DiagnosticCheckItem(
                "bridge_config", "diag.chk_bridge_config",
                ok ? DiagnosticStatus.Pass : DiagnosticStatus.ActionNeeded,
                ok ? "diag.detail_generic_ok" : "diag.detail_generic_missing",
                null,
                ok ? null : "diag.hint_reinstall_comp"));
            overall = ok ? "configured" : "missing";
        }

    AfterConfig:
        // 3. Host process running status (informational, not a handshake)
        checks.Add(new DiagnosticCheckItem(
            "host_process", "diag.chk_host_process",
            hostRunning ? DiagnosticStatus.Pass : DiagnosticStatus.Warn,
            hostRunning ? "diag.detail_host_running" : "diag.detail_host_stopped",
            null,
            hostRunning ? null : "diag.hint_start_host"));

        // 4. Recent Hub event in current session
        if (lastEventUtc.HasValue)
        {
            checks.Add(new DiagnosticCheckItem(
                "recent_event", "diag.chk_recent_event", DiagnosticStatus.Pass,
                "diag.detail_event_recent", lastEventKind ?? "event"));
        }
        else
        {
            checks.Add(new DiagnosticCheckItem(
                "recent_event", "diag.chk_recent_event",
                overall == "configured" ? DiagnosticStatus.Warn : DiagnosticStatus.Unknown,
                "diag.detail_event_none", null,
                overall == "configured" ? "diag.hint_trigger_event" : null));
        }

        return new AgentDiagnosticReport(
            id, displayName, componentVersion, overall, hostRunning, lastEventUtc, lastEventKind, checks);
    }

    private static string InspectCodex(string home, List<DiagnosticCheckItem> checks)
    {
        var hooksPath = Path.GetFullPath(Path.Combine(home, "hooks.json"));
        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hookDisabled = false;
        try
        {
            if (!File.Exists(hooksPath))
            {
                checks.Add(new DiagnosticCheckItem(
                    "codex_hooks", "diag.chk_codex_hooks", DiagnosticStatus.ActionNeeded,
                    "diag.detail_codex_hooks_missing", null, "diag.hint_reinstall_comp"));
                return "missing";
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(hooksPath));
            if (doc.RootElement.TryGetProperty("hooks", out var hooks))
            {
                foreach (var evt in hooks.EnumerateObject())
                {
                    var name = Regex.Replace(evt.Name, "([a-z])([A-Z])", "$1_$2").ToLowerInvariant();
                    int groupIndex = -1;
                    foreach (var group in evt.Value.EnumerateArray())
                    {
                        groupIndex++;
                        if (!group.TryGetProperty("hooks", out var entries)) continue;
                        int index = -1;
                        foreach (var hook in entries.EnumerateArray())
                        {
                            index++;
                            if (!hook.TryGetProperty("command", out var cmd)) continue;
                            var command = cmd.GetString() ?? "";
                            if (!command.Contains("adapter-codex", StringComparison.OrdinalIgnoreCase)
                                && !(command.Contains("dock-hook", StringComparison.OrdinalIgnoreCase)
                                     && command.Contains("codex", StringComparison.OrdinalIgnoreCase))) continue;
                            if (Disabled(group) || Disabled(hook)) hookDisabled = true;
                            required.Add($"{hooksPath}:{name}:{groupIndex}:{index}");
                        }
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            checks.Add(new DiagnosticCheckItem(
                "codex_hooks", "diag.chk_codex_hooks", DiagnosticStatus.Unknown,
                "diag.detail_file_unreadable", null, "diag.hint_check_permissions"));
            return "unknown";
        }

        if (required.Count == 0)
        {
            checks.Add(new DiagnosticCheckItem(
                "codex_hooks", "diag.chk_codex_hooks", DiagnosticStatus.ActionNeeded,
                "diag.detail_codex_hooks_missing", null, "diag.hint_reinstall_comp"));
            return "missing";
        }
        if (hookDisabled)
        {
            checks.Add(new DiagnosticCheckItem(
                "codex_hooks", "diag.chk_codex_hooks", DiagnosticStatus.ActionNeeded,
                "diag.detail_codex_hooks_disabled", null, "diag.hint_codex_enable_hooks"));
            return "disabled";
        }
        checks.Add(new DiagnosticCheckItem(
            "codex_hooks", "diag.chk_codex_hooks", DiagnosticStatus.Pass,
            "diag.detail_codex_hooks_ok", required.Count.ToString()));

        // Check config.toml for feature flag & review trust state
        var configPath = Path.Combine(home, "config.toml");
        try
        {
            if (!File.Exists(configPath))
            {
                checks.Add(new DiagnosticCheckItem(
                    "codex_review", "diag.chk_codex_review", DiagnosticStatus.ActionNeeded,
                    "diag.detail_codex_review_needed", null, "diag.hint_codex_review"));
                return "review";
            }
            var reviewed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string section = "";
            foreach (var raw in File.ReadLines(configPath))
            {
                var line = raw.Trim();
                if (line.StartsWith('['))
                {
                    section = line.Split('#')[0].Trim().Trim('[', ']');
                    continue;
                }
                if (section == "features" && Regex.IsMatch(line, @"^(?:codex_)?hooks\s*=\s*false\b"))
                {
                    checks.Add(new DiagnosticCheckItem(
                        "codex_review", "diag.chk_codex_review", DiagnosticStatus.ActionNeeded,
                        "diag.detail_codex_feature_off", null, "diag.hint_codex_enable_hooks"));
                    return "disabled";
                }
                if (!section.StartsWith("hooks.state.", StringComparison.Ordinal)) continue;
                var key = section["hooks.state.".Length..].Trim('\'', '"').Replace(@"\\", @"\").Replace('/', Path.DirectorySeparatorChar);
                if (!required.Contains(key)) continue;
                if (Regex.IsMatch(line, @"^enabled\s*=\s*false\b"))
                {
                    checks.Add(new DiagnosticCheckItem(
                        "codex_review", "diag.chk_codex_review", DiagnosticStatus.ActionNeeded,
                        "diag.detail_codex_hooks_disabled", null, "diag.hint_codex_enable_hooks"));
                    return "disabled";
                }
                if (Regex.IsMatch(line, @"^trusted_hash\s*=\s*[""']sha256:[a-fA-F0-9]{64}[""']\s*(?:#.*)?$"))
                    reviewed.Add(key);
            }
            if (reviewed.Count != required.Count)
            {
                checks.Add(new DiagnosticCheckItem(
                    "codex_review", "diag.chk_codex_review", DiagnosticStatus.ActionNeeded,
                    "diag.detail_codex_review_needed", $"{reviewed.Count}/{required.Count}", "diag.hint_codex_review"));
                return "review";
            }
            checks.Add(new DiagnosticCheckItem(
                "codex_review", "diag.chk_codex_review", DiagnosticStatus.Pass,
                "diag.detail_codex_review_ok", $"{reviewed.Count}/{required.Count}"));
            return "configured";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or RegexMatchTimeoutException)
        {
            checks.Add(new DiagnosticCheckItem(
                "codex_review", "diag.chk_codex_review", DiagnosticStatus.Unknown,
                "diag.detail_file_unreadable", null, "diag.hint_check_permissions"));
            return "unknown";
        }
    }

    private static string InspectDsh(string dir, List<DiagnosticCheckItem> checks)
    {
        const string plugin = "dsh-traygent";
        var pkgPath = Path.Combine(dir, "package.json");
        try
        {
            if (!File.Exists(pkgPath))
            {
                checks.Add(new DiagnosticCheckItem(
                    "dsh_profile", "diag.chk_dsh_profile", DiagnosticStatus.ActionNeeded,
                    "diag.detail_dsh_pkg_missing", null, "diag.hint_reinstall_comp"));
                return "missing";
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(pkgPath));
            var root = doc.RootElement;
            if (!root.TryGetProperty("dependencies", out var deps) || !deps.TryGetProperty(plugin, out _))
            {
                checks.Add(new DiagnosticCheckItem(
                    "dsh_profile", "diag.chk_dsh_profile", DiagnosticStatus.ActionNeeded,
                    "diag.detail_dsh_dep_missing", null, "diag.hint_reinstall_comp"));
                return "missing";
            }
            var inBundles = root.TryGetProperty("dsh", out var dsh)
                && dsh.TryGetProperty("profile", out var prof)
                && prof.TryGetProperty("bundles", out var bundles)
                && bundles.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == plugin);
            if (!inBundles)
            {
                checks.Add(new DiagnosticCheckItem(
                    "dsh_profile", "diag.chk_dsh_profile", DiagnosticStatus.ActionNeeded,
                    "diag.detail_dsh_bundle_off", null, "diag.hint_dsh_enable_plugin"));
                return "disabled";
            }
            checks.Add(new DiagnosticCheckItem(
                "dsh_profile", "diag.chk_dsh_profile", DiagnosticStatus.Pass,
                "diag.detail_dsh_profile_ok"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            checks.Add(new DiagnosticCheckItem(
                "dsh_profile", "diag.chk_dsh_profile", DiagnosticStatus.Unknown,
                "diag.detail_file_unreadable", null, "diag.hint_check_permissions"));
            return "unknown";
        }

        // Check cordis.yml / cordis.patch.yml using the exact same shared parser as Dsh()
        try
        {
            var cordis = CheckDshCordis(dir);
            if (cordis == "disabled")
            {
                checks.Add(new DiagnosticCheckItem(
                    "dsh_cordis", "diag.chk_dsh_cordis", DiagnosticStatus.ActionNeeded,
                    "diag.detail_dsh_cordis_disabled", null, "diag.hint_dsh_enable_plugin"));
                return "disabled";
            }
            if (cordis == "unknown")
            {
                checks.Add(new DiagnosticCheckItem(
                    "dsh_cordis", "diag.chk_dsh_cordis", DiagnosticStatus.Unknown,
                    "diag.detail_file_unreadable", null, "diag.hint_check_permissions"));
                return "unknown";
            }
            checks.Add(new DiagnosticCheckItem(
                "dsh_cordis", "diag.chk_dsh_cordis", DiagnosticStatus.Pass,
                "diag.detail_dsh_cordis_ok"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or RegexMatchTimeoutException)
        {
            checks.Add(new DiagnosticCheckItem(
                "dsh_cordis", "diag.chk_dsh_cordis", DiagnosticStatus.Unknown,
                "diag.detail_file_unreadable", null, "diag.hint_check_permissions"));
            return "unknown";
        }

        // Check node_modules link
        var nmPkg = Path.Combine(dir, "node_modules", plugin, "package.json");
        var linked = File.Exists(nmPkg);
        checks.Add(new DiagnosticCheckItem(
            "dsh_link", "diag.chk_dsh_link",
            linked ? DiagnosticStatus.Pass : DiagnosticStatus.ActionNeeded,
            linked ? "diag.detail_dsh_link_ok" : "diag.detail_dsh_link_missing",
            null,
            linked ? null : "diag.hint_reinstall_comp"));
        return linked ? "configured" : "unavailable";
    }

    /// <summary>
    /// Builds a strictly redacted plain-text diagnostic summary safe to share in issue reports.
    /// Never includes usernames, absolute paths, hashes, secrets, or session content.
    /// </summary>
    internal static string BuildRedactedSummary(string appVersion, IReadOnlyList<AgentDiagnosticReport> reports,
        Func<string, string>? text = null, Func<string, string, string>? format = null,
        Func<AgentDiagnosticReport, string>? badge = null)
    {
        var sb = new StringBuilder();
        if (text != null && format != null && badge != null)
        {
            sb.AppendLine($"Traygent · {text("diag.header")} (v{appVersion})");
            sb.AppendLine($"Windows {Environment.OSVersion.Version} · {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC");
            foreach (var r in reports)
            {
                sb.AppendLine($"[{r.AgentId}] v{r.ComponentVersion} · {badge(r)}");
                foreach (var c in r.Checks)
                {
                    var status = text(c.Status switch {
                        DiagnosticStatus.Pass => "diag.st_pass",
                        DiagnosticStatus.ActionNeeded => "diag.st_action",
                        DiagnosticStatus.Warn => "diag.st_warn",
                        _ => "diag.st_unknown"
                    });
                    var details = string.IsNullOrWhiteSpace(c.DetailArg) ? text(c.DetailKey)
                        : format(c.DetailKey, SanitizeSummaryArg(c.DetailArg));
                    sb.AppendLine($"  - {text(c.TitleKey)} [{status}] {details}");
                    if (!string.IsNullOrWhiteSpace(c.ActionHintKey)) sb.AppendLine("    " + text(c.ActionHintKey));
                }
            }
            return sb.ToString().TrimEnd();
        }
        sb.AppendLine($"Traygent Diagnostics Summary (v{appVersion})");
        sb.AppendLine($"OS: Windows {Environment.OSVersion.Version.Major}.{Environment.OSVersion.Version.Minor} (Build {Environment.OSVersion.Version.Build})");
        sb.AppendLine($"Timestamp (UTC): {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm}Z");
        sb.AppendLine();
        foreach (var r in reports)
        {
            sb.AppendLine($"[{r.AgentId}] v{r.ComponentVersion} | state={r.OverallState} | host_running={(r.HostRunning ? "yes" : "no")} | recent_event={(r.LastEventUtc.HasValue ? "yes" : "no")}");
            foreach (var c in r.Checks)
            {
                var argSuffix = string.IsNullOrWhiteSpace(c.DetailArg) ? "" : $" ({SanitizeSummaryArg(c.DetailArg)})";
                var hintSuffix = string.IsNullOrWhiteSpace(c.ActionHintKey) ? "" : $" -> {c.ActionHintKey}";
                sb.AppendLine($"  - {c.Id}: {c.Status} [{c.DetailKey}]{argSuffix}{hintSuffix}");
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static string SanitizeSummaryArg(string value)
    {
        // Strip any path separators or hash-like tokens defensively.
        if (value.Contains('\\') || value.Contains('/') || value.Contains(':') || value.Length > 32)
            return "redacted";
        return value;
    }
}
