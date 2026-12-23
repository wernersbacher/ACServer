using System.Diagnostics;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using AssettoServer.Shared.Model;
using AssettoServer.Shared.Network.Http.Responses;
using AssettoServer.Shared.Network.Packets;
using AssettoServer.Shared.Network.Packets.Outgoing;
using AssettoServer.Shared.Network.Packets.Shared;

namespace AssettoServer.LoadTest;

/// <summary>Plays the steps of one driver of a scenario. Times are ms of the clock of the run.</summary>
internal sealed class ScenarioBot(ScenarioRun run, ScenarioDriver driver, int number)
{
    // The server answers a lap at once; without an answer it refused it
    private const int LapAnswerMs = 3000;
    // The server drops a chat message sent less than 1 s after the driver's last one
    private const int ChatIntervalMs = 1050;
    private const double WrongWaySpeedMs = 60 / 3.6;

    private readonly Lock _lock = new();
    private readonly List<double> _lapsAt = [];
    private readonly Queue<SessionType> _sessions = new();
    private readonly Dictionary<WaitFor, Queue<string>> _received = new()
    {
        [WaitFor.Chat] = new(), [WaitFor.App] = new(), [WaitFor.Results] = new()
    };
    private AppMessageFrames _appFrames = new();
    private ushort _appMessages;

    private BotClient? _client;
    private Task _connection = Task.CompletedTask;
    private CancellationTokenSource? _connectionStop;
    private string? _lost;
    private bool _kicked;
    private bool _leaving;
    private bool _welcomed;

    private SessionType _session;
    private int _sessionCount;
    private byte _sessionId;
    private double _joinedAt;
    private double _sessionAt;
    private double _greenAt;
    // Start of the session as the server last sent it, in the time of the client; null before the first one
    private long? _startTime;
    private bool _sessionOver;
    private bool _finished;
    private int _lapsAccepted;
    private bool _warnedOfSpeed;
    private int _timesSentToPits;

    // The distance and the speed (m/s) at a time, and how the car gets there (DrivingLine.Pose)
    private Func<double, (double Distance, double SpeedMs)> _motion = _ => (0, 0);
    private bool _leavesPits;
    private double? _pitsAt;
    private double _silentUntil;
    private double _lastChatAt = double.MinValue;

    public ScenarioDriver Driver => driver;

    /// <summary>The slot of the driver, null while not connected.</summary>
    public byte? Slot
    {
        get
        {
            lock (_lock)
                return _client != null && _lost == null ? _client.SessionId : null;
        }
    }

    /// <summary>Plays the steps. A failed step ends the whole run (<see cref="ScenarioRun.Fail"/>).</summary>
    public async Task PlayAsync(CancellationToken token)
    {
        double previousEnd = _client != null ? _joinedAt : run.Now;
        for (int i = 0; i < driver.Steps.Count; i++)
        {
            var step = driver.Steps[i];
            try
            {
                double due = await WaitForStartAsync(step, previousEnd, token);
                double late = run.Now - due;
                await DoAsync(step, token);
                previousEnd = run.Now;
                run.Report(driver.Name, "step", ("step", i + 1), ("do", step.Name), ("ok", true), ("lateMs", late > 50 ? Math.Round(late) : null));
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                run.Fail(driver.Name, i + 1, step.Name, ex.Message);
                return;
            }
        }

        run.Report(driver.Name, "finished");
    }

    /// <summary>Waits until the step is due and returns that time.</summary>
    private async Task<double> WaitForStartAsync(ScenarioStep step, double previousEnd, CancellationToken token)
    {
        if (step.AfterLap is { } after)
        {
            var other = after.Driver == null ? this : run.Bot(after.Driver);
            double? lapAt = null;
            if (!await UntilAsync(() => (lapAt = other.LapAt(after.Lap, GreenAt)) != null, step.TimeoutMs, token))
                throw new StepFailedException($"{other.Driver.Name} did not complete lap {after.Lap} within {step.TimeoutMs} ms.");
            previousEnd = lapAt!.Value;
        }

        // The start of the session gets more precise with every packet, so it is read again each time
        double Due() => step.AtMs + step.From switch
        {
            StepStart.Join => _joinedAt,
            StepStart.Session => _sessionAt,
            StepStart.Green => RaceStartAt,
            _ => previousEnd
        };
        await UntilAsync(() => run.Now >= Due(), null, token);
        return Due();
    }

