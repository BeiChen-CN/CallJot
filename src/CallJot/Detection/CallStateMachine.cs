namespace CallJot.Detection;

internal enum CallPhase { SourceUnavailable, Idle, Pending, Connected, DetectionUnavailable }
internal sealed record CallObservation(int RootProcessId, DateTime RootStartedUtc, nint CallWindow,
    bool RootExists, bool WindowExists, bool HasDurationControl, bool DurationReady,
    bool IsMinimized, bool IsHidden, bool ReadSucceeded)
{
    internal int WindowPid { get; init; }
    internal CallSource Source { get; init; }
    internal QqEvidence QqEvidence { get; init; }
}
internal sealed record CallIdentity(int RootProcessId, DateTime RootStartedUtc, long Sequence, CallSource Source = CallSource.Weixin);
internal readonly record struct ProcessRoot(int Id, DateTime StartedUtc, CallSource Source = CallSource.Weixin);
internal record CallStatus(ProcessRoot Root, CallPhase Phase, CallIdentity? ActiveCall, bool IsStale = false,
    CallDetails? Details = null, bool CanConfirm = true);

internal sealed class CallStateMachine(DetectionRules rules)
{
    internal CallStateMachine() : this(DetectionRules.BuiltIn) { }

    private TimeSpan? missingSince, unreadableSince;
    internal int Confirmations { get; private set; }
    private long sequence;
    private (nint Window, int Pid) candidate;
    private ProcessRoot? root;
    public CallIdentity? ActiveCall { get; private set; }
    public nint TrackedWindow { get; private set; }
    public bool IsStale { get; private set; }

    internal CallStatus Status(CallPhase phase, CallObservation o, CallDetails? details)
    {
        // Grace periods preserve an existing recording, never permission to start one.
        bool canConfirm = phase == CallPhase.Connected && !IsStale && ActiveCall != null &&
            o.RootExists && o.ReadSucceeded && o.WindowExists && !o.IsHidden && !o.IsMinimized &&
            o.HasDurationControl && o.DurationReady && o.CallWindow != 0 && o.CallWindow == TrackedWindow &&
            details != null && details.Window == o.CallWindow && o.WindowPid > 0 && details.WindowPid == o.WindowPid;
        return new(new(o.RootProcessId, o.RootStartedUtc, o.Source), phase, ActiveCall, IsStale, details, canConfirm);
    }

    private void Reset()
    {
        ActiveCall = null;
        Confirmations = 0;
        TrackedWindow = 0;
        missingSince = unreadableSince = null;
        IsStale = false;
    }

    public CallPhase Observe(CallObservation observation, TimeSpan now)
    {
        var o = observation;
        var current = new ProcessRoot(o.RootProcessId, o.RootStartedUtc, o.Source);
        if (root != current || !o.RootExists || o.QqEvidence is QqEvidence.OtherPage or QqEvidence.Inactive) Reset();
        root = current;
        if (!o.RootExists) return CallPhase.SourceUnavailable;

        bool visible = o.WindowExists && !o.IsHidden && !o.IsMinimized;
        bool readable = o.ReadSucceeded && visible;
        // A replacement may be the first sample after the entire end grace period elapsed.
        if (missingSince.HasValue && now - missingSince.Value >= rules.EndGrace && readable && o.HasDurationControl) Reset();
        if (ActiveCall != null)
        {
            bool destroyed = !o.WindowExists && o.CallWindow == TrackedWindow;
            if (destroyed || (readable && !o.HasDurationControl))
            {
                missingSince ??= now;
                if (now - missingSince >= rules.EndGrace) Reset();
            }
            else missingSince = null;

            if (ActiveCall != null)
            {
                if (readable && o.HasDurationControl) TrackedWindow = o.CallWindow;
                if (o.ReadSucceeded && (visible || o.HasDurationControl)) unreadableSince = null;
                else unreadableSince ??= now;
                IsStale = now - unreadableSince >= rules.StaleAfter;
                return CallPhase.Connected;
            }
        }

        if (!readable || !o.HasDurationControl || !o.DurationReady)
        {
            Confirmations = 0;
            if (!o.ReadSucceeded || (o.WindowExists && !visible)) return CallPhase.DetectionUnavailable;
            return visible ? CallPhase.Pending : CallPhase.Idle;
        }
        if (candidate != (o.CallWindow, o.WindowPid))
        {
            candidate = (o.CallWindow, o.WindowPid);
            Confirmations = 0;
        }
        if (++Confirmations < rules.ConfirmationSamples) return CallPhase.Pending;
        TrackedWindow = o.CallWindow;
        ActiveCall = new(current.Id, current.StartedUtc, ++sequence, current.Source);
        return CallPhase.Connected;
    }
}
