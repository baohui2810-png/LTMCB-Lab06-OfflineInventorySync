using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using OfflineInventory.Server.Database;
using OfflineInventory.Shared.Protocol;

namespace OfflineInventory.Server.Network;

public sealed class ClientSession : IDisposable
{
    public string SessionId { get; } = Guid.NewGuid().ToString("N")[..8];
    public string BranchId { get; set; } = "UNKNOWN";
    public string RemoteEndPoint { get; }
    public TcpClient TcpClient { get; }
    public NetworkStream Stream { get; }
    public SemaphoreSlim WriteLock { get; } = new(1, 1);
    public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;

    private int _disposed;

    public ClientSession(TcpClient tcpClient)
    {
        TcpClient = tcpClient;
        TcpClient.NoDelay = true;
        Stream = tcpClient.GetStream();
        RemoteEndPoint = tcpClient.Client.RemoteEndPoint?.ToString() ?? "unknown";
    }

    public async Task SendAsync(PacketEnvelope envelope, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) == 1) return;
        await TcpPacketFraming.SendAsync(Stream, envelope, WriteLock, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        try { Stream.Dispose(); } catch { }
        try { TcpClient.Close(); } catch { }
        try { TcpClient.Dispose(); } catch { }
        WriteLock.Dispose();
    }
}

public sealed class TcpInventoryServer
{
    private readonly int _port;
    private readonly ServerDatabase _db;
    private readonly Action<string> _log;
    private readonly ConcurrentDictionary<string, ClientSession> _sessions = new();
    private readonly TimeSpan _idleTimeout = TimeSpan.FromSeconds(10);

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Task? _watchdogTask;

    public int ListeningPort { get; private set; }

    public TcpInventoryServer(int port, ServerDatabase db, Action<string> log)
    {
        _port = port;
        _db = db;
        _log = log;
    }

