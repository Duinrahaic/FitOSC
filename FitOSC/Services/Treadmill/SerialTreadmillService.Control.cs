namespace FitOSC.Services.Treadmill;

// START, PAUSE, STOP, speed and incline follow the same rules on every serial treadmill:
// - Commands go out one at a time, in the order they were asked for, each with all its retries.
// - A pause or stop drops any waiting speed and incline, and is sent again until it arrives. One that never does ends
//   the session.
// - Speed and incline wait until the belt runs. After a pause or stop they also wait for START, or for a start on the
//   console, so none of them sets the belt moving.
// A driver only writes its commands in the Send methods and calls ReportBelt with every status.
public abstract partial class SerialTreadmillService
{
    // A start on the console shows as a halted report after the pause or stop, then active in steady reports for this
    // long. Reports from before the pause or stop can arrive after it, however late, but then in a burst that ends with
    // it halted.
    private static readonly TimeSpan RestartConfirmTime = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SteadyReportGap = TimeSpan.FromSeconds(1.5);

    // Held while a command and its retries are written.
    private readonly SemaphoreSlim _commandGate = new(1, 1);

    // Guards the fields below.
    private readonly object _beltLock = new();
    private bool _beltRuns;
    private decimal? _heldSpeed;
    private decimal? _heldIncline;
    private bool _halted;
    private int _halts;
    private bool _haltSent;
    private bool _haltReported;
    private long? _restartedAt;
    private long _reportedAt;

    /// <summary>Writes the start command; returns whether it reached the treadmill.</summary>
    protected abstract Task<bool> SendStartAsync();

    /// <summary>Writes the pause command; called again while it does not reach the treadmill.</summary>
    protected abstract Task<bool> SendPauseAsync();

    /// <summary>Writes the stop command; called again while it does not reach the treadmill.</summary>
    protected abstract Task<bool> SendStopAsync();

    /// <summary>Writes the speed (km/h) and incline that are given. Only called while the belt runs.</summary>
    protected abstract Task<bool> SendTargetsAsync(decimal? speed, decimal? incline);

    /// <summary>Runs before START takes its turn, for steps that wait on the treadmill. False leaves START unsent.</summary>
    protected virtual Task<bool> PrepareStartAsync() => Task.FromResult(true);

    protected virtual bool CanStart => true;

    protected virtual bool CanPause => true;

    protected virtual bool HasIncline => true;

    /// <summary>Whether a pause or stop was asked for and the belt has not been started since.</summary>
    protected bool Halted
    {
        get
        {
            lock (_beltLock)
                return _halted;
        }
    }

    public sealed override async Task StartAsync()
    {
        int halts;
        lock (_beltLock)
            halts = _halts;

        if (!await PrepareStartAsync())
            return;

        await InOrderAsync(async () =>
        {
            // A pause or stop asked for while this start waited wins.
            if (HaltedSince(halts) || !CanStart || !await SendStartAsync())
                return;

            lock (_beltLock)
            {
                if (_halts == halts)
                    _halted = false;
            }
        });
    }

    public sealed override Task PauseAsync()
    {
        if (CanPause)
            return HaltAsync(SendPauseAsync);

        Logger.LogInformation("Pause not sent: the belt is still, or the treadmill has no pause");
        return Task.CompletedTask;
    }

    public sealed override Task StopAsync() => HaltAsync(SendStopAsync);

    public sealed override Task SetSpeedAsync(decimal speed)
    {
        lock (_beltLock)
            _heldSpeed = speed;
        return SendHeldAsync();
    }

    public sealed override Task SetInclineAsync(decimal incline)
    {
        if (!HasIncline)
        {
            Logger.LogInformation("This treadmill has no incline control");
            return Task.CompletedTask;
        }

        lock (_beltLock)
            _heldIncline = incline;
        return SendHeldAsync();
    }

    /// <summary>
    /// Takes the belt's state from a status: active from the countdown until it is halted, and running once it takes a
    /// speed. Sends a held speed and incline when it runs.
    /// </summary>
    protected void ReportBelt(bool active, bool running)
    {
        lock (_beltLock)
        {
            _beltRuns = running;
            LiftHaltAfterRestart(active);
            if (_halted || !running || (_heldSpeed == null && _heldIncline == null))
                return;
        }
        _ = SendHeldAsync();
    }

    /// <summary>Writes a frame in turn with the other commands.</summary>
    protected async Task<bool> WriteInOrderAsync(byte[] frame)
    {
        var written = false;
        await InOrderAsync(async () => written = await WriteAsync(frame));
        return written;
    }

    private async Task HaltAsync(Func<Task<bool>> send)
    {
        int halts;
        lock (_beltLock)
        {
            halts = ++_halts;
            (_halted, _haltSent, _haltReported, _restartedAt) = (true, false, false, null);
            (_heldSpeed, _heldIncline) = (null, null);
        }

        await InOrderAsync(async () =>
        {
            var failures = 0;
            while (!await send())
            {
                // A newer pause or stop is next in line.
                if (HaltedSince(halts))
                    return;
                if (++failures == FailedWritesBeforeLost)
                {
                    LoseSession("a pause or stop could not be sent");
                    return;
                }
            }

            lock (_beltLock)
            {
                if (_halts == halts)
                    _haltSent = true;
            }
        });
    }

    /// <summary>
    /// Sends the held speed and incline if the belt takes them now; otherwise they stay held for the next running status,
    /// as do ones that fail to send.
    /// </summary>
    private Task SendHeldAsync() => InOrderAsync(async () =>
    {
        decimal? speed, incline;
        int halts;
        lock (_beltLock)
        {
            (speed, incline) = (_heldSpeed, _heldIncline);
            if (speed == null && incline == null)
                return;
            if (_halted || !_beltRuns)
            {
                Logger.LogInformation("Speed and incline will apply once the belt runs");
                return;
            }
            (_heldSpeed, _heldIncline) = (null, null);
            halts = _halts;
        }

        if (await SendTargetsAsync(speed, incline))
            return;

        lock (_beltLock)
        {
            if (_halts != halts)
                return;
            _heldSpeed ??= speed;
            _heldIncline ??= incline;
        }
    });

    private async Task InOrderAsync(Func<Task> send)
    {
        try
        {
            await _commandGate.WaitAsync(SessionToken);
        }
        catch (OperationCanceledException)
        {
            return; // The session ended first.
        }

        try
        {
            await send();
        }
        finally
        {
            _commandGate.Release();
        }
    }

    private bool HaltedSince(int halts)
    {
        lock (_beltLock)
            return _halts != halts;
    }

    /// <summary>Lets speed and incline through again once the belt was started on the console. Runs inside the lock.</summary>
    private void LiftHaltAfterRestart(bool active)
    {
        var now = Environment.TickCount64;
        var steady = now - _reportedAt <= SteadyReportGap.TotalMilliseconds;
        _reportedAt = now;
        if (!_halted || !_haltSent)
            return;

        if (!active)
            (_haltReported, _restartedAt) = (true, null);
        else if (_haltReported && (_restartedAt == null || !steady))
            _restartedAt = now;
        else if (now - _restartedAt >= RestartConfirmTime.TotalMilliseconds)
            _halted = false;
    }

    private void ResetBelt()
    {
        lock (_beltLock)
        {
            (_beltRuns, _halted, _restartedAt) = (false, false, null);
            (_heldSpeed, _heldIncline) = (null, null);
        }
    }
}
