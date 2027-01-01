using Traygent.UI.Localization;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Traygent.UI.Components;

public sealed class InstalledComponentDto
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = string.Empty;
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("display_name")] public string DisplayName { get; set; } = string.Empty;
    [JsonPropertyName("active_version")] public string ActiveVersion { get; set; } = string.Empty;
    [JsonPropertyName("previous_version")] public string? PreviousVersion { get; set; }
    [JsonPropertyName("can_rollback")] public bool CanRollback { get; set; }
    [JsonPropertyName("trust_tier")] public string TrustTier { get; set; } = "community";
    [JsonPropertyName("author")] public string Author { get; set; } = string.Empty;
    [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("install_dir")] public string InstallDir { get; set; } = string.Empty;
}

public sealed class RegistryComponentDto
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = string.Empty;
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("display_name")] public string DisplayName { get; set; } = string.Empty;
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
    [JsonPropertyName("author")] public string Author { get; set; } = string.Empty;
    [JsonPropertyName("trust_tier")] public string TrustTier { get; set; } = "community";
    [JsonPropertyName("min_core_version")] public string? MinCoreVersion { get; set; }
    [JsonPropertyName("protocol_version")] public int? ProtocolVersion { get; set; }
    [JsonPropertyName("summary")] public Dictionary<string, string>? Summary { get; set; }
    [JsonPropertyName("usage_guide")] public Dictionary<string, string>? UsageGuide { get; set; }
    [JsonPropertyName("limitations")] public Dictionary<string, string>? Limitations { get; set; }
    [JsonPropertyName("download_url")] public string DownloadUrl { get; set; } = string.Empty;
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = string.Empty;
    [JsonPropertyName("size_bytes")] public ulong SizeBytes { get; set; }
}

public sealed class RegistryIndexDto
{
    [JsonPropertyName("schema_version")] public int SchemaVersion { get; set; }
    [JsonPropertyName("updated_at")] public string UpdatedAt { get; set; } = string.Empty;
    [JsonPropertyName("components")] public List<RegistryComponentDto> Components { get; set; } = [];
}

public sealed class ValidationReportDto
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("kind")] public string? Kind { get; set; }
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("version")] public string? Version { get; set; }
    [JsonPropertyName("display_name")] public string? DisplayName { get; set; }
    [JsonPropertyName("errors")] public List<string>? Errors { get; set; }
}

public sealed record ComponentOpResult(
    bool Ok,
    string Message,
    string? Id = null,
    string? Kind = null,
    string? Version = null,
    Dictionary<string, string>? PostInstallNotice = null);

public sealed record AppUpdateCheckResult(
    bool Ok,
    bool HasUpdate,
    string CurrentVersion,
    string? LatestVersion,
    string? ReleaseUrl,
    string? Error = null);

public sealed record CompatibilityResult(
    bool Compatible,
    string? ConflictReasonKey = null,
    string? Detail = null);