    /// <summary>The green light of the race; in another session it is still to come.</summary>
    private double RaceStartAt
    {
        get
        {
            lock (_lock)
                return _session == SessionType.Race ? _greenAt : double.MaxValue;
        }
    }

    private double GreenAt
    {
        get
        {
            lock (_lock)
                return _greenAt;
        }
    }

    /// <summary>Also counts the laps before a rejoin, like the server.</summary>
    private int SessionLaps
    {
        get
        {
            lock (_lock)
                return _lapsAt.Count(at => at >= _greenAt);
        }
    }

    /// <summary>When this driver completed the lap (from 1) of the session that is running for both drivers.</summary>
    private double? LapAt(int lap, double greenAt)
    {
        lock (_lock)
        {
            double since = Math.Max(greenAt, _greenAt);
            var laps = _lapsAt.SkipWhile(at => at < since).ToArray();
            return laps.Length >= lap ? laps[lap - 1] : null;
        }
    }

    /// <summary>Waits for the condition; false after the timeout. Fails if the connection is lost.</summary>
    private async Task<bool> UntilAsync(Func<bool> condition, int? timeoutMs, CancellationToken token, bool mayLoseConnection = false)
    {
        double end = timeoutMs is { } timeout ? run.Now + timeout : double.MaxValue;
        while (!condition())
        {
            if (!mayLoseConnection && Volatile.Read(ref _lost) is { } reason)
                throw new StepFailedException($"The connection was lost: {reason}");
            if (run.Now >= end)
                return false;
            await Task.Delay(5, token);
        }

        return true;
    }

    private Task DoAsync(ScenarioStep step, CancellationToken token)
    {
        if (step is not (JoinStep or WaitStep { For: WaitFor.Disconnect }) && Volatile.Read(ref _lost) is { } reason)
            throw new StepFailedException($"The connection was lost: {reason}");

        return step switch
        {
            JoinStep => JoinAsync(step.TimeoutMs, token),
            LapsStep laps => LapsAsync(laps, token),
            WaitStep wait => WaitAsync(wait, token),
            ChatStep chat => ChatAsync(chat, token),
            WrongWayStep wrongWay => WrongWayAsync(wrongWay, token),
            OutageStep outage => OutageAsync(outage, token),
            _ => DoAtOnceAsync(step, token)
        };
    }

    /// <summary>The steps that take no time, also possible while driving.</summary>
    private async Task DoAtOnceAsync(ScenarioStep step, CancellationToken token)
    {
        var client = _client!;
        switch (step)
        {
            case CollisionStep collision:
                byte? other = null;
                if (collision.With != CollisionStep.Environment)
                    other = run.Bot(collision.With).Slot ?? throw new StepFailedException($"{collision.With} is not connected.");
                await client.SendAsync(new CollisionPacket(other, collision.SpeedKmh, CurrentPose().Sample.Position), token);
                break;
            case JumpStartStep:
                await client.SendAsync(new JumpStartPacket(), token);
                break;
            case TyreStep tyre:
                await client.SendAsync(new TyrePacket(tyre.Compound), token);
                break;
            case AppStep app:
                foreach (string frame in AppMessageFrames.Split(_appMessages++, app.Text))
                    await client.SendAsync(new AppMessageFrame(frame), token);
                break;
            case ChatStep chat:
                if (run.Now - _lastChatAt < ChatIntervalMs)
                    throw new StepFailedException($"The server drops a chat message less than {ChatIntervalMs} ms after the last one.");
                _lastChatAt = run.Now;
                await client.SendAsync(new ChatMessage { SessionId = client.SessionId, Message = chat.Text }, token);
                break;
            case OutageStep outage:
                Volatile.Write(ref _silentUntil, run.Now + outage.Ms);
                break;
            case JumpStep jump:
                if (jump.Spline is { } spline)
                    Stand(spline * run.Line.Length, inPits: false);
                else
                    Stand(run.Line.PitBox(client.SessionId), inPits: true);
                break;
            case LeaveStep:
                await LeaveAsync();
                break;
            case DropStep:
                await DropAsync();
                break;
            default:
                throw new UnreachableException(step.Name);
        }
    }