    public IReadOnlyCollection<ClientSession> GetActiveSessions() => _sessions.Values.ToArray();

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Any, _port);
        _listener.Start();
        ListeningPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _watchdogTask = Task.Run(() => WatchdogLoopAsync(_cts.Token));
    }

    public async Task StopAsync()
    {
        if (_cts == null) return;
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }

        foreach (var kv in _sessions)
        {
            kv.Value.Dispose();
        }
        _sessions.Clear();

        if (_acceptTask != null)
        {
            try { await _acceptTask.ConfigureAwait(false); } catch { }
        }
        if (_watchdogTask != null)
        {
            try { await _watchdogTask.ConfigureAwait(false); } catch { }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                var session = new ClientSession(client);
                _sessions[session.SessionId] = session;
                _log($"[+] Ket noi moi {session.SessionId} tu {session.RemoteEndPoint}");
                _ = Task.Run(() => HandleClientAsync(session, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log($"[!] Loi accept TCP: {ex.Message}");
            }
        }
    }

    private async Task WatchdogLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(2000, ct).ConfigureAwait(false);
                DateTime cutoff = DateTime.UtcNow - _idleTimeout;
                foreach (var session in _sessions.Values)
                {
                    if (session.LastActivityUtc < cutoff)
                    {
                        _log($"[-] Timeout heartbeat: dong ket noi {session.BranchId} ({session.SessionId})");
                        RemoveSession(session);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task HandleClientAsync(ClientSession session, CancellationToken serverCt)
    {
        try
        {
            while (!serverCt.IsCancellationRequested)
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                readCts.CancelAfter(_idleTimeout + TimeSpan.FromSeconds(2));

                PacketEnvelope? packet = await TcpPacketFraming.ReceiveAsync(session.Stream, readCts.Token)
                    .ConfigureAwait(false);

                if (packet == null)
                {
                    break;
                }

                session.LastActivityUtc = DateTime.UtcNow;
                await HandlePacketAsync(session, packet, serverCt).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Idle timeout or server shutdown
        }
        catch (IOException)
        {
            // Remote disconnected abruptly (e.g., network cable unplugged / Task Manager kill)
        }
        catch (Exception ex)
        {
            _log($"[!] Loi xu ly client {session.BranchId} ({session.SessionId}): {ex.Message}");
        }
        finally
        {
            _log($"[-] Ngat ket noi {session.BranchId} ({session.SessionId} - {session.RemoteEndPoint})");
            RemoveSession(session);
        }
    }

    private async Task HandlePacketAsync(ClientSession session, PacketEnvelope packet, CancellationToken ct)
    {
        switch (packet.Type)
        {
            case MessageType.Ping:
            {
                var ping = ProtocolJson.DeserializePayload<PingPayload>(packet);
                var pong = ProtocolJson.Create(
                    MessageType.Pong,
                    new PongPayload
                    {
                        TimestampMs = ping.TimestampMs,
                        CurrentServerSeq = _db.GetLatestServerSeq()
                    },
                    packet.CorrelationId);
                await session.SendAsync(pong, ct).ConfigureAwait(false);
                break;
            }

            case MessageType.Hello:
            {
                var hello = ProtocolJson.DeserializePayload<HelloPayload>(packet);
                session.BranchId = string.IsNullOrWhiteSpace(hello.BranchId) ? $"BRANCH-{session.SessionId}" : hello.BranchId.Trim();
                bool needFullSnapshot = !hello.HasLocalSnapshot || hello.LastServerSeq <= 0;

                _log($"[HELLO] Chi nhanh '{session.BranchId}' dang nhap (LastSeq={hello.LastServerSeq}, NeedSnapshot={needFullSnapshot})");

                var ack = ProtocolJson.Create(
                    MessageType.HelloAck,
                    new HelloAckPayload
                    {
                        BranchId = session.BranchId,
                        CurrentServerSeq = _db.GetLatestServerSeq(),
                        FullSnapshotRequired = needFullSnapshot,
                        ServerTimeUtc = DateTime.UtcNow.ToString("O")
                    },
                    packet.CorrelationId);
                await session.SendAsync(ack, ct).ConfigureAwait(false);

                if (needFullSnapshot)
                {
                    // Read consistent snapshot from SQLite WAL without blocking other clients (D6)
                    var snapshot = _db.GetFullSnapshot();
                    var snapPacket = ProtocolJson.Create(MessageType.FullSnapshot, snapshot);
                    await session.SendAsync(snapPacket, ct).ConfigureAwait(false);
                    _log($"[SNAPSHOT] Da gui {snapshot.Products.Count} mat hang, {snapshot.Transactions.Count} phieu cho '{session.BranchId}' (Seq={snapshot.SnapshotSeq})");
                }
                break;
            }

            case MessageType.SyncPull:
            {
                var pull = ProtocolJson.DeserializePayload<SyncPullPayload>(packet);
                var events = _db.GetEventsSince(pull.SinceServerSeq);
                var reply = ProtocolJson.Create(MessageType.SyncEvents, events, packet.CorrelationId);
                await session.SendAsync(reply, ct).ConfigureAwait(false);
                break;
            }

            case MessageType.SubmitOp:
            {
                var op = ProtocolJson.DeserializePayload<SubmitOpPayload>(packet);
                var outcome = _db.SubmitOperation(op);

                if (outcome.Conflict != null)
                {
                    _log($"[CONFLICT] {op.BranchId} doi ten {op.Sku}: '{outcome.Conflict.Conflict.LocalName}' vs Server '{outcome.Conflict.Conflict.ServerName}' (Base v{op.BaseNameVersion} != Server v{outcome.Conflict.Conflict.ServerVersion})");
                    var conflictPacket = ProtocolJson.Create(MessageType.OpConflict, outcome.Conflict, packet.CorrelationId);
                    await session.SendAsync(conflictPacket, ct).ConfigureAwait(false);
                }
                else if (outcome.Ack != null)
                {
                    string dupTag = outcome.Ack.Duplicate ? " [DUPLICATE-IDEMPOTENT]" : "";
                    _log($"[OP] {op.BranchId} | {op.OpType} | {op.Sku} | Delta={op.QuantityDelta} | NewName='{op.NewName}' | Seq={outcome.Ack.ServerSeq}{dupTag}");
                    var ackPacket = ProtocolJson.Create(MessageType.OpAck, outcome.Ack, packet.CorrelationId);
                    await session.SendAsync(ackPacket, ct).ConfigureAwait(false);
                }

                if (outcome.BroadcastEvent != null)
                {
                    await BroadcastAsync(outcome.BroadcastEvent, excludeSessionId: session.SessionId).ConfigureAwait(false);
                }
                break;
            }

            case MessageType.ResolveConflict:
            {
                var req = ProtocolJson.DeserializePayload<ResolveConflictPayload>(packet);
                var outcome = _db.ResolveConflict(req);

                _log($"[RESOLVE] {req.BranchId} | Conflict={req.ConflictId} | Resolution={req.Resolution} | Success={outcome.Ack.Success} | Msg={outcome.Ack.Message}");
                var ackPacket = ProtocolJson.Create(MessageType.ResolveConflictAck, outcome.Ack, packet.CorrelationId);
                await session.SendAsync(ackPacket, ct).ConfigureAwait(false);

                if (outcome.BroadcastEvent != null)
                {
                    await BroadcastAsync(outcome.BroadcastEvent, excludeSessionId: session.SessionId).ConfigureAwait(false);
                }
                break;
            }

            default:
            {
                var err = ProtocolJson.Create(
                    MessageType.Error,
                    new ErrorPayload { Code = "UNSUPPORTED", Message = $"Khong ho tro goi tin {packet.Type}." },
                    packet.CorrelationId);
                await session.SendAsync(err, ct).ConfigureAwait(false);
                break;
            }
        }
    }

    private async Task BroadcastAsync(SyncEventItem syncEvent, string? excludeSessionId)
    {
        var packet = ProtocolJson.Create(MessageType.BroadcastEvent, new BroadcastEventPayload { Event = syncEvent });
        var targets = _sessions.Values
            .Where(s => s.SessionId != excludeSessionId)
            .ToArray();

        if (targets.Length == 0) return;

        var sendTasks = targets.Select(async target =>
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await target.SendAsync(packet, timeoutCts.Token).ConfigureAwait(false);
            }
            catch
            {
                RemoveSession(target);
            }
        });

        await Task.WhenAll(sendTasks).ConfigureAwait(false);
    }

    private void RemoveSession(ClientSession session)
    {
        _sessions.TryRemove(session.SessionId, out _);
        session.Dispose();
    }
}
