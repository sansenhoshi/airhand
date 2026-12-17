namespace Airhand.WinUI;

internal enum PointerPressAction
{
    Ignore,
    AcquireAndForward,
    AcquireAndSwallow
}

internal sealed class SessionInputPolicy
{
    internal bool HoverSuppressed { get; private set; }
    internal bool RelativeClickRequired { get; private set; } = true;
    internal bool SwallowingClick { get; private set; }
    internal uint MouseButtons { get; private set; }
    internal bool TrackingClick => MouseButtons != 0 || SwallowingClick;
    internal bool AutomaticRelative { get; private set; }
    private const int DesktopDelayMs = 250;
    private const int ButtonReleaseGraceMs = 120;
    private const int MenuDesktopDelayMs = 80;
    private const int MenuHintLifetimeMs = 1000;
    private long? menuHintUntilMs;
    private bool desktopMenuHinted;
    internal long? DesktopDueMs { get; private set; }

    internal void OnPossibleRemoteMenu(long nowMs)
    {
        if (AutomaticRelative && DesktopDueMs is null)
            menuHintUntilMs = nowMs + MenuHintLifetimeMs;
    }

    internal void ObserveCursor(bool hidden, long nowMs)
    {
        // Cursor packets report changes, not a heartbeat. Start one deadline on
        // the first visible sample. Shape updates must not postpone it.
        if (hidden)
        {
            AutomaticRelative = true;
            DesktopDueMs = null;
        }
        else if (AutomaticRelative && DesktopDueMs is null)
        {
            desktopMenuHinted = menuHintUntilMs is long until && nowMs < until;
            DesktopDueMs = nowMs + (desktopMenuHinted ? MenuDesktopDelayMs : DesktopDelayMs);
            menuHintUntilMs = null;
        }
    }

    internal bool TryReturnToDesktop(long nowMs)
    {
        if (TrackingClick || DesktopDueMs is not long due || nowMs < due) return false;
        DesktopDueMs = null;
        AutomaticRelative = false;
        return true;
    }

    // Only a press inside the picture can start a sequence. WinUI delivers
    // subsequent button transitions as moves, even with a stationary pointer.
    internal bool HasButtonChangeOnMove(uint current) =>
        SwallowingClick ? current == 0 : MouseButtons != 0 && current != MouseButtons;

    internal void ForwardButtons(uint current, long nowMs, Action<int, bool> send)
    {
        uint changed = MouseButtons ^ current;
        for (int i = 0; i < 5; ++i)
            if ((changed & (1u << i)) != 0)
                send(i, (current & (1u << i)) != 0);
        if (current == 0 && MouseButtons != 0 && DesktopDueMs is long due)
        {
            // The host may restore mouse capture in response to this button up.
            // Keep relative input until the peer has had time to report it.
            int grace = desktopMenuHinted ? MenuDesktopDelayMs : ButtonReleaseGraceMs;
            DesktopDueMs = Math.Max(due, nowMs + grace);
        }
        MouseButtons = current;
    }

    internal bool CanSendAbsolute(bool wantsRelative) => !wantsRelative && !SwallowingClick;

    internal void Reset()
    {
        HoverSuppressed = false;
        RelativeClickRequired = true;
        SwallowingClick = false;
        MouseButtons = 0;
        AutomaticRelative = false;
        DesktopDueMs = null;
        menuHintUntilMs = null;
        desktopMenuHinted = false;
    }

    internal void OnModeChanged() => Reset();

    internal void OnInputReleased(bool wantsRelative, bool clearEscape)
    {
        SwallowingClick = false;
        MouseButtons = 0;
        menuHintUntilMs = null;
        if (wantsRelative) RelativeClickRequired = true;
        if (clearEscape) HoverSuppressed = false;
    }

    internal void OnLocalEscapeRelease(bool wantsRelative)
    {
        HoverSuppressed = true;
        SwallowingClick = false;
        if (wantsRelative) RelativeClickRequired = true;
    }

    internal void OnKeyboardEnterAcquire()
    {
        HoverSuppressed = false;
        RelativeClickRequired = false;
    }

    internal void OnPointerLeftPicture(bool relativeLocked)
    {
        if (!relativeLocked) HoverSuppressed = false;
    }

    internal void OnRemoteCursorChanged(bool wasRelative, bool wantsRelative, bool foregroundAndActive)
    {
        if (!wasRelative && wantsRelative)
            RelativeClickRequired = HoverSuppressed || !foregroundAndActive;
    }

    internal bool IsRelativeLocked(bool wantsRelative, bool foregroundWindow, bool allowInput, bool streamOperable, bool localBlocked, bool nativeActive) =>
        wantsRelative && !RelativeClickRequired && foregroundWindow && allowInput && streamOperable && !localBlocked && nativeActive;

    internal bool CanHoverAcquire(bool relativeLocked, bool allowInput, bool streamOperable, bool localBlocked, bool overMappedPicture, int activeContacts) =>
        !relativeLocked && !HoverSuppressed && activeContacts == 0 && allowInput && streamOperable && !localBlocked && overMappedPicture;

    internal bool ShouldReleaseOnPointerExit(bool relativeLocked, uint heldMouseButtons) =>
        !relativeLocked && heldMouseButtons == 0;

    internal bool ShouldReleaseOnUnmappedMove(bool relativeLocked, uint heldMouseButtons) =>
        !relativeLocked && heldMouseButtons == 0;

    internal PointerPressAction OnMousePress(bool allowRelativeSwallow, bool relativeLocked, bool overMappedPicture, uint currentButtons)
    {
        if (currentButtons == 0) return PointerPressAction.Ignore;
        if (relativeLocked)
        {
            HoverSuppressed = false;
            return PointerPressAction.AcquireAndForward;
        }
        if (allowRelativeSwallow)
        {
            if (!overMappedPicture) return PointerPressAction.Ignore;
            HoverSuppressed = false;
            RelativeClickRequired = false;
            SwallowingClick = true;
            return PointerPressAction.AcquireAndSwallow;
        }
        if (!overMappedPicture) return PointerPressAction.Ignore;
        HoverSuppressed = false;
        return PointerPressAction.AcquireAndForward;
    }

    internal void OnRelativeLockFailed()
    {
        HoverSuppressed = true;
        SwallowingClick = false;
        RelativeClickRequired = true;
    }

    internal bool OnCapturedButtons(uint remainingButtons, bool overMappedPicture, bool relativeLocked, out bool releaseOwnershipAfterUp)
    {
        if (SwallowingClick)
        {
            if (remainingButtons == 0) SwallowingClick = false;
            releaseOwnershipAfterUp = false;
            return false;
        }
        releaseOwnershipAfterUp = remainingButtons == 0 && !relativeLocked && !overMappedPicture;
        return true;
    }
}