    private async Task ChatAsync(ChatStep chat, CancellationToken token)
    {
        await UntilAsync(() => run.Now - _lastChatAt >= ChatIntervalMs, null, token);
        await DoAtOnceAsync(chat, token);
    }

    private async Task OutageAsync(OutageStep outage, CancellationToken token)
    {
        await DoAtOnceAsync(outage, token);
        await UntilAsync(() => run.Now >= _silentUntil, null, token);
    }

    private async Task WrongWayAsync(WrongWayStep wrongWay, CancellationToken token)
    {
        double start = run.Now;
        double from = _motion(start).Distance;
        int session = _sessionCount;
        Move(session, now => (from - WrongWaySpeedMs * (now - start) / 1000, -WrongWaySpeedMs), _leavesPits, null);
        await UntilAsync(() => run.Now >= start + wrongWay.Ms, null, token);
        StopCar(session);
    }

    private async Task WaitAsync(WaitStep wait, CancellationToken token)
    {
        string Missing() => $"No {wait.For.ToString().ToLowerInvariant()}{(wait.Session is { } s ? $" {s}" : "")}"
                            + $"{(wait.Text != null ? $" with '{wait.Text}'" : "")} within {wait.TimeoutMs} ms.";
        switch (wait.For)
        {
            case WaitFor.Session:
                if (!await UntilAsync(() => Take(_sessions, session => session == wait.Session), wait.TimeoutMs, token))
                    throw new StepFailedException(Missing());
                break;
            case WaitFor.Disconnect:
                if (!await UntilAsync(() => Volatile.Read(ref _lost) != null, wait.TimeoutMs, token, mayLoseConnection: true))
                    throw new StepFailedException(Missing());
                if (wait.Text != null && !_lost!.Contains(wait.Text, StringComparison.Ordinal))
                    throw new StepFailedException($"The connection ended for another reason: {_lost}");
                await CloseAsync();
                break;
            default:
                if (!await UntilAsync(() => Take(_received[wait.For], text => wait.Text == null || text.Contains(wait.Text, StringComparison.Ordinal)),
                        wait.TimeoutMs, token))
                    throw new StepFailedException(Missing());
                break;
        }
    }

    /// <summary>Takes everything up to the first match out of the queue, so that each message answers one wait only.</summary>
    private bool Take<T>(Queue<T> queue, Func<T, bool> matches)
    {
        lock (_lock)
        {
            while (queue.TryDequeue(out var item))
            {
                if (matches(item))
                    return true;
            }

            return false;
        }
    }

