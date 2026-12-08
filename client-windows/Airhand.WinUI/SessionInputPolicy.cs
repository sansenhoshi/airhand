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

    internal void Reset()
    {
        HoverSuppressed = false;
        RelativeClickRequired = true;
        SwallowingClick = false;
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
            RelativeClickRequired = !foregroundAndActive;
    }

    internal bool IsRelativeLocked(bool wantsRelative, bool foregroundWindow, bool allowInput, bool streamOperable, bool localBlocked, bool nativeActive) =>
        wantsRelative && !RelativeClickRequired && foregroundWindow && allowInput && streamOperable && !localBlocked && nativeActive;

    internal bool CanHoverAcquire(bool wantsRelative, bool allowInput, bool streamOperable, bool localBlocked, bool overMappedPicture, int activeContacts) =>
        !wantsRelative && !HoverSuppressed && activeContacts == 0 && allowInput && streamOperable && !localBlocked && overMappedPicture;

    internal bool ShouldReleaseOnPointerExit(bool relativeLocked, uint heldMouseButtons) =>
        !relativeLocked && heldMouseButtons == 0;

    internal bool ShouldReleaseOnUnmappedMove(bool relativeLocked, uint heldMouseButtons) =>
        !relativeLocked && heldMouseButtons == 0;

    internal PointerPressAction OnMousePress(bool wantsRelative, bool relativeLocked, bool overMappedPicture, uint currentButtons)
    {
        if (SwallowingClick)
        {
            if (currentButtons == 0) SwallowingClick = false;
            return PointerPressAction.Swallow;
        }
        if (wantsRelative)
        {
            if (relativeLocked)
            {
                HoverSuppressed = false;
                return PointerPressAction.AcquireAndForward;
            }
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
