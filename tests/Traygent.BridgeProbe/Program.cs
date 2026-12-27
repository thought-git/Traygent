using Traygent.UI.Interop;

var root = Directory.CreateTempSubdirectory("Traygent-probe-").FullName;
var home = Directory.CreateDirectory(Path.Combine(root, ".codex")).FullName;
var dsh = Directory.CreateDirectory(Path.Combine(root, ".dsh", "profiles", "desktop")).FullName;
var hooks = Path.Combine(home, "hooks.json");
var config = Path.Combine(home, "config.toml");
var package = Path.Combine(dsh, "package.json");
void Check(string id, string expected)
{
    var result = BridgeProbe.Check(id, root, null);
    if (result != expected) throw new Exception($"{id}: expected {expected}, got {result}");
    Console.WriteLine($"{id} {result} OK");
}
const string ds = "deepseek_harness";
const string cx = "codex";
string Approval(string name) => $"[hooks.state.'{hooks}:{name}:0:0']\ntrusted_hash = \"sha256:{new string('a',64)}\"\n";
try
{
    Check(cx, "missing");
    File.WriteAllText(hooks, """{"hooks":{"PreToolUse":[{"hooks":[{"command":"adapter-codex.exe --agent codex"}]}],"Stop":[{"hooks":[{"command":"adapter-codex.exe"}]}]}}""");
    Check(cx, "review");
    File.WriteAllText(config, Approval("stop"));
    Check(cx, "review");
    File.AppendAllText(config, Approval("pre_tool_use"));
    Check(cx, "configured");
    File.AppendAllText(config, "[features]\nhooks=false\n");
    Check(cx, "disabled");
    File.WriteAllText(hooks, "{");
    Check(cx, "unknown");
    Check(ds, "missing");
    File.WriteAllText(package, """{"dependencies":{"dsh-traygent":"link:test"},"dsh":{"profile":{"bundles":[]}}}""");
    Check(ds, "disabled");
    File.WriteAllText(package, """{"dependencies":{"dsh-traygent":"link:test"},"dsh":{"profile":{"bundles":["dsh-traygent"]}}}""");
    Check(ds, "unavailable");
    var plugin = Directory.CreateDirectory(Path.Combine(dsh,"node_modules","dsh-traygent")).FullName;
    File.WriteAllText(Path.Combine(plugin,"package.json"),"{}");
    Check(ds, "configured");
    File.WriteAllText(Path.Combine(dsh,"cordis.yml"),"# dsh profile root\n[]\n");
    Check(ds, "configured");
    File.WriteAllText(Path.Combine(dsh,"cordis.patch.yml"),"- name: other-plugin\n  config:\n    disabled: true\n- name: dsh-traygent\n  config:\n    enabled: true\n");
    Check(ds, "configured");
    File.WriteAllText(Path.Combine(dsh,"cordis.patch.yml"),"- name: dsh-traygent\n  config:\n    enabled: false\n");
    Check(ds, "disabled");
    // Reversed field order: config before name in same YAML entry -> must be disabled in both Check & InspectAgent
    File.WriteAllText(Path.Combine(dsh,"cordis.patch.yml"),"- config:\n    enabled: false\n  name: dsh-traygent\n");
    Check(ds, "disabled");
    var dshDiagRev = BridgeProbe.InspectAgent(ds, "DeepSeek Harness", "1.0.2", root, null, true, true, true, DateTimeOffset.UtcNow, "session_running");
    if (dshDiagRev.OverallState != "disabled") throw new Exception($"InspectAgent reversed order expected disabled (even with recent event), got {dshDiagRev.OverallState}");
    Console.WriteLine("deepseek_harness reversed-order & recent-event priority OK");

    // Nested list inside dsh-traygent config before name -> still disabled
    File.WriteAllText(Path.Combine(dsh,"cordis.patch.yml"),"- config:\n    tags:\n      - alpha\n      - beta\n    enabled: false\n  name: dsh-traygent\n");
    Check(ds, "disabled");

    // Nested list inside OTHER plugin containing a `name: dsh-traygent` string must NOT falsely disable dsh-traygent
    File.WriteAllText(Path.Combine(dsh,"cordis.patch.yml"),"- name: other-plugin\n  config:\n    items:\n      - name: dsh-traygent\n    disabled: true\n- name: dsh-traygent\n  config:\n    enabled: true\n");
    Check(ds, "configured");

    // Malformed / unsupported flow YAML referencing dsh-traygent -> conservative unknown in both Check & InspectAgent
    File.WriteAllText(Path.Combine(dsh,"cordis.patch.yml"),"- { name: dsh-traygent, config: { enabled: false } }\n");
    Check(ds, "unknown");
    var dshDiagUnk = BridgeProbe.InspectAgent(ds, "DeepSeek Harness", "1.0.2", root, null, true, true, true, null, null);
    if (dshDiagUnk.OverallState != "unknown") throw new Exception($"InspectAgent flow YAML expected unknown, got {dshDiagUnk.OverallState}");
    Console.WriteLine("deepseek_harness nested-list & malformed-yaml OK");

    File.Delete(Path.Combine(dsh,"cordis.patch.yml"));
    File.WriteAllText(package, "{");
    Check(ds, "unknown");
    var customHome = Directory.CreateDirectory(Path.Combine(root, "custom-codex")).FullName;
    var customHooks = Path.Combine(customHome, "hooks.json");
    File.WriteAllText(customHooks, """{"hooks":{"Stop":[{"hooks":[{"command":"adapter-codex.exe"}]}]}}""");
    if (BridgeProbe.Check(cx, root, customHome) != "review") throw new Exception("custom CODEX_HOME should return review");
    Console.WriteLine("codex custom CODEX_HOME review OK");
    var beforeHooks = File.ReadAllText(customHooks);
    // Verify recent live activity NEVER overrides Codex `review` state!
    var diagReport = BridgeProbe.InspectAgent(cx, "Codex", "1.0.2", root, customHome, true, true, true, DateTimeOffset.UtcNow, "session_running");
    if (diagReport.OverallState != "review") throw new Exception($"InspectAgent expected review, got {diagReport.OverallState}");
    if (File.ReadAllText(customHooks) != beforeHooks) throw new Exception("InspectAgent must be strictly read-only");
    var summary = BridgeProbe.BuildRedactedSummary("1.0.2", [diagReport]);
    var localized = BridgeProbe.BuildRedactedSummary("1.0.3", [diagReport],
        key => "translated-" + key, (key, arg) => "translated-" + key + " " + arg, _ => "translated-badge");
    if (!localized.Contains("translated-diag.header") || !localized.Contains("translated-badge") ||
        localized.Contains(root, StringComparison.OrdinalIgnoreCase) || localized.Contains(":\\") ||
        localized.Contains("sha256:", StringComparison.OrdinalIgnoreCase)) throw new Exception("Localized report failed");
    if (summary.Contains(root, StringComparison.OrdinalIgnoreCase)
        || summary.Contains(customHome, StringComparison.OrdinalIgnoreCase)
        || summary.Contains("sha256:", StringComparison.OrdinalIgnoreCase)
        || summary.Contains(":\\", StringComparison.Ordinal))
    {
        throw new Exception($"Redacted summary leaked sensitive data:\n{summary}");
    }
    Console.WriteLine("diagnostics inspect & redacted summary OK");
    if (args.Contains("--local"))
        foreach (var id in new[]{cx,ds})
            Console.WriteLine($"{id} local={BridgeProbe.Check(id,Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),Environment.GetEnvironmentVariable("CODEX_HOME"))}");
}
finally { Directory.Delete(root, true); }

