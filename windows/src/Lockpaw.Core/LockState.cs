namespace Lockpaw;

public enum LockState
{
    Unlocked,
    Locking,
    Locked,
    Unlocking,
}

/// Valid cover transitions. A failed password returns to locked; a failed cover attempt
/// returns to unlocked. Anything else is a bug.
public static class LockTransitions
{
    public static bool Allows(LockState from, LockState to) => (from, to) switch
    {
        (LockState.Unlocked, LockState.Locking) => true,
        (LockState.Locking, LockState.Locked) => true,
        (LockState.Locking, LockState.Unlocked) => true,
        (LockState.Locked, LockState.Unlocking) => true,
        (LockState.Unlocking, LockState.Unlocked) => true,
        (LockState.Unlocking, LockState.Locked) => true,
        _ => false,
    };
}