    private async Task LapsAsync(LapsStep step, CancellationToken token)
    {
        int session = await WaitForGreenAsync(token);

        bool endless = step.Until != null;
        int sentToPits = _timesSentToPits;
        // A server that stops ends the session too; a kick does not
        bool Ended()
        {
            lock (_lock)
                return _sessionCount != session || _sessionOver || _finished || _timesSentToPits != sentToPits || (endless && _lost != null && !_kicked);
        }

        double start = run.Now;
        int acceptedBefore = _lapsAccepted;
        var during = new Queue<ScenarioStep>(step.During);

        // Plays the steps due by then; false if the laps end before
        async Task<bool> DriveUntilAsync(double at)
        {
            while (true)
            {
                double next = during.TryPeek(out var step) ? Math.Min(at, start + step.AtMs) : at;
                await UntilAsync(() => run.Now >= next || Ended(), null, token);
                if (Ended())
                    return false;
                if (step == null || start + step.AtMs > at)
                    return true;

                during.Dequeue();
                await DoAtOnceAsync(step, token);
                if (step is LeaveStep or DropStep)
                    return false;
            }
        }

        for (int lap = 0; endless || lap < step.Count; lap++)
        {
            if (await DriveLapAsync(step, lap, start + (double)lap * step.DriveTimeMs, session, DriveUntilAsync, token))
                continue;

            if (_client == null)
                return;
            if (_timesSentToPits != sentToPits)
            {
                // The lap starts again from the pit box
                sentToPits = _timesSentToPits;
                start = run.Now - (double)lap-- * step.DriveTimeMs;
                continue;
            }

            StopCar(session);
            if (!endless)
                throw new StepFailedException($"The session ended for the driver after {_lapsAccepted - acceptedBefore} of {step.Count} laps.");
            return;
        }

        StopCar(session);
        if (!await UntilAsync(() => Volatile.Read(ref _lapsAccepted) - acceptedBefore >= step.Count, LapAnswerMs, token))
            throw new StepFailedException($"The server accepted {_lapsAccepted - acceptedBefore} of {step.Count} laps.");
    }

    /// <summary>The server refuses laps before the start of a race. Returns the number of the session that is running then.</summary>
    private async Task<int> WaitForGreenAsync(CancellationToken token)
    {
        while (true)
        {
            int session;
            bool isRace;
            lock (_lock)
            {
                session = _sessionCount;
                isRace = _session == SessionType.Race;
            }

            if (isRace)
                await UntilAsync(() => run.Now >= GreenAt || Volatile.Read(ref _sessionCount) != session, null, token);
            // The server skips a race without enough drivers
            if (Volatile.Read(ref _sessionCount) == session)
                return session;
        }
    }

    /// <summary>Drives and reports one lap; false if the laps end before it is complete.</summary>
    private async Task<bool> DriveLapAsync(LapsStep step, int lap, double start, int session, Func<double, Task<bool>> driveUntilAsync,
        CancellationToken token)
    {
        var client = _client!;
        var line = run.Line;
        double from = _motion(start).Distance;
        double end = line.LapEnd(from);
        double length = end - from;
        var timing = step.Timing(lap, (end + line.PitBox(client.SessionId) - from) / length)
            ?? throw new StepFailedException("The car starts too close to its pit box to stop there.");
        double topSpeed = Enumerable.Range(0, step.Sectors.Length).Max(sector => timing.At(timing.SectorEnd(sector) - 0.001).Speed) * length * 1000;
        if (topSpeed > DrivingLine.MaxSpeedMs && !_warnedOfSpeed)
        {
            _warnedOfSpeed = true;
            run.Report(driver.Name, "warning", ("text", $"The car needs {topSpeed:F0} m/s for this lap and reports {DrivingLine.MaxSpeedMs:F0} m/s, the most the server accepts."));
        }

        Move(session, now =>
        {
            var (share, speed) = timing.At(now - start);
            return (from + share * length, speed * length * 1000);
        }, _leavesPits, step.Pit != null ? end : null);

        var moments = new List<(double At, Func<Task> Do)>();
        int[] sectors = step.Sectors;
        for (int i = 0; i < sectors.Length - 1; i++)
        {
            var packet = new SectorPacket((byte)i, (uint)sectors[i], 0);
            moments.Add((timing.SectorEnd(i), () => client.SendAsync(packet, token).AsTask()));
        }

        if (step.Pit is { } pit)
        {
            moments.Add((timing.TimeOf((end + line.PitEntryDistance - from) / length), () => ReportPit("entry")));
            moments.Add((timing.Stop.At, () => ReportPit("stop")));
            moments.Add((timing.Stop.At + timing.Stop.Length, async () =>
            {
                if (pit.Tyre != null)
                    await client.SendAsync(new TyrePacket(pit.Tyre), token);
                await ReportPit("exit");
            }));
        }

        foreach (var (at, action) in moments.OrderBy(m => m.At))
        {
            if (!await driveUntilAsync(start + at))
                return false;
            await action();
        }

        if (!await driveUntilAsync(start + step.DriveTimeMs))
            return false;
        await client.SendAsync(new LapPacket((uint)run.Now, (uint)step.TimeMs, sectors, (byte)step.Cuts, (byte)(SessionLaps + 1)), token);
        lock (_lock)
        {
            if (_sessionCount == session)
                _leavesPits = false;
        }

        return true;
    }

