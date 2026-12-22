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

    public FailureCard(Failure failure, ProfileState profile, IAppActions actions)
    {
        var edit = new Command(() => profile.App.StartEdit(profile));
        var notSent = failure.SignInSent ? "" : " " + Texts.NotSent;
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
                facts.Add(new(FactKind.Hint, Texts.ChangedPassword, null, Texts.UpdateIt, edit));
                Facts = facts;
                break;
            case FailureKind.Unreachable:
                (Row, Long) = (Texts.UnreachableRow, Texts.UnreachableLong);
                Message = Texts.NoAnswer + notSent;
                Facts =
                [
                    new(FactKind.Bad, string.Format(Texts.DidNotAnswer, profile.Server), failure.Reason),
                    new(FactKind.Hint, Texts.GuestNetwork, Texts.GuestNetworkWhy),
                    new(FactKind.Hint, Texts.AddressRight, null, Texts.CheckIt, edit)
                ];
                break;
            case FailureKind.SignInExpired:
                (Row, Long) = (Texts.ExpiredRow, Texts.ExpiredLong);
                Message = Texts.ExpiredMessage;
                Facts =
                [
                    new(FactKind.Hint, Texts.ExpiredConnect, Texts.ExpiredConnectWhy),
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
            case FailureKind.NeedsSignIn:
                (Row, Long) = (Texts.NeedsSignInRow, Texts.NeedsSignInLong);
                Message = Texts.NeedsSignInMessage + notSent;
                Facts = [new(FactKind.Hint, Texts.SetupSignOut, Texts.NeedsSignInWhy)];
                CanCopyDetails = false;
                break;
            case FailureKind.Dropped:
                (Row, Long) = (Texts.DroppedRow, Texts.DroppedLong);
                Message = failure.Reason is { Length: > 0 } why ? string.Format(Texts.DroppedReason, why) : Texts.DroppedMessage;
                Facts = [new(FactKind.Hint, Texts.ExpiredConnect, profile.HasCode ? Texts.ExpiredConnectWhy : null)];
                break;
            case FailureKind.Unreadable:
                (Row, Long) = (Texts.UnreadableRow, Texts.UnreadableLong);
                Message = Texts.UnreadableMessage;
                Facts = [new(FactKind.Hint, Texts.UnreadableAgain, Texts.UnreadableAgainWhy, Texts.UpdateIt, edit)];
                CanCopyDetails = false;
                break;
            case FailureKind.InUse:
                (Row, Long) = (Texts.InUseRow, Texts.InUseLong);
                Message = Texts.InUseMessage + notSent;
                Facts = [new(FactKind.Hint, Texts.InUseWait, Texts.InUseWaitWhy)];
                CanCopyDetails = false;
                IsError = false;
                break;
            case FailureKind.ProfileRefused:
                (Row, Long) = (Texts.RefusedRow, Texts.RefusedLong);
                Message = Texts.RefusedMessage + notSent;
                (Line, LineReason) = (failure.Line, failure.Reason);
                Facts = [new(FactKind.Hint, Texts.RefusedAsk, Texts.RefusedAskWhy, Texts.ReplaceFile, edit)];
                break;
            default:
                (Row, Long) = (Texts.OtherRow, Texts.OtherLong);
                Message = (failure.Reason + notSent).Trim();
                Facts = [];
                break;
        }
    }
}