/// <summary>
/// Asynchronous UI bridge to `dock-ctl component ...` and remote/local `registry.json` indices.
/// Runs all package verification, download, install, rollback, and uninstall operations off the UI thread.
/// </summary>
public static class ComponentManagerClient
{
    public const string CurrentCoreVersion = "1.0.5";
    public const int CurrentProtocolVersion = 1;
    public const string OfficialRegistryUrl = "https://raw.githubusercontent.com/thought-git/Traygent-Registry/main/registry.json";
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/thought-git/Traygent/releases/latest";
    public const string ReleasesPageUrl = "https://github.com/thought-git/Traygent/releases";

    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Traygent/{CurrentCoreVersion}");
        return client;
    }

    public static string? FindDockCtlExe()
    {
        var baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "dock-ctl.exe"),
            Path.GetFullPath(Path.Combine(baseDir, @"..\..\..\..\..\..\core\target\release\dock-ctl.exe")),
            Path.GetFullPath(Path.Combine(baseDir, @"..\..\..\..\..\..\core\target\debug\dock-ctl.exe")),
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    public static string? ResolveDefaultRegistrySource()
    {
        var envUrl = Environment.GetEnvironmentVariable("TRAYGENT_REGISTRY_URL");
        if (!string.IsNullOrWhiteSpace(envUrl)) return envUrl.Trim();
        return OfficialRegistryUrl;
    }

    private static string? ResolveLocalRegistryFallback()
    {
        var baseDir = AppContext.BaseDirectory;
        string[] localCandidates =
        [
            Path.Combine(ComponentRegistry.ResolveDataRoot(), "registry.json"),
            Path.Combine(baseDir, "components", "registry.json"),
            Path.GetFullPath(Path.Combine(baseDir, @"..\..\..\..\..\..\dist\components\registry.json")),
        ];
        return localCandidates.FirstOrDefault(File.Exists);
    }

    public static async Task<AppUpdateCheckResult> CheckAppUpdateAsync()
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
            {
                return new AppUpdateCheckResult(false, false, CurrentCoreVersion, null, ReleasesPageUrl, $"HTTP {(int)resp.StatusCode}");
            }
            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() : null;
            var htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() : ReleasesPageUrl;
            if (string.IsNullOrWhiteSpace(tag))
            {
                return new AppUpdateCheckResult(false, false, CurrentCoreVersion, null, ReleasesPageUrl, Loc.T("comp.no_version"));
            }
            var latestClean = tag.Trim().TrimStart('v', 'V');
            var hasUpdate = IsNewerVersion(latestClean, CurrentCoreVersion);
            return new AppUpdateCheckResult(true, hasUpdate, CurrentCoreVersion, latestClean, htmlUrl ?? ReleasesPageUrl);
        }
        catch (Exception ex)
        {
            return new AppUpdateCheckResult(false, false, CurrentCoreVersion, null, ReleasesPageUrl, ex.Message);
        }
    }

    public static CompatibilityResult CheckCompatibility(string? minCoreVersion, int? protocolVersion)
    {
        if (protocolVersion is > 0 && protocolVersion.Value != CurrentProtocolVersion)
        {
            return new CompatibilityResult(false, "comp.conflict_protocol", $"v{protocolVersion.Value}");
        }
        if (!string.IsNullOrWhiteSpace(minCoreVersion) && IsNewerVersion(minCoreVersion, CurrentCoreVersion))
        {
            return new CompatibilityResult(false, "comp.conflict_min_core", $"v{minCoreVersion.Trim().TrimStart('v', 'V')}");
        }
        return new CompatibilityResult(true);
    }

    public static int CountInstalledConflicts()
    {
        var conflicts = 0;
        foreach (var ag in ComponentRegistry.Agents)
        {
            if (!CheckCompatibility(ag.Manifest.MinCoreVersion, ag.Manifest.ProtocolVersion).Compatible)
            {
                conflicts++;
            }
        }
        return conflicts;
    }

    public static async Task<List<InstalledComponentDto>> ListInstalledAsync()
    {
        var (ok, stdout, _) = await RunDockCtlAsync(["component", "list", "--data-dir", ComponentRegistry.ResolveDataRoot()]);
        if (!ok || string.IsNullOrWhiteSpace(stdout)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<InstalledComponentDto>>(stdout, JsonOpts) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public static async Task<ValidationReportDto?> ValidatePackageAsync(string packagePath)
    {
        var (_, stdout, stderr) = await RunDockCtlAsync(
            ["component", "validate", packagePath, "--data-dir", ComponentRegistry.ResolveDataRoot()]);
        var payload = !string.IsNullOrWhiteSpace(stdout) ? stdout : stderr;
        if (string.IsNullOrWhiteSpace(payload)) return null;
        try
        {
            return JsonSerializer.Deserialize<ValidationReportDto>(payload, JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<ComponentOpResult> InstallPackageAsync(
        string packagePath,
        string? expectedSha256 = null,
        bool skipHostConfig = false)
    {
        var args = new List<string>
        {
            "component", "install", packagePath,
            "--data-dir", ComponentRegistry.ResolveDataRoot()
        };
        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            args.Add("--sha256");
            args.Add(expectedSha256);
        }
        if (skipHostConfig)
        {
            args.Add("--skip-host-config");
        }

        var (ok, stdout, stderr) = await RunDockCtlAsync(args);
        if (!ok)
        {
            return new ComponentOpResult(false, ExtractError(stderr, stdout));
        }

        try
        {
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            var kind = root.TryGetProperty("kind", out var kEl) ? kEl.GetString() : null;
            var ver = root.TryGetProperty("active_version", out var vEl) ? vEl.GetString() : null;
            Dictionary<string, string>? notices = null;
            if (root.TryGetProperty("post_install_notice", out var nEl) && nEl.ValueKind == JsonValueKind.Object)
            {
                notices = JsonSerializer.Deserialize<Dictionary<string, string>>(nEl.GetRawText(), JsonOpts);
            }
            return new ComponentOpResult(true, "ok", id, kind, ver, notices);
        }
        catch
        {
            return new ComponentOpResult(true, "ok");
        }
    }

    public static async Task<ComponentOpResult> RollbackComponentAsync(string kind, string id)
    {
        var (ok, stdout, stderr) = await RunDockCtlAsync(
            ["component", "rollback", "--kind", kind, "--id", id, "--data-dir", ComponentRegistry.ResolveDataRoot()]);
        if (!ok)
        {
            return new ComponentOpResult(false, ExtractError(stderr, stdout));
        }
        return new ComponentOpResult(true, "ok", id, kind);
    }

    public static async Task<ComponentOpResult> UninstallComponentAsync(string kind, string id)
    {
        var (ok, stdout, stderr) = await RunDockCtlAsync(
            ["component", "uninstall", "--kind", kind, "--id", id, "--data-dir", ComponentRegistry.ResolveDataRoot()]);
        if (!ok)
        {
            return new ComponentOpResult(false, ExtractError(stderr, stdout));
        }
        return new ComponentOpResult(true, "ok", id, kind);
    }

    public static async Task<(RegistryIndexDto? Index, string? SourceUsed, string? Error)> FetchRegistryAsync(string? source = null)
    {
        var target = string.IsNullOrWhiteSpace(source) ? ResolveDefaultRegistrySource() : source.Trim();
        if (string.IsNullOrWhiteSpace(target))
        {
            return (null, null, Loc.T("comp.no_registry"));
        }
        try
        {
            string json;
            if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                json = await Http.GetStringAsync(target);
            }
            else
            {
                if (!File.Exists(target)) return (null, target, Loc.F("comp.no_registry_file", target));
                json = await File.ReadAllTextAsync(target);
            }
            var parsed = JsonSerializer.Deserialize<RegistryIndexDto>(json, JsonOpts);
            return (parsed, target, parsed is null ? Loc.T("comp.bad_registry") : null);
        }
        catch (Exception ex)
        {
            // If remote registry failed (offline/network error), gracefully fall back to any local registry.json.
            if (string.IsNullOrWhiteSpace(source))
            {
                var local = ResolveLocalRegistryFallback();
                if (!string.IsNullOrWhiteSpace(local) && File.Exists(local))
                {
                    try
                    {
                        var localJson = await File.ReadAllTextAsync(local);
                        var parsedLocal = JsonSerializer.Deserialize<RegistryIndexDto>(localJson, JsonOpts);
                        if (parsedLocal is not null)
                        {
                            return (parsedLocal, local, null);
                        }
                    }
                    catch { }
                }
            }
            return (null, target, ex.Message);
        }
    }

    public static async Task<ComponentOpResult> InstallFromRegistryAsync(RegistryComponentDto entry, string? registrySource)
    {
        var resolved = ResolveDownloadSource(entry.DownloadUrl, registrySource);
        if (string.IsNullOrWhiteSpace(resolved))
        {
            return new ComponentOpResult(false, Loc.T("comp.bad_url"));
        }

        string? tempDownload = null;
        try
        {
            string localPackagePath;
            if (resolved.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                resolved.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                var dlDir = Path.Combine(ComponentRegistry.ResolveDataRoot(), "staging", "downloads");
                Directory.CreateDirectory(dlDir);
                tempDownload = Path.Combine(dlDir, $"{entry.Id}-{entry.Version}-{Guid.NewGuid():N}.tgcomp");
                var bytes = await Http.GetByteArrayAsync(resolved);
                await File.WriteAllBytesAsync(tempDownload, bytes);
                localPackagePath = tempDownload;
            }
            else
            {
                if (!File.Exists(resolved))
                {
                    return new ComponentOpResult(false, Loc.F("comp.no_package", resolved));
                }
                localPackagePath = resolved;
            }

            return await InstallPackageAsync(localPackagePath, entry.Sha256);
        }
        catch (Exception ex)
        {
            return new ComponentOpResult(false, ex.Message);
        }
        finally
        {
            if (tempDownload is not null)
            {
                try { File.Delete(tempDownload); } catch { }
            }
        }
    }

    public static async Task<ComponentOpResult> ExportThemePackAsync(
        string outputTgcompPath,
        string displayName,
        string author,
        string baseMode,
        Traygent.UI.State.DockStore.CustomAppearanceDto appearance)
    {
        var cleanName = string.IsNullOrWhiteSpace(displayName) ? Loc.T("appearance.custom_theme") : displayName.Trim();
        var cleanAuthor = string.IsNullOrWhiteSpace(author) ? "Community" : author.Trim();
        var idChars = cleanName
            .ToLowerInvariant()
            .Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')
            .ToArray();
        var rawId = new string(idChars).Trim('_');
        while (rawId.Contains("__")) rawId = rawId.Replace("__", "_");
        var id = string.IsNullOrWhiteSpace(rawId) ? $"custom_theme_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}" : rawId;
        if (id.Length > 40) id = id[..40].TrimEnd('_');

        var stageDir = Path.Combine(Path.GetTempPath(), $"traygent-theme-export-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(stageDir);
            string? relBg = null;
            if (!string.IsNullOrWhiteSpace(appearance.BackgroundImagePath) && File.Exists(appearance.BackgroundImagePath))
            {
                var ext = Path.GetExtension(appearance.BackgroundImagePath).ToLowerInvariant();
                if (ext is ".png" or ".jpg" or ".jpeg" or ".webp")
                {
                    var assetsDir = Path.Combine(stageDir, "assets");
                    Directory.CreateDirectory(assetsDir);
                    var dstImg = Path.Combine(assetsDir, $"bg{ext}");
                    using (var src = new FileStream(appearance.BackgroundImagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var dst = new FileStream(dstImg, FileMode.Create, FileAccess.Write, FileShare.Read))
                    {
                        src.CopyTo(dst);
                    }
                    relBg = $"assets/bg{ext}";
                }
            }

            var accent = string.IsNullOrWhiteSpace(appearance.AccentColor) ? "#38BDF8" : appearance.AccentColor.Trim();
            var manifestObj = new Dictionary<string, object?>
            {
                ["schema_version"] = 1,
                ["kind"] = "theme-pack",
                ["id"] = id,
                ["display_name"] = cleanName,
                ["version"] = "1.0.0",
                ["author"] = cleanAuthor,
                ["trust_tier"] = "community",
                ["description"] = Loc.F("appearance.export_description", cleanAuthor),
                ["min_core_version"] = CurrentCoreVersion,
                ["accent_color"] = accent,
                ["theme"] = new Dictionary<string, object?>
                {
                    ["theme_file"] = "theme.json",
                    ["base_mode"] = baseMode is "light" or "dark" ? baseMode : "system",
                    ["preview_accent"] = accent
                }
            };

            var themeObj = new Dictionary<string, object?>
            {
                ["name"] = cleanName,
                ["flyout_background"] = appearance.FlyoutBackground ?? "",
                ["accent"] = accent,
                ["text_primary"] = appearance.TextPrimaryColor ?? "",
                ["text_secondary"] = appearance.TextSecondaryColor ?? "",
                ["background_image"] = relBg ?? "",
                ["background_image_opacity"] = Math.Round(Math.Clamp(appearance.BackgroundImageOpacity, 0.0, 1.0), 2),
                ["background_image_stretch"] = appearance.BackgroundImageStretch,
                ["background_image_scale"] = Math.Round(Math.Clamp(appearance.BackgroundImageScale, 1.0, 3.0), 2),
                ["background_image_offset_x"] = Math.Round(Math.Clamp(appearance.BackgroundImageOffsetX, -1.0, 1.0), 3),
                ["background_image_offset_y"] = Math.Round(Math.Clamp(appearance.BackgroundImageOffsetY, -1.0, 1.0), 3)
            };

            var jsonOpts = new JsonSerializerOptions { WriteIndented = true };
            await File.WriteAllTextAsync(Path.Combine(stageDir, "manifest.json"), JsonSerializer.Serialize(manifestObj, jsonOpts));
            await File.WriteAllTextAsync(Path.Combine(stageDir, "theme.json"), JsonSerializer.Serialize(themeObj, jsonOpts));

            var (ok, stdout, stderr) = await RunDockCtlAsync(["component", "pack", stageDir, "--out", outputTgcompPath]);
            if (!ok)
            {
                return new ComponentOpResult(false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
            }
            return new ComponentOpResult(true, outputTgcompPath, "theme-pack", id, "1.0.0");
        }
        catch (Exception ex)
        {
            return new ComponentOpResult(false, ex.Message);
        }
        finally
        {
            try { Directory.Delete(stageDir, recursive: true); } catch { }
        }
    }

    public static bool IsNewerVersion(string remoteVersion, string localVersion)
    {
        if (!TryParseSemVer(remoteVersion, out var r) || !TryParseSemVer(localVersion, out var l))
        {
            return !string.Equals(remoteVersion.Trim(), localVersion.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        return r.CompareTo(l) > 0;
    }

    private static bool TryParseSemVer(string raw, out Version ver)
    {
        var clean = raw.Trim().TrimStart('v').Split('-')[0];
        return Version.TryParse(clean, out ver!);
    }

    private static string ResolveDownloadSource(string downloadUrl, string? registrySource)
    {
        if (string.IsNullOrWhiteSpace(downloadUrl)) return string.Empty;
        if (downloadUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            downloadUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            Path.IsPathRooted(downloadUrl))
        {
            return downloadUrl;
        }
        if (string.IsNullOrWhiteSpace(registrySource)) return downloadUrl;

        if (registrySource.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            registrySource.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var baseUri = new Uri(registrySource);
            return new Uri(baseUri, downloadUrl).ToString();
        }
        var dir = Path.GetDirectoryName(registrySource);
        return string.IsNullOrEmpty(dir) ? downloadUrl : Path.Combine(dir, downloadUrl);
    }

    private static async Task<(bool Ok, string Stdout, string Stderr)> RunDockCtlAsync(IReadOnlyList<string> args)
    {
        var exe = FindDockCtlExe();
        if (string.IsNullOrEmpty(exe))
        {
            return (false, string.Empty, Loc.T("comp.no_ctl"));
        }
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc is null) return (false, string.Empty, Loc.T("comp.fail_ctl"));

            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            return (proc.ExitCode == 0, await outTask, await errTask);
        }
        catch (Exception ex)
        {
            return (false, string.Empty, ex.Message);
        }
    }

    private static string ExtractError(string stderr, string stdout)
    {
        foreach (var raw in new[] { stderr, stdout })
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("error", out var errEl))
                {
                    var msg = errEl.GetString();
                    if (!string.IsNullOrWhiteSpace(msg)) return msg;
                }
            }
            catch { }
            return raw.Trim();
        }
        return Loc.T("comp.unknown_error");
    }
}
