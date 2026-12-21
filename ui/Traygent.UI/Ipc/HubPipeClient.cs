using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Traygent.UI.Protocol;

namespace Traygent.UI.Ipc;

/// <summary>
/// Long-lived Named Pipe client for Traygent UI pipe (u32 LE length-prefixed UTF-8 JSON).
/// Automatically reconnects on Hub restart and resolves RPC replies by message_id.
/// </summary>
public sealed class HubPipeClient : IAsyncDisposable
{
    private readonly string _pipeShortName;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<Envelope>> _pendingRpc = new();
    private NamedPipeClientStream? _stream;
    private Task? _loopTask;

    public bool IsConnected => _stream is { IsConnected: true };

    public event Action<bool>? ConnectionChanged;
    public event Action<UiSnapshotDto>? SnapshotReceived;
    public event Action<ApprovalEventDto>? ApprovalCreated;
    public event Action<ApprovalEventDto>? ApprovalUpdated;
    public event Action<ApprovalResolvedDto>? ApprovalResolved;
    public event Action<SessionUpdatedDto>? SessionUpdated;

    public HubPipeClient(string? scope = null)
    {
        var effectiveScope = string.IsNullOrWhiteSpace(scope) ? ResolveDefaultLogonScope() : SanitizeScope(scope);
        _pipeShortName = $"Traygent.v1.{effectiveScope}.ui";
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        nint tokenHandle, int tokenInformationClass, nint tokenInformation, uint tokenInformationLength, out uint returnLength);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public nint Sid;
        public uint Attributes;
    }

    /// <summary>
    /// Resolve current interactive logon session SID via Win32 GetTokenInformation(TokenGroups) + SE_GROUP_LOGON_ID,
    /// matching Rust dock-ipc::default_logon_scope() byte-for-byte.
    /// </summary>
    public static string ResolveDefaultLogonScope()
    {
        try
        {
            if (TryQueryLogonSid() is { } logonSid)
            {
                return SanitizeScope(logonSid);
            }
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is not null)
            {
                return SanitizeScope(identity.User.Value);
            }
        }
        catch
        {
            // Fallback below.
        }
        return "session";
    }

    private static string? TryQueryLogonSid()
    {
        const uint TOKEN_QUERY = 0x0008;
        const int TokenGroups = 2;
        const uint SE_GROUP_LOGON_ID = 0xC0000000;

        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out var token) || token == 0)
            return null;

        nint buf = 0;
        try
        {
            _ = GetTokenInformation(token, TokenGroups, 0, 0, out var needed);
            if (needed == 0) return null;

            buf = Marshal.AllocHGlobal((int)needed);
            if (!GetTokenInformation(token, TokenGroups, buf, needed, out _))
                return null;

            var count = Marshal.ReadInt32(buf, 0);
            // TOKEN_GROUPS starts with DWORD GroupCount followed by pointer-aligned SID_AND_ATTRIBUTES[].
            var arrayOffset = IntPtr.Size;
            var entrySize = Marshal.SizeOf<SID_AND_ATTRIBUTES>();
            for (var i = 0; i < count; i++)
            {
                var entry = Marshal.PtrToStructure<SID_AND_ATTRIBUTES>(buf + arrayOffset + i * entrySize);
                if ((entry.Attributes & SE_GROUP_LOGON_ID) == SE_GROUP_LOGON_ID && entry.Sid != 0)
                {
                    return new SecurityIdentifier(entry.Sid).Value;
                }
            }
            return null;
        }
        finally
        {
            if (buf != 0) Marshal.FreeHGlobal(buf);
            CloseHandle(token);
        }
    }

    private static string SanitizeScope(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(ch);
            }
            else if (ch is '-' or '_')
            {
                sb.Append('_');
            }
            else
            {
                sb.Append('_');
            }
            if (sb.Length >= 64) break;
        }
        return sb.Length == 0 ? "default" : sb.ToString();
    }

    public void Start()
    {
        if (_loopTask is not null) return;
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeClientStream? pipe = null;
            try
            {
                pipe = new NamedPipeClientStream(
                    ".",
                    _pipeShortName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous);

                await pipe.ConnectAsync(1500, ct).ConfigureAwait(false);
                _stream = pipe;

                await SendEnvelopeInternalAsync(pipe, "ui.hello", new
                {
                    client_name = "Traygent.UI",
                    client_version = "1.0.0"
                }, Guid.NewGuid().ToString(), ct).ConfigureAwait(false);

                ConnectionChanged?.Invoke(true);

                while (!ct.IsCancellationRequested && pipe.IsConnected)
                {
                    var env = await ReadFrameAsync(pipe, ct).ConfigureAwait(false);
                    if (env is null) break;
                    DispatchEnvelope(env);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                try
                {
                    var dir = Traygent.UI.Components.ComponentRegistry.ResolveDataRoot();
                    Directory.CreateDirectory(dir);
                    File.AppendAllText(Path.Combine(dir, "ui-error.log"), $"[{DateTime.Now:O}] Pipe({_pipeShortName}): {ex.GetType().Name}: {ex.Message}\n");
                }
                catch { }
            }
            finally
            {
                _stream = null;
                FailAllPendingRpc();
                ConnectionChanged?.Invoke(false);
                if (pipe is not null)
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                }
            }

            try
            {
                await Task.Delay(800, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void DispatchEnvelope(Envelope env)
    {
        if (_pendingRpc.TryRemove(env.MessageId, out var tcs))
        {
            tcs.TrySetResult(env);
            // If this is a direct RPC reply (challenge/error/history/pong), do not double-dispatch.
            if (env.Type is "approval.review_challenge" or "error" or "history.list" or "pong")
            {
                return;
            }
        }

        try
        {
            switch (env.Type)
            {
                case "ui.snapshot":
                    if (env.Payload.Deserialize<UiSnapshotDto>(ProtocolConstants.JsonOptions) is { } snap)
                        SnapshotReceived?.Invoke(snap);
                    break;
                case "approval.created":
                    if (env.Payload.Deserialize<ApprovalEventDto>(ProtocolConstants.JsonOptions) is { } created)
                        ApprovalCreated?.Invoke(created);
                    break;
                case "approval.updated":
                    if (env.Payload.Deserialize<ApprovalEventDto>(ProtocolConstants.JsonOptions) is { } updated)
                        ApprovalUpdated?.Invoke(updated);
                    break;
                case "approval.resolved":
                    if (env.Payload.Deserialize<ApprovalResolvedDto>(ProtocolConstants.JsonOptions) is { } resolved)
                        ApprovalResolved?.Invoke(resolved);
                    break;
                case "session.updated":
                    if (env.Payload.Deserialize<SessionUpdatedDto>(ProtocolConstants.JsonOptions) is { } sess)
                        SessionUpdated?.Invoke(sess);
                    break;
            }
        }
        catch (Exception ex)
        {
            try
            {
                var dir = Traygent.UI.Components.ComponentRegistry.ResolveDataRoot();
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "ui-error.log"), $"[{DateTime.Now:O}] Dispatch({env.Type}): {ex.GetType().Name}: {ex.Message}\n");
            }
            catch { }
        }
    }

    public async Task<(ReviewChallengeDto? Challenge, ErrorDto? Error)> BeginReviewAsync(
        string hubEpoch, string requestId, ulong revision, CancellationToken ct = default)
    {
        var resp = await SendRpcAsync("approval.review_begin", new
        {
            hub_epoch = hubEpoch,
            request_id = requestId,
            revision
        }, ct).ConfigureAwait(false);

        if (resp is null)
            return (null, new ErrorDto { Code = "HUB_UNAVAILABLE" });
        if (resp.Type == "approval.review_challenge")
            return (resp.Payload.Deserialize<ReviewChallengeDto>(ProtocolConstants.JsonOptions), null);
        return (null, resp.Payload.Deserialize<ErrorDto>(ProtocolConstants.JsonOptions) ?? new ErrorDto { Code = "INVALID_PAYLOAD" });
    }

    public async Task<(ApprovalResolvedDto? Resolved, ErrorDto? Error)> DecideAsync(
        string hubEpoch,
        string requestId,
        ulong revision,
        ulong policyRevision,
        string action,
        string? reviewNonce = null,
        List<string>? acknowledgedRisks = null,
        string? customReason = null,
        CancellationToken ct = default)
    {
        var resp = await SendRpcAsync("approval.decide", new
        {
            hub_epoch = hubEpoch,
            request_id = requestId,
            revision,
            decision_id = Guid.NewGuid().ToString(),
            action,
            policy_revision = policyRevision,
            review_nonce = reviewNonce,
            acknowledged_risks = acknowledgedRisks ?? [],
            custom_reason = customReason
        }, ct).ConfigureAwait(false);

        if (resp is null)
            return (null, new ErrorDto { Code = "HUB_UNAVAILABLE" });
        if (resp.Type == "approval.resolved")
            return (resp.Payload.Deserialize<ApprovalResolvedDto>(ProtocolConstants.JsonOptions), null);
        return (null, resp.Payload.Deserialize<ErrorDto>(ProtocolConstants.JsonOptions) ?? new ErrorDto { Code = "INVALID_PAYLOAD" });
    }

    public async Task MarkReadAsync(string hubEpoch, string? agent = null, string? sessionId = null, CancellationToken ct = default)
    {
        _ = await SendRpcAsync("ui.mark_read", new
        {
            hub_epoch = hubEpoch,
            agent,
            session_id = sessionId
        }, ct).ConfigureAwait(false);
    }

    public async Task<List<HistoryRecordDto>> QueryHistoryAsync(int limit = 50, string? agent = null, CancellationToken ct = default)
    {
        var resp = await SendRpcAsync("history.query", new
        {
            limit,
            agent
        }, ct).ConfigureAwait(false);

        if (resp?.Type == "history.list")
        {
            var list = resp.Payload.Deserialize<HistoryListDto>(ProtocolConstants.JsonOptions);
            return list?.Records ?? [];
        }
        return [];
    }

    public async Task<bool> ClearHistoryAsync(string hubEpoch, CancellationToken ct = default)
    {
        var resp = await SendRpcAsync("history.clear", new
        {
            hub_epoch = hubEpoch
        }, ct).ConfigureAwait(false);
        return resp?.Type == "pong";
    }

    private async Task<Envelope?> SendRpcAsync(string type, object payload, CancellationToken ct)
    {
        var pipe = _stream;
        if (pipe is null || !pipe.IsConnected) return null;

        var msgId = Guid.NewGuid().ToString();
        var tcs = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRpc[msgId] = tcs;

        try
        {
            await SendEnvelopeInternalAsync(pipe, type, payload, msgId, ct).ConfigureAwait(false);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            _pendingRpc.TryRemove(msgId, out _);
            return null;
        }
    }

    private async Task SendEnvelopeInternalAsync(
        NamedPipeClientStream pipe, string type, object payload, string msgId, CancellationToken ct)
    {
        var payloadElement = JsonSerializer.SerializeToElement(payload, ProtocolConstants.JsonOptions);
        var env = new Envelope
        {
            Version = ProtocolConstants.Version,
            Type = type,
            MessageId = msgId,
            Payload = payloadElement
        };
        var body = JsonSerializer.SerializeToUtf8Bytes(env, ProtocolConstants.JsonOptions);
        if (body.Length == 0 || body.Length > ProtocolConstants.MaxUiFrameBytes)
            throw new InvalidOperationException("Frame exceeds protocol size limit.");

        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), (uint)body.Length);
        body.CopyTo(frame.AsSpan(4));

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await pipe.WriteAsync(frame, ct).ConfigureAwait(false);
            await pipe.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task<Envelope?> ReadFrameAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(pipe, header, ct).ConfigureAwait(false))
            return null;

        var len = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (len == 0 || len > ProtocolConstants.MaxUiFrameBytes)
            return null;

        var buf = new byte[len];
        if (!await ReadExactAsync(pipe, buf, ct).ConfigureAwait(false))
            return null;

        var env = JsonSerializer.Deserialize<Envelope>(buf, ProtocolConstants.JsonOptions);
        return env?.Version == ProtocolConstants.Version ? env : null;
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n == 0) return false;
            offset += n;
        }
        return true;
    }

    private void FailAllPendingRpc()
    {
        foreach (var kv in _pendingRpc)
        {
            if (_pendingRpc.TryRemove(kv.Key, out var tcs))
                tcs.TrySetCanceled();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        FailAllPendingRpc();
        if (_loopTask is not null)
        {
            try { await _loopTask.ConfigureAwait(false); } catch { }
        }
        _writeLock.Dispose();
        _cts.Dispose();
    }
}