    private Task ReportPit(string what)
    {
        run.Report(driver.Name, "pit", ("what", what));
        return Task.CompletedTask;
    }

    /// <summary>Moves the car from now on, unless a new session has put it somewhere else.</summary>
    private void Move(int session, Func<double, (double, double)> motion, bool leavesPits, double? pitsAt)
    {
        lock (_lock)
        {
            if (_sessionCount == session)
                (_motion, _leavesPits, _pitsAt) = (motion, leavesPits, pitsAt);
        }
    }

    private void StopCar(int session)
    {
        double distance = _motion(run.Now).Distance;
        Move(session, _ => (distance, 0), _leavesPits, _pitsAt);
    }

    private void Stand(double distance, bool inPits)
    {
        lock (_lock)
            (_motion, _leavesPits, _pitsAt) = (_ => (distance, 0), inPits, null);
    }

    private CarPose CurrentPose()
    {
        lock (_lock)
        {
            var (distance, speed) = _motion(run.Now);
            return run.Line.Pose(distance, speed, _leavesPits, _pitsAt);
        }
    }

    public async Task JoinAsync(int timeoutMs, CancellationToken token)
    {
        double end = run.Now + timeoutMs;
        BotClient client;
        while (true)
        {
            client = new BotClient(number, new CollisionLog(), new ForwardLatency(), null, new BotDriver(driver.Name, ulong.Parse(driver.Guid),
                driver.Team, driver.Nation, driver.StewardApp, text => run.Report(driver.Name, "log", ("text", text)), OnPacket));
            try
            {
                string car = await ChooseCarAsync(token);
                await client.ConnectAsync(run.Options.Http.Address, run.Server.TcpPort, run.Server.UdpPort, car,
                    new LocalContent(run.Options.ContentRoot, allowMissingCarData: true), run.Options.Password, run.Server.Features,
                    run.Options.UdpPort == null, token);
                break;
            }
            catch (JoinRejectedException ex) when (ex.Answer == ACServerProtocol.NoSlotsAvailable && run.Now < end)
            {
                // The server may still be about to free the slot of a driver who just left
                client.Dispose();
                await Task.Delay(200, token);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        var handshake = client.Handshake;
        run.UseTrack(handshake);
        lock (_lock)
        {
            _client = client;
            _lost = null;
            _kicked = _leaving = _welcomed = false;
            _appFrames = new AppMessageFrames();
            _startTime = null;
            _lastChatAt = double.MinValue;
            _silentUntil = 0;
            _sessions.Clear();
            foreach (var queue in _received.Values)
                queue.Clear();
            _joinedAt = run.Now;
            // Who joins a running race starts from the pits
            BeginSession((SessionType)handshake.CurrentSession.Type, (byte)handshake.CurrentSession.Id, _joinedAt - handshake.SessionTime,
                handshake.SessionTime < 0 ? handshake.SpawnPosition : null);
        }

        _connectionStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _connection = StayConnectedAsync(client, _connectionStop.Token);
        if (!await UntilAsync(() => Volatile.Read(ref _welcomed), Math.Max(1, (int)(end - run.Now)), token))
            throw new StepFailedException("The server did not welcome the driver.");
        run.Report(driver.Name, "joined", ("carId", client.SessionId), ("car", handshake.CarModel), ("skin", handshake.CarSkin), ("guid", driver.Guid));
        ReportSession();
    }

    /// <summary>The car to ask the server for: the model, or with a skin a certain slot of it.</summary>
    private async Task<string> ChooseCarAsync(CancellationToken token)
    {
        var entries = await run.Http.GetFromJsonAsync<EntryListResponse>($"JSON%7C{driver.Guid}", token);
        var slots = (entries?.Cars ?? []).Where(slot => slot.Model == driver.Car).ToList();
        if (slots.Count == 0)
            throw new StepFailedException($"The entry list has no {driver.Car}.");
        if (driver.Skin == null)
            return driver.Car;
        if (slots.All(slot => slot.Skin != driver.Skin))
            throw new StepFailedException($"The entry list has no {driver.Car} with the skin {driver.Skin}.");
        int index = slots.FindIndex(slot => slot.Skin == driver.Skin && slot is { IsConnected: false, IsEntryList: true });
        return index >= 0
            ? $"{driver.Car}:{index}"
            : throw new JoinRejectedException($"No free {driver.Car} with the skin {driver.Skin}.", ACServerProtocol.NoSlotsAvailable);
    }

    private async Task StayConnectedAsync(BotClient client, CancellationToken token)
    {
        try
        {
            string reason = await client.RunAsync(() => run.Now < Volatile.Read(ref _silentUntil) ? null : CurrentPose(), token);
            if (client.KickMessage != null)
                reason += $" {client.KickMessage}";
            lock (_lock)
            {
                _kicked = client.KickedAt != null;
                Volatile.Write(ref _lost, reason);
            }

            if (!_leaving)
                run.Report(driver.Name, "disconnected", ("kicked", _kicked), ("reason", reason));
        }
        catch (OperationCanceledException)
        {
            // Closed by this side
        }
    }

    /// <summary>Leaves like a player who quits, and waits until the server has freed the slot.</summary>
    public async Task LeaveAsync()
    {
        if (_client == null)
            return;

        _leaving = true;
        if (_lost == null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await _client.SendCleanExitAsync(timeout.Token);
                await _connection.WaitAsync(timeout.Token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidOperationException)
            {
                // The connection is closed below in any case
            }

            run.Report(driver.Name, "left");
        }

        await CloseAsync();
    }

    private async Task DropAsync()
    {
        _leaving = true;
        await _connectionStop!.CancelAsync();
        await _connection;
        _client!.Abort();
        run.Report(driver.Name, "dropped");
        Forget();
    }

    private async Task CloseAsync()
    {
        await _connectionStop!.CancelAsync();
        await _connection;
        _client!.Dispose();
        Forget();
    }

    private void Forget()
    {
        _connectionStop!.Dispose();
        lock (_lock)
        {
            _client = null;
            // The next join starts afresh; until then nothing waits for this connection
            _lost = null;
        }
    }

    /// <summary>Takes a packet of the server, on the receiving task.</summary>
    private void OnPacket(ACServerProtocol id, PacketReader reader)
    {
        switch (id)
        {
            case ACServerProtocol.WelcomeMessage:
                Volatile.Write(ref _welcomed, true);
                break;
            case ACServerProtocol.CurrentSessionUpdate:
                OnSession(reader);
                break;
            case ACServerProtocol.RaceStart:
                OnRaceStart(reader.Read<int>(), reader.Read<uint>());
                break;
            case ACServerProtocol.LapCompleted:
                OnLap(reader);
                break;
            case ACServerProtocol.RaceOver:
                string session;
                lock (_lock)
                {
                    _sessionOver = true;
                    session = _session.ToString();
                    _received[WaitFor.Results].Enqueue(session);
                }

                run.Report(driver.Name, "results", ("session", ScenarioRun.Camel(session)));
                break;
            case ACServerProtocol.Chat:
                var chat = reader.ReadPacket<ChatMessage>();
                lock (_lock)
                    _received[WaitFor.Chat].Enqueue(chat.Message);
                run.Report(driver.Name, "chat", ("from", chat.SessionId == byte.MaxValue ? "server" : chat.SessionId), ("text", chat.Message));
                break;
            case ACServerProtocol.Extended when reader.Read<CSPMessageTypeTcp>() == CSPMessageTypeTcp.ClientMessage:
                reader.Read<byte>();
                if (reader.Read<CSPClientMessageType>() == CSPClientMessageType.LuaMessage && reader.Read<uint>() == AppMessageFrames.EventType)
                    OnAppFrame(reader.ReadStringFixed(Encoding.UTF8, AppMessageFrames.FrameCapacity));
                break;
        }
    }

    private void OnAppFrame(string frame)
    {
        if (_appFrames.Add(frame) is not { } message)
            return;
        lock (_lock)
            _received[WaitFor.App].Enqueue(message);
        run.Report(driver.Name, "app", ("text", message));
    }

    private void OnSession(PacketReader reader)
    {
        reader.ReadUTF8String();
        byte sessionId = reader.Read<byte>();
        var type = reader.Read<SessionType>();
        reader.Read<ushort>();
        reader.Read<ushort>();
        reader.Read<float>();
        byte[] grid = reader.ReadArrayFixed<byte>(reader.Buffer.Length - reader.ReadPosition - sizeof(long)).ToArray();
        long startTime = reader.Read<long>();

        bool toPits;
        lock (_lock)
        {
            // The server sends the running session again to put a car into its pit box
            toPits = sessionId == _sessionId && type == _session && _startTime is { } known && Math.Abs(startTime - known) < 500;
            if (toPits)
            {
                _timesSentToPits++;
                Stand(run.Line.PitBox(_client!.SessionId), inPits: true);
            }
            else
                BeginSession(type, sessionId, type == SessionType.Race ? double.MaxValue : run.Now, Array.IndexOf(grid, _client!.SessionId));
        }

        if (toPits)
            run.Report(driver.Name, "sentToPits");
        else
            ReportSession();
    }

    /// <summary>Under the lock.</summary>
    /// <param name="greenAt">When the session starts; the server sends a more precise time soon (<see cref="OnRaceStart"/>).</param>
    /// <param name="gridPosition">From 0, null for a car that starts from the pits in any case</param>
    private void BeginSession(SessionType type, byte id, double greenAt, int? gridPosition)
    {
        _session = type;
        _sessionId = id;
        _sessionAt = run.Now;
        _greenAt = greenAt;
        _startTime = null;
        _sessionOver = _finished = false;
        _sessions.Enqueue(type);
        Volatile.Write(ref _sessionCount, _sessionCount + 1);
        if (type == SessionType.Race && gridPosition is { } position)
        {
            Stand(run.Line.GridSlot(position), inPits: false);
            GridPosition = position;
        }
        else
        {
            Stand(run.Line.PitBox(_client!.SessionId), inPits: true);
            GridPosition = null;
        }
    }

    private int? GridPosition { get; set; }

    private void ReportSession() =>
        run.Report(driver.Name, "session", ("session", ScenarioRun.Camel(_session.ToString())), ("gridPosition", GridPosition + 1));

    /// <summary>The server repeats when the session starts, both times on the clock of this client.</summary>
    private void OnRaceStart(int startTime, uint serverNow)
    {
        lock (_lock)
        {
            double greenAt = run.Now + unchecked(startTime - (int)serverNow);
            // Still about the session before: UDP and TCP are not in order
            if (greenAt < _sessionAt - 1000 && _greenAt >= _sessionAt - 1000)
                return;
            _startTime = startTime;
            _greenAt = greenAt;
        }
    }

    private void OnLap(PacketReader reader)
    {
        byte slot = reader.Read<byte>();
        uint time = reader.Read<uint>();
        byte cuts = reader.Read<byte>();
        int cars = reader.Read<byte>();
        lock (_lock)
        {
            byte own = _client!.SessionId;
            for (int i = 0; i < cars; i++)
            {
                byte car = reader.Read<byte>();
                reader.Read<uint>();
                reader.Read<ushort>();
                if (reader.Read<byte>() != 0 && car == own)
                    _finished = true;
            }

            if (slot != own)
                return;
            _lapsAt.Add(run.Now);
            _lapsAccepted++;
        }

        run.Report(driver.Name, "lap", ("lap", SessionLaps), ("timeMs", time), ("cuts", cuts));
    }
}

internal sealed class StepFailedException(string message) : Exception(message);
