namespace Airhand.WinUI;

internal enum PointerPressAction
{
    Ignore,
    AcquireAndForward,
    AcquireAndSwallow,
    Swallow
}

internal sealed class SessionInputPolicy
{
    internal bool HoverSuppressed { get; private set; }
    internal bool RelativeClickRequired { get; private set; } = true;
    internal bool SwallowingClick { get; private set; }
    internal bool AutomaticRelative { get; private set; }

    internal void UpdateAutomaticRelative(bool hidden, bool buttonsHeld)
    {
        // Enter immediately when the game captures the cursor. Defer only the exit
        // so a brief cursor reappearance cannot reset a held-button camera drag.
        if (hidden || !buttonsHeld) AutomaticRelative = hidden;
    }

    internal bool CanSendAbsolute(bool wantsRelative) => !wantsRelative && !SwallowingClick;

    internal void Reset()
    {
        HoverSuppressed = false;
        RelativeClickRequired = true;
        SwallowingClick = false;
        AutomaticRelative = false;
    }

    internal void OnModeChanged() => Reset();

    internal void OnInputReleased(bool wantsRelative, bool clearEscape)
    {
        SwallowingClick = false;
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
        SwallowingClick = false;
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
        if (SwallowingClick)
        {
            if (currentButtons == 0) SwallowingClick = false;
            return PointerPressAction.Swallow;
        }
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
            SwallowingClick = currentButtons != 0;
            return PointerPressAction.AcquireAndSwallow;
        }
        if (!overMappedPicture) return PointerPressAction.Ignore;
        HoverSuppressed = false;
        return PointerPressAction.AcquireAndForward;
    }

    internal void OnRelativeLockFailed()
    {
        SwallowingClick = false;
        RelativeClickRequired = true;
    }

    internal bool OnMouseRelease(uint remainingButtons, bool overMappedPicture, bool relativeLocked, out bool releaseOwnershipAfterUp)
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
