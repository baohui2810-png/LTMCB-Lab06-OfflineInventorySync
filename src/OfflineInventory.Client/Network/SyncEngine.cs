using System.Collections.Concurrent;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using OfflineInventory.Client.Database;
using OfflineInventory.Shared.Models;
using OfflineInventory.Shared.Protocol;

namespace OfflineInventory.Client.Network;

public enum ConnectionState
{
    Offline,
    Connecting,
    Syncing,
    Online
}

/// <summary>
/// Background TCP synchronization engine for offline-first clients (krt0905).
/// - Detects network loss in &lt;= 3s via 1s Ping / 2s Pong heartbeat + OS NetworkChange events (D2).
/// - Uses a single ReceiveLoop + CorrelationId map so realtime BroadcastEvent never collides with RPC replies (D1).
/// - Executes Hello -&gt; FullSnapshot (D6) -&gt; SyncPull (D3/D4) -&gt; FlushOutbox (D5/D7) on reconnect.
/// </summary>
public sealed class SyncEngine : IAsyncDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly ClientDatabase _db;

    private readonly SemaphoreSlim _syncTrigger = new(0, int.MaxValue);
    private readonly SemaphoreSlim _flushLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<PacketEnvelope>> _pendingRequests = new();

    private CancellationTokenSource? _engineCts;
    private Task? _managerTask;

    private TcpClient? _tcpClient;
    private NetworkStream? _stream;
    private SemaphoreSlim? _writeLock;
    private CancellationTokenSource? _sessionCts;
    private TaskCompletionSource<bool>? _snapshotWaiter;
    private long _lastReceivedTicks;
    private int _disposed;

    public ConnectionState State { get; private set; } = ConnectionState.Offline;
    public string StatusDetail { get; private set; } = "Khoi tao...";
    public int BatchDelayMs { get; set; } = 80; // Small pacing when flushing >= 5 ops (makes D5 mid-sync disconnect visible)

    public event Action<ConnectionState, string>? ConnectionStateChanged;
    public event Action? DataChanged;
    public event Action<ConflictRecord>? ConflictDetected;
    public event Action<string>? LogMessage;

    public SyncEngine(string host, int port, ClientDatabase db)
    {
        _host = host.Trim();
        _port = port;
        _db = db;
    }

    public void Start()
    {
        if (_engineCts != null) return;
        _engineCts = new CancellationTokenSource();

        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;

        _managerTask = Task.Run(() => ConnectionManagerLoopAsync(_engineCts.Token));
    }

    public void TriggerSync()
    {
        if (_syncTrigger.CurrentCount == 0)
        {
            _syncTrigger.Release();
        }
    }

    public void ForceOfflineForTesting()
    {
        AbortCurrentSession("Ngat ket noi chu dong (test).");
    }

    public async Task<ResolveConflictAckPayload> ResolveConflictAsync(
        ConflictRecord conflict,
        string resolution,
        string chosenName,
        CancellationToken ct = default)
    {
        if (State is not (ConnectionState.Online or ConnectionState.Syncing))
        {
            return new ResolveConflictAckPayload
            {
                ConflictId = conflict.ConflictId,
                OpId = conflict.OpId,
                Success = false,
                Message = "Dang ngoai tuyen. Vui long doi ket noi lai de gui lua chon giai quyet xung dot."
            };
        }

        var payload = new ResolveConflictPayload
        {
            ConflictId = conflict.ConflictId,
            OpId = conflict.OpId,
            BranchId = _db.BranchId,
            Resolution = resolution,
            ChosenName = chosenName,
            ExpectedServerVersion = conflict.ServerVersion
        };

        var packet = ProtocolJson.Create(MessageType.ResolveConflict, payload);
        var reply = await SendRequestAsync(packet, TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
        var ack = ProtocolJson.DeserializePayload<ResolveConflictAckPayload>(reply);
        _db.ApplyConflictResolution(ack);
        DataChanged?.Invoke();
        Log($"[XUNG DOT] {ack.Message}");
        return ack;
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (!e.IsAvailable)
        {
            Log("[MANG] Phat hien card mang bi ngat (NetworkAvailabilityChanged).");
            AbortCurrentSession("Mat ket noi mang (card mang da tat).");
        }
        else
        {
            Log("[MANG] Phat hien mang da co tro lai.");
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (State is ConnectionState.Online or ConnectionState.Syncing)
        {
            // Trigger quick probe via short heartbeat check
            _ = Task.Run(async () =>
            {
                try
                {
                    var ping = ProtocolJson.Create(MessageType.Ping, new PingPayload
                    {
                        TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    });
                    await SendRequestAsync(ping, TimeSpan.FromMilliseconds(1200), _engineCts?.Token ?? CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch
                {
                    AbortCurrentSession("Dia chi mang thay doi / mat ket noi toi may chu.");
                }
            });
        }
    }

    private async Task ConnectionManagerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            SetState(ConnectionState.Connecting, $"Dang ket noi {_host}:{_port}...");

            try
            {
                await RunSessionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log($"[MAT MANG] {ex.Message}");
            }
            finally
            {
                CleanupSession();
            }

            if (ct.IsCancellationRequested) break;

            int pending = _db.GetPendingCount();
            SetState(ConnectionState.Offline, pending > 0
                ? $"Ngoai tuyen - Hang cho: {pending} phieu"
                : "Ngoai tuyen - Van cho phep ban/nhap hang");

            try
            {
                await Task.Delay(1200, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task RunSessionAsync(CancellationToken engineCt)
    {
        var tcpClient = new TcpClient { NoDelay = true };
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(engineCt))
        {
            connectCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
            await tcpClient.ConnectAsync(_host, _port, connectCts.Token).ConfigureAwait(false);
        }

        _tcpClient = tcpClient;
        _stream = tcpClient.GetStream();
        _writeLock = new SemaphoreSlim(1, 1);
        _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(engineCt);
        _snapshotWaiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _lastReceivedTicks, DateTime.UtcNow.Ticks);

        CancellationToken sessionCt = _sessionCts.Token;

        // Start reader loop immediately so HelloAck / FullSnapshot / Broadcasts are dispatched cleanly
        Task receiveTask = Task.Run(() => ReceiveLoopAsync(sessionCt), sessionCt);

        // 1. Handshake (Hello)
        long lastSeq = _db.GetLastServerSeq();
        bool hasSnap = _db.HasInitialSnapshot();
        var helloPacket = ProtocolJson.Create(MessageType.Hello, new HelloPayload
        {
            BranchId = _db.BranchId,
            LastServerSeq = lastSeq,
            HasLocalSnapshot = hasSnap
        });

        var helloReply = await SendRequestAsync(helloPacket, TimeSpan.FromSeconds(3), sessionCt).ConfigureAwait(false);
        var helloAck = ProtocolJson.DeserializePayload<HelloAckPayload>(helloReply);
        Log($"[KET NOI] Da dang nhap '{helloAck.BranchId}' vao {_host}:{_port} (ServerSeq={helloAck.CurrentServerSeq}).");

        // 2. Initial Full Snapshot if fresh client (D6)
        if (helloAck.FullSnapshotRequired)
        {
            SetState(ConnectionState.Syncing, "Dang tai du lieu kho lan dau...");
            using var snapTimeout = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
            snapTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            using (snapTimeout.Token.Register(() => _snapshotWaiter.TrySetCanceled()))
            {
                await _snapshotWaiter.Task.ConfigureAwait(false);
            }
            Log($"[DONG BO] Da tai xong du lieu ban dau (Seq={_db.GetLastServerSeq()}).");
        }

        // 3. Catch-up incremental events missed while offline (or during snapshot transfer)
        await PullMissedEventsAsync(sessionCt).ConfigureAwait(false);

        // 4. Start Heartbeat Loop (detects unplugged cable / disabled NIC in <= 3 seconds - D2)
        Task heartbeatTask = Task.Run(() => HeartbeatLoopAsync(sessionCt), sessionCt);

        // 5. Mark Online and flush any queued offline ops immediately (D3, D4, D5, D7)
        SetState(ConnectionState.Online, $"Truc tuyen ({_host}:{_port})");
        await FlushOutboxAsync(sessionCt).ConfigureAwait(false);

        // 6. Stay connected: flush whenever new local ops arrive, until session drops
        while (!sessionCt.IsCancellationRequested)
        {
            Task triggerTask = _syncTrigger.WaitAsync(sessionCt);
            Task completed = await Task.WhenAny(triggerTask, receiveTask, heartbeatTask).ConfigureAwait(false);

            if (completed == receiveTask || completed == heartbeatTask)
            {
                break;
            }

            await FlushOutboxAsync(sessionCt).ConfigureAwait(false);
        }

        AbortCurrentSession("Phien ket noi ket thuc.");
        try { await receiveTask.ConfigureAwait(false); } catch { }
        try { await heartbeatTask.ConfigureAwait(false); } catch { }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        if (_stream == null) return;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                PacketEnvelope? packet = await TcpPacketFraming.ReceiveAsync(_stream, ct).ConfigureAwait(false);
                if (packet == null)
                {
                    break;
                }

                Interlocked.Exchange(ref _lastReceivedTicks, DateTime.UtcNow.Ticks);

                if (packet.Type == MessageType.FullSnapshot)
                {
                    var snapshot = ProtocolJson.DeserializePayload<FullSnapshotPayload>(packet);
                    _db.ApplyFullSnapshot(snapshot);
                    _snapshotWaiter?.TrySetResult(true);
                    DataChanged?.Invoke();
                    continue;
                }

                if (packet.Type == MessageType.BroadcastEvent)
                {
                    var broadcast = ProtocolJson.DeserializePayload<BroadcastEventPayload>(packet);
                    _db.ApplySingleEvent(broadcast.Event);
                    DataChanged?.Invoke();
                    Log($"[REALTIME] Nhan cap nhat #{broadcast.Event.ServerSeq} ({broadcast.Event.EventType} {broadcast.Event.Sku} tu {broadcast.Event.BranchId}).");
                    continue;
                }

                if (!string.IsNullOrEmpty(packet.CorrelationId) &&
                    _pendingRequests.TryRemove(packet.CorrelationId, out var tcs))
                {
                    tcs.TrySetResult(packet);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Session aborted
        }
        catch (Exception ex)
        {
            Log($"[SOCKET] Ngat luong doc TCP: {ex.Message}");
        }
        finally
        {
            AbortCurrentSession("May chu dong ket noi hoac dut duong mang.");
        }
    }

    // Heartbeat loop detects silent cable unplug / disabled NIC (half-open TCP) within <= 3 seconds (D2)
    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        const int pingIntervalMs = 1000;
        const int maxSilenceMs = 3000;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(pingIntervalMs, ct).ConfigureAwait(false);

                long elapsedMs = (DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastReceivedTicks)) / TimeSpan.TicksPerMillisecond;
                if (elapsedMs > maxSilenceMs)
                {
                    Log($"[HEARTBEAT] Qua {elapsedMs}ms khong nhan phan hoi tu may chu -> Chuyen NGOAI TUYEN.");
                    AbortCurrentSession("Heartbeat timeout (>3s).");
                    break;
                }

                var ping = ProtocolJson.Create(MessageType.Ping, new PingPayload
                {
                    TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });

                await SendRequestAsync(ping, TimeSpan.FromMilliseconds(2000), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log($"[HEARTBEAT] Ping that bai: {ex.Message}");
                AbortCurrentSession("Khong nhan duoc PONG tu may chu.");
                break;
            }
        }
    }

    private async Task PullMissedEventsAsync(CancellationToken ct)
    {
        long sinceSeq = _db.GetLastServerSeq();
        var pullPacket = ProtocolJson.Create(MessageType.SyncPull, new SyncPullPayload
        {
            SinceServerSeq = sinceSeq
        });

        var reply = await SendRequestAsync(pullPacket, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        var eventsPayload = ProtocolJson.DeserializePayload<SyncEventsPayload>(reply);
        if (eventsPayload.Events.Count > 0)
        {
            _db.ApplySyncEvents(eventsPayload);
            DataChanged?.Invoke();
            Log($"[DONG BO] Da keo {eventsPayload.Events.Count} su kien moi tu may chu (Seq -> {eventsPayload.LatestServerSeq}).");
        }
    }

    // Flushes disk-persisted PendingOps sequentially; only removes an op after server OpAck (D5, D7)
    private async Task FlushOutboxAsync(CancellationToken ct)
    {
        await _flushLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var pending = _db.GetPendingOperations(pendingOnly: true);
            if (pending.Count == 0)
            {
                if (State == ConnectionState.Syncing)
                {
                    SetState(ConnectionState.Online, $"Truc tuyen ({_host}:{_port})");
                }
                return;
            }

            int total = pending.Count;
            bool useBatchPacing = total >= 5 && BatchDelayMs > 0;
            SetState(ConnectionState.Syncing, $"Dang dong bo 0/{total} phieu...");

            for (int i = 0; i < pending.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var op = pending[i];
                SetState(ConnectionState.Syncing, $"Dang dong bo {i + 1}/{total} phieu...");

                var submit = ProtocolJson.Create(MessageType.SubmitOp, new SubmitOpPayload
                {
                    OpId = op.OpId,
                    BranchId = op.BranchId,
                    Sku = op.Sku,
                    OpType = op.OpType,
                    QuantityDelta = op.QuantityDelta,
                    NewName = op.NewName,
                    OldName = op.OldName,
                    BaseNameVersion = op.BaseNameVersion,
                    Note = op.Note,
                    CreatedAt = op.CreatedAt
                });

                var reply = await SendRequestAsync(submit, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);

                if (reply.Type == MessageType.OpAck)
                {
                    var ack = ProtocolJson.DeserializePayload<OpAckPayload>(reply);
                    _db.MarkOperationAcked(ack);
                    DataChanged?.Invoke();
                    string dupInfo = ack.Duplicate ? " (da xu ly truoc do - chong trung)" : "";
                    Log($"[SYNC OK] {op.OpType} {op.Sku} (Delta={op.QuantityDelta}) -> Seq #{ack.ServerSeq}{dupInfo}");
                }
                else if (reply.Type == MessageType.OpConflict)
                {
                    var conflictPayload = ProtocolJson.DeserializePayload<OpConflictPayload>(reply);
                    _db.MarkOperationConflict(conflictPayload);
                    DataChanged?.Invoke();
                    Log($"[XUNG DOT] Phat hien xung dot doi ten {op.Sku}: Local='{conflictPayload.Conflict.LocalName}' vs Server='{conflictPayload.Conflict.ServerName}'!");
                    ConflictDetected?.Invoke(conflictPayload.Conflict);
                }
                else if (reply.Type == MessageType.Error)
                {
                    var err = ProtocolJson.DeserializePayload<ErrorPayload>(reply);
                    Log($"[LOI SERVER] {err.Code}: {err.Message}");
                }

                if (useBatchPacing && i + 1 < pending.Count)
                {
                    await Task.Delay(BatchDelayMs, ct).ConfigureAwait(false);
                }
            }

            // Pull once more in case other branches committed during our flush
            await PullMissedEventsAsync(ct).ConfigureAwait(false);
            SetState(ConnectionState.Online, $"Truc tuyen ({_host}:{_port})");
        }
        finally
        {
            _flushLock.Release();
        }
    }

    private async Task<PacketEnvelope> SendRequestAsync(PacketEnvelope packet, TimeSpan timeout, CancellationToken ct)
    {
        if (_stream == null || _writeLock == null)
        {
            throw new IOException("Chua co ket noi TCP.");
        }

        var tcs = new TaskCompletionSource<PacketEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[packet.CorrelationId] = tcs;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            await TcpPacketFraming.SendAsync(_stream, packet, _writeLock, timeoutCts.Token).ConfigureAwait(false);

            using (timeoutCts.Token.Register(() =>
            {
                if (!ct.IsCancellationRequested)
                {
                    tcs.TrySetException(new TimeoutException($"Het thoi gian cho phan hoi goi {packet.Type} ({timeout.TotalMilliseconds:F0}ms)."));
                }
                else
                {
                    tcs.TrySetCanceled();
                }
            }))
            {
                return await tcs.Task.ConfigureAwait(false);
            }
        }
        finally
        {
            _pendingRequests.TryRemove(packet.CorrelationId, out _);
        }
    }

    private void AbortCurrentSession(string reason)
    {
        var cts = _sessionCts;
        if (cts != null && !cts.IsCancellationRequested)
        {
            try { cts.Cancel(); } catch { }
        }

        foreach (var kv in _pendingRequests)
        {
            if (_pendingRequests.TryRemove(kv.Key, out var tcs))
            {
                tcs.TrySetException(new IOException(reason));
            }
        }

        _snapshotWaiter?.TrySetCanceled();
    }

    private void CleanupSession()
    {
        try { _sessionCts?.Cancel(); } catch { }
        try { _stream?.Dispose(); } catch { }
        try { _tcpClient?.Close(); } catch { }
        try { _tcpClient?.Dispose(); } catch { }
        try { _writeLock?.Dispose(); } catch { }
        try { _sessionCts?.Dispose(); } catch { }

        _stream = null;
        _tcpClient = null;
        _writeLock = null;
        _sessionCts = null;
    }

    private void SetState(ConnectionState state, string detail)
    {
        bool changed = State != state || StatusDetail != detail;
        State = state;
        StatusDetail = detail;
        if (changed)
        {
            ConnectionStateChanged?.Invoke(state, detail);
        }
    }

    private void Log(string msg) => LogMessage?.Invoke(msg);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;

        if (_engineCts != null)
        {
            try { _engineCts.Cancel(); } catch { }
        }
        AbortCurrentSession("Dong ung dung.");

        if (_managerTask != null)
        {
            try { await _managerTask.ConfigureAwait(false); } catch { }
        }

        CleanupSession();
        try { _engineCts?.Dispose(); } catch { }
        try { _syncTrigger.Dispose(); } catch { }
        try { _flushLock.Dispose(); } catch { }
    }
}
