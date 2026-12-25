namespace PassTunnel.App.State;

public enum FactKind { Good, Warning, Bad, Hint }

/// One line of a failure: what is known or worth a try, with a sign, words, and sometimes something to click.
public sealed record Fact(FactKind Kind, string Title, string? Detail = null, string? Link = null, Command? Open = null)
{
    public bool IsGood => Kind == FactKind.Good;
    public bool IsWarning => Kind == FactKind.Warning;
    public bool IsBad => Kind == FactKind.Bad;
    public bool IsHint => Kind == FactKind.Hint;
}

/// A failure in words: what the row, the status line and the card say. The same words as on the Mac wherever it has them.
public sealed class FailureCard
{
    public string Row { get; }
    public string Long { get; }
    public string Message { get; }
    public ProfileLine? Line { get; }
    public string? LineReason { get; }
    public IReadOnlyList<Fact> Facts { get; }

    /// For the user's IT team. Not when the reason is on this PC.
    public bool CanCopyDetails { get; }

    /// Red is for what went wrong. A user who waits for somebody else, or has to sign in again, did nothing wrong.
    public bool IsError { get; }

    /// For a profile that reconnects by itself: why it did not, or no longer.
    public string? WhyItStopped { get; }

    public static string WhyStopped(StopReason reason) => reason switch
    {
        StopReason.TriesUsed => string.Format(Texts.StoppedTries, Reconnect.MaxTries),
        StopReason.Refused => Texts.StoppedRefused,
        StopReason.InDoubt => Texts.StoppedInDoubt,
        StopReason.AskedAgain => Texts.StoppedAskedAgain,
        StopReason.Unstable => Texts.StoppedUnstable,
        StopReason.OtherConnection => Texts.StoppedOther,
        StopReason.NotLost => Texts.StoppedNotLost,
        StopReason.Unwanted => Texts.StoppedUnwanted,
        StopReason.CodesInDoubt => Texts.StoppedCodes,
        _ => Texts.StoppedNoUse
    };

