using System.Diagnostics;
using System.Text.Json;
using Traygent.UI.Components;
using Traygent.UI.Interop;
using Traygent.UI.Protocol;

namespace Traygent.UI.Ipc;

public static class TaskControl
{
    // An accepted signal is not a completed turn. Only host events update the session state.
    public static async Task<bool> RequestAsync(SessionViewDto s)
    {
        if (s.State is not ("running" or "waiting") || s.PendingCount != 0 ||
            string.IsNullOrWhiteSpace(s.SessionId) || s.SessionId is "unknown-session" or "dsh-default" ||
            !Guid.TryParseExact(s.TurnId, "D", out var token)) return false;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        try
        {
            return s.Agent switch
            {
                "codex" when Guid.TryParseExact(s.SessionId, "D", out _) =>
                    await InterruptCodexAsync(s.SessionId, token.ToString("D"), deadline.Token),
                "antigravity" or "deepseek_harness" =>
                    await SignalPluginAsync(s.Agent, s.SessionId, token.ToString("D"), deadline.Token),
                _ => false
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            OperationCanceledException or JsonException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static async Task<bool> SignalPluginAsync(string agent, string sid, string token, CancellationToken ct)
    {
        var dir = Path.Combine(ComponentRegistry.ResolveDataRoot(), "task-control", agent);
        if (!Directory.Exists(dir)) return false;
        if (agent == "antigravity" && (!Guid.TryParseExact(sid, "D", out var conversation) ||
            await File.ReadAllTextAsync(Path.Combine(dir, $"{conversation:D}.active"), ct) != token)) return false;
        var request = Path.Combine(dir, token + ".request");
        var ack = Path.Combine(dir, token + ".ack");
        var tmp = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".tmp");
        bool published = false;
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (File.Exists(request) && File.GetLastWriteTimeUtc(request) < DateTime.UtcNow.AddSeconds(-15))
                File.Delete(request);
            if (File.Exists(request)) return false;
            File.Delete(ack);
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(new {session = sid, turn = token, expires = now + 6000}), ct);
            File.Move(tmp, request);
            published = true;
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(100, ct);
                if (!File.Exists(ack)) continue;
                var answer = await File.ReadAllTextAsync(ack, ct);
                if (answer.Length != 0) return answer == "requested";
            }
            return false;
        }
        finally
        {
            File.Delete(tmp);
            if (published) { File.Delete(request); File.Delete(ack); }
        }
    }

    // Proxy only to a running local app server. Never resume a conversation or create a new server.
    private static async Task<bool> InterruptCodexAsync(string threadId, string turnId, CancellationToken ct)
    {
        var root = Win32Shell.GetInstalledPackagePath("OpenAI.Codex_2p2nqsd0c76g0");
        if (root is null) return false;
        var exe = Path.Combine(root, "app", "resources", "codex.exe");
        if (!File.Exists(exe)) return false;
        using var proxy = Process.Start(new ProcessStartInfo(exe, "app-server proxy")
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        });
        if (proxy == null) return false;
        try
        {
            proxy.BeginErrorReadLine();
            return await SendInterruptAsync(proxy.StandardInput, proxy.StandardOutput, threadId, turnId, ct);
        }
        finally
        {
            proxy.StandardInput.Close();
            // This short-lived stdio proxy is ours; the host itself must stay running.
            if (!proxy.HasExited) proxy.Kill();
        }
    }

    public static async Task<bool> SendInterruptAsync(TextWriter input, TextReader output, string threadId, string turnId, CancellationToken ct)
    {
        async Task Send(object value)
        {
            await input.WriteLineAsync(JsonSerializer.Serialize(value).AsMemory(), ct);
            await input.FlushAsync(ct);
        }
        async Task<bool> Accepted(int id)
        {
            while (await output.ReadLineAsync(ct) is { } line)
            {
                using var json = JsonDocument.Parse(line);
                var r = json.RootElement;
                if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("id", out var key) ||
                    key.ValueKind != JsonValueKind.Number || !key.TryGetInt32(out var n) || n != id) continue;
                return !r.TryGetProperty("error", out _) && r.TryGetProperty("result", out var result)
                    && result.ValueKind == JsonValueKind.Object;
            }
            return false;
        }
        await Send(new { id=1, method="initialize", @params=new {
            clientInfo=new {name="traygent",title="Traygent",version=ComponentManagerClient.CurrentCoreVersion} } });
        if (!await Accepted(1)) return false;
        await Send(new { method="initialized", @params=new {} });
        await Send(new { id=2, method="turn/interrupt", @params=new {threadId,turnId} });
        return await Accepted(2);
    }
}