    public FailureCard(Failure failure, ProfileState profile, IAppActions actions)
    {
        WhyItStopped = failure.Stopped is { } stopped ? WhyStopped(stopped) : null;
        var edit = new Command(() => profile.App.StartEdit(profile));
        var notSent = failure.SignInSent ? "" : " " + Texts.NotSent;
        // Usually these end a sign-in before anything of the user goes out. An AnyConnect sign-in takes several connections, so it can also be in the middle.
        var whetherSent = failure.SignInSent && profile.IsAnyConnect ? " " + Texts.WasSent : notSent;
        // What the server offered belongs to the profile as it was when the sign-in began.
        bool IsStill(SignInTarget target) => profile.Target?.IsSameAs(target) != false;
        string? WithWords(string? text) => failure.ServerSays is { } says && text != null ? string.Format(Texts.ReasonServerSays, text.TrimEnd('.'), says) : text;
        IsError = true;
        CanCopyDetails = true;
        switch (failure.Kind)
        {
            case FailureKind.SignInRejected:
                (Row, Long) = (Texts.RejectedRow, Texts.RejectedLong);
                Message = failure.Reason is { Length: > 0 } reason ? string.Format(Texts.RejectedReason, reason) : Texts.RejectedMessage;
                var facts = new List<Fact>();
                if (failure.SecondsLeft is { } left)
                {
                    facts.Add(left > CodeState.FewSeconds
                        ? new(FactKind.Good, Texts.CodeWasFresh, string.Format(Texts.SentWith, left))
                        : new(FactKind.Warning, Texts.CodeWasExpiring, string.Format(Texts.SentWithFew, left)));
                    facts.Add(new(FactKind.Hint, Texts.ClockRight, Texts.ClockWhy, Texts.OpenDateTime, new(actions.OpenDateAndTime)));
                }
                if (!profile.AsksPassword) facts.Add(new(FactKind.Hint, Texts.ChangedPassword, null, Texts.UpdateIt, edit));
                Facts = facts;
                break;
            case FailureKind.Unreachable:
                (Row, Long) = (Texts.UnreachableRow, Texts.UnreachableLong);
                Message = Texts.NoAnswer + whetherSent;
                Facts =
                [
                    new(FactKind.Bad, string.Format(Texts.DidNotAnswer, failure.Server ?? profile.Server), failure.Reason),
                    new(FactKind.Hint, Texts.GuestNetwork, Texts.GuestNetworkWhy),
                    new(FactKind.Hint, Texts.AddressRight, null, Texts.CheckIt, edit)
                ];
                break;
            case FailureKind.SignInExpired:
                (Row, Long) = (Texts.ExpiredRow, Texts.ExpiredLong);
                Message = Texts.ExpiredMessage;
                Facts =
                [
                    new(FactKind.Hint, Texts.ExpiredConnect, profile.AsksCode ? Texts.ExpiredConnectAsks : Texts.ExpiredConnectWhy),
                    new(FactKind.Hint, Texts.ExpiredOften, Texts.ExpiredOftenWhy)
                ];
                IsError = false;
                break;
            case FailureKind.ServiceNotRunning:
                (Row, Long) = (Texts.NoServiceRow, Texts.NoServiceLong);
                Message = Texts.NoServiceMessage + notSent;
                Facts =
                [
                    new(FactKind.Hint, Texts.NoServiceRestart, Texts.NoServiceRestartWhy),
                    new(FactKind.Hint, Texts.NoServiceStill, Texts.NoServiceStillWhy)
                ];
                CanCopyDetails = false;
                break;
            case FailureKind.NoAccess:
                (Row, Long) = (Texts.NoAccessRow, Texts.NoAccessLong);
                Message = Texts.NoAccessMessage + notSent;
                Facts = [new(FactKind.Hint, Texts.NoAccessAsk, Texts.NoAccessAskWhy, Texts.WhatToDo, new(() => profile.App.ShowSetup(ServiceState.NoAccess)))];
                CanCopyDetails = false;
                break;
            case FailureKind.Dropped:
                (Row, Long) = (Texts.DroppedRow, Texts.DroppedLong);
                Message = (failure.Reason is { Length: > 0 } why ? string.Format(Texts.DroppedReason, WithWords(why)) : WithWords(Texts.DroppedMessage))
                    + (WhyItStopped == null ? " " + Texts.DroppedStays : "");
                Facts = [new(FactKind.Hint, Texts.ExpiredConnect, profile.AsksCode ? Texts.ExpiredConnectAsks : profile.HasCode ? Texts.ExpiredConnectWhy : null)];
                // It would not have come back by itself when, for example, an AnyConnect server ends it.
                if (profile is { Reconnects: false, Asks: false } && (failure.IsTemporary || !profile.IsAnyConnect)) Facts = [.. Facts, new(FactKind.Hint, Texts.ReconnectOffer, null, Texts.ReconnectTurnOn, edit)];
                break;
            case FailureKind.Unreadable:
                (Row, Long) = (Texts.UnreadableRow, Texts.UnreadableLong);
                Message = Texts.UnreadableMessage;
                Facts = [new(FactKind.Hint, Texts.UnreadableAgain, profile.IsAccount ? Texts.UnreadableAgainAccount : Texts.UnreadableAgainWhy, Texts.UpdateIt, edit)];
                CanCopyDetails = false;
                break;
            case FailureKind.InUse:
                (Row, Long) = (Texts.InUseRow, Texts.InUseLong);
                Message = Texts.InUseMessage + notSent;
                Facts = [new(FactKind.Hint, Texts.InUseWait, Texts.InUseWaitWhy)];
                CanCopyDetails = false;
                IsError = false;
                break;
            case FailureKind.Conflict:
                (Row, Long) = (Texts.ConflictRow, Texts.ConflictLong);
                Message = failure.Reason + notSent;
                Facts = [new(FactKind.Hint, Texts.ConflictDisconnect, profile.HasCode && failure.SignInSent ? Texts.ExpiredConnectWhy : null)];
                CanCopyDetails = false;
                IsError = false;
                break;
            case FailureKind.ProfileRefused:
                (Row, Long) = (Texts.RefusedRow, Texts.RefusedLong);
                Message = Texts.RefusedMessage + notSent;
                (Line, LineReason) = (failure.Line, failure.Reason);
                Facts = [new(FactKind.Hint, Texts.RefusedAsk, Texts.RefusedAskWhy, Texts.ReplaceFile, edit)];
                break;
            case FailureKind.NotTrusted:
                var isChange = failure.IsKeyChange;
                (Row, Long) = isChange ? (Texts.KeyChangedRow, Texts.KeyChangedLong) : (Texts.UntrustedRow, Texts.UntrustedLong);
                Message = failure.Reason + whetherSent;
                var known = new List<Fact>();
                if (failure.Pin is { } pin) known.Add(new(FactKind.Hint, Texts.ServersKey, failure.Word == null ? pin : $"{pin}\n{failure.Word}"));
                if (failure.Trust is { } gone && !IsStill(gone.Target)) known.Add(new(FactKind.Hint, Texts.TrustStale));
                else if (failure.Trust is { } offer)
                    known.Add(new(FactKind.Warning, Texts.TrustCheckTitle, isChange ? Texts.KeyChangedCheck : Texts.TrustCheck, isChange ? Texts.TrustKeyMore : Texts.TrustServerMore,
                        new(() => profile.App.Dialog = new TrustQuestion(profile, offer, actions))));
                Facts = known;
                break;
            case FailureKind.GroupNeeded:
                (Row, Long) = (Texts.GroupRow, Texts.GroupLong);
                Message = failure.Reason + notSent;
                Facts = [failure.Groups is { } before && !IsStill(before.Target) ? new(FactKind.Hint, Texts.TrustStale)
                    : failure.Groups is { Names.Count: > 0 } groups
                    ? new(FactKind.Hint, Texts.GroupChoose, null, Texts.GroupChooseMore, new(() => profile.App.Dialog = new GroupQuestion(profile, groups, actions)))
                    : new(FactKind.Hint, Texts.GroupHint, null, Texts.OpenProfile, edit)];
                IsError = false;
                break;
            case FailureKind.CodeWanted when failure.IsUnclear:
                (Row, Long) = (Texts.UnclearRow, Texts.UnclearLong);
                Message = WithWords(Texts.UnclearMessage)!;
                var ways = new List<Fact>();
                if (!profile.AsksPassword) ways.Add(new(FactKind.Hint, Texts.ChangedPassword, null, Texts.UpdateIt, edit));
                ways.Add(profile is { SendsCodeSeparately: true } and ({ HasSecret: true } or { AsksCode: true }) ? new(FactKind.Hint, Texts.ExpiredConnect, Texts.UnclearAgain)
                    : new(FactKind.Hint, Texts.UnclearCode, profile.HasSecret || profile.AsksCode ? string.Format(Texts.CodeWantedChange, Texts.FormatAsked) : Texts.CodeWantedAdd, Texts.OpenProfile, edit));
                Facts = ways;
                IsError = false;
                break;
            case FailureKind.WrongServerName:
                (Row, Long, Message) = (Texts.OtherRow, Texts.OtherLong, failure.Reason + notSent);
                Facts = [new(FactKind.Hint, Texts.AddressRight, null, Texts.OpenProfile, edit)];
                CanCopyDetails = false;
                break;
            case FailureKind.CodeWanted:
                (Row, Long) = (Texts.CodeWantedRow, Texts.CodeWantedLong);
                Message = profile.HasSecret || profile.AsksCode ? Texts.CodeWantedTogether : Texts.CodeWantedNone;
                Facts = [new(FactKind.Hint, profile.HasSecret || profile.AsksCode ? string.Format(Texts.CodeWantedChange, Texts.FormatAsked) : Texts.CodeWantedAdd, null, Texts.OpenProfile, edit)];
                IsError = false;
                break;
            case FailureKind.CodeTooLate:
                (Row, Long, Message) = (Texts.CodeTooLateRow, Texts.CodeTooLateLong, Texts.CodeTooLateMessage);
                Facts = [new(FactKind.Hint, Texts.ExpiredConnect, profile.AsksCode ? Texts.CodeTooLateAsks : Texts.ExpiredConnectWhy)];
                IsError = false;
                break;
            case FailureKind.SingleSignOn:
                (Row, Long, Message) = (Texts.SsoRow, Texts.SsoLong, Texts.SsoMessage + notSent);
                Facts = [new(FactKind.Hint, Texts.AskItTeam, Texts.SsoAskWhy)];
                break;
            case FailureKind.ClientCertificate:
                (Row, Long, Message) = (Texts.NeedsCertificateRow, Texts.NeedsCertificateLong, Texts.NeedsCertificateMessage + notSent);
                Facts = [new(FactKind.Hint, Texts.AskItTeam, Texts.NeedsCertificateAskWhy)];
                break;
            case FailureKind.HostScan:
                (Row, Long, Message) = (Texts.HostScanRow, Texts.HostScanLong, Texts.HostScanMessage + notSent);
                Facts = [new(FactKind.Hint, Texts.AskItTeam, Texts.HostScanAskWhy)];
                break;
            case FailureKind.OldDriver:
                (Row, Long, Message) = (Texts.OtherRow, Texts.OtherLong, failure.Reason + notSent);
                // A newer program can leave its adapter on the old driver (docs/WINDOWS_INSTALLER.md).
                Facts = [new(FactKind.Hint, Texts.OldDriverProgram, Texts.OldDriverProgramWhy), new(FactKind.Hint, Texts.OldDriverStill, Texts.OldDriverStillWhy)];
                break;
            default:
                (Row, Long) = (Texts.OtherRow, Texts.OtherLong);
                Message = (WithWords(failure.Reason) + notSent).Trim();
                Facts = [];
                break;
        }
        // The text for a refused sign-in says it already.
        if (WhyItStopped != null && failure.Kind != FailureKind.SignInRejected) Message = $"{Message} {WhyItStopped}".Trim();
    }
}
